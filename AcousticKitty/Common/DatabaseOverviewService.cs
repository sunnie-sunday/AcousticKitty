// SPDX-License-Identifier: GPL-3.0-or-later
// SPDX-FileCopyrightText: 2026 https://echo-unvaulted.net
// SPDX-FileType: SOURCE
// SPDX-FileContributor: Contributions by /xivg/

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using AcousticKitty.Character;
using AcousticKitty.Lodestone;
using AcousticKitty.Echo;
using Dalamud.Plugin.Services;

namespace AcousticKitty.Common;

public sealed class DatabaseOverviewService(
	LodestoneCache lodestoneCache,
	EchoList echoList,
	CharacterDirectory characterDirectory,
	IDataManager dataManager,
	IPlayerState playerState,
	IPluginLog log)
{
	private volatile IReadOnlyList<DatabaseEntryViewModel> pinned =
		Array.Empty<DatabaseEntryViewModel>();
	private volatile IReadOnlyList<DatabaseEntryViewModel> matched =
		Array.Empty<DatabaseEntryViewModel>();
	private volatile IReadOnlyList<DatabaseEntryViewModel> hidden =
		Array.Empty<DatabaseEntryViewModel>();
	private volatile IReadOnlyList<DatabaseEntryViewModel> unseen =
		Array.Empty<DatabaseEntryViewModel>();

	private volatile bool isReloadingPinned;
	private volatile bool isReloadingMatched;
	private volatile bool isReloadingHidden;
	private volatile bool isReloadingUnseen;

	public IReadOnlyList<DatabaseEntryViewModel> Pinned => this.pinned;

	public IReadOnlyList<DatabaseEntryViewModel> Matched => this.matched;

	public IReadOnlyList<DatabaseEntryViewModel> Hidden => this.hidden;

	public IReadOnlyList<DatabaseEntryViewModel> Unseen => this.unseen;

	public bool IsReloadingPinned => this.isReloadingPinned;

	public bool IsReloadingMatched => this.isReloadingMatched;

	public bool IsReloadingHidden => this.isReloadingHidden;

	public bool IsReloadingUnseen => this.isReloadingUnseen;

	public void ReloadPinnedAsync() =>
		this.RunAsync(
			"Stalkers", () => this.isReloadingPinned, v => this.isReloadingPinned = v, this.ReloadPinnedCore);

	public void ReloadMatchedAsync() =>
		this.RunAsync(
			"Matched", () => this.isReloadingMatched, v => this.isReloadingMatched = v,
			this.ReloadMatchedCore);

	public void ReloadHiddenAsync() =>
		this.RunAsync(
			"Hidden", () => this.isReloadingHidden, v => this.isReloadingHidden = v, this.ReloadHiddenCore);

	public void ReloadUnseenAsync() =>
		this.RunAsync(
			"Unseen", () => this.isReloadingUnseen, v => this.isReloadingUnseen = v, this.ReloadUnseenCore);

	private void RunAsync(
		string label, Func<bool> isRunning, Action<bool> setRunning, Action reloadCore)
	{
		if (isRunning())
		{
			return;
		}

		setRunning(true);
		_ = Task.Run(() =>
		{
			try
			{
				reloadCore();
			}
			catch (Exception ex)
			{
				log.Error(ex, $"Failed to reload Database {label} tab.");
			}
			finally
			{
				setRunning(false);
			}
		});
	}

	private void ReloadPinnedCore()
	{
		var stopwatch = Stopwatch.StartNew();
		var pins = echoList.All
			.Select(pin => (Pin: pin, Known:
				(pin.ContentId is { } contentId ? characterDirectory.TryGetByContentId(contentId) : null)
				?? characterDirectory.TryGetByLodestoneId(pin.LodestoneId)))
			.ToList();
		var storedById = lodestoneCache
			.GetResolvedForLodestoneIds(pins.Select(row => row.Pin.LodestoneId))
			.ToDictionary(stored => stored.LodestoneId);
		var nameHistories = characterDirectory.GetNameHistories(
			pins.Select(row => row.Known?.Data.ContentId).OfType<ulong>());

		this.pinned = pins
			.OrderByDescending(row => row.Known?.LastSeenUtc ?? DateTime.MinValue)
			.ThenBy(row => row.Known?.Data.Name ?? row.Pin.Name, StringComparer.OrdinalIgnoreCase)
			.Select(row =>
			{
				var (pin, known) = row;
				var isPrivate = known is { LookupState: NearbyLookupState.AccessRestricted };
				LodestoneProfile profile;
				DateTime? profileFetchedAtUtc;
				if (storedById.GetValueOrDefault(pin.LodestoneId) is { } stored)
				{
					profile = stored.ToProfile(isPrivate);
					profileFetchedAtUtc = stored.ProfileFetchedAtUtc;
				}
				else if (lodestoneCache.TryGetPinnedProfileSnapshot(pin.LodestoneId) is
					{ } snapshot)
				{
					profile = snapshot.Profile;
					profileFetchedAtUtc = snapshot.FetchedAtUtc;
				}
				else
				{
					profile = DatabaseOverviewService.BuildReportProfile(pin);
					profileFetchedAtUtc = null;
				}

				var homeWorldId = known?.Data.HomeWorldId ?? profile.HomeWorldId;
				return new DatabaseEntryViewModel(
					DatabaseOverviewService.RowKey(known, pin.LodestoneId),
					known?.Data.Name ?? profile.Name,
					GameDataResolver.ResolveWorldName(dataManager, homeWorldId),
					true, new Lazy<LodestoneProfile>(() => profile), profileFetchedAtUtc,
					known?.Data, known?.LastSeenUtc, profile.AvatarUrlHash,
					GameDataResolver.ResolveDataCenterName(dataManager, homeWorldId),
					NameHistory: known != null
						? nameHistories.GetValueOrDefault(known.Data.ContentId)
						: null,
					IsConflicted: known is { LookupState: NearbyLookupState.Transferred });
			}).ToArray();
		log.Verbose(
			$"Reloaded Database Pinned tab: {this.pinned.Count} in {stopwatch.ElapsedMilliseconds} ms.");
	}

	private void ReloadMatchedCore()
	{
		var stopwatch = Stopwatch.StartNew();
		var candidates = characterDirectory.GetMatched()
			.Where(known =>
				known.LodestoneId != null && !echoList.IsPinned(known.Data.ContentId, known.LodestoneId))
			.ToArray();
		var storedById = lodestoneCache
			.GetResolvedForLodestoneIds(candidates.Select(known => known.LodestoneId!.Value))
			.ToDictionary(stored => stored.LodestoneId);
		var nameHistories =
			characterDirectory.GetNameHistories(candidates.Select(known => known.Data.ContentId));

		this.matched = candidates
			.OrderByDescending(known => known.LastSeenUtc)
			.Select(known =>
			{
				var stored = storedById.GetValueOrDefault(known.LodestoneId!.Value);
				var profile =
					stored?.ToProfile(known.LookupState == NearbyLookupState.AccessRestricted);
				return new DatabaseEntryViewModel(
					DatabaseOverviewService.RowKey(known, known.LodestoneId!.Value),
					known.Data.Name,
					GameDataResolver.ResolveWorldName(dataManager, known.Data.HomeWorldId),
					false, profile != null ? new Lazy<LodestoneProfile>(() => profile) : null,
					stored?.ProfileFetchedAtUtc, known.Data, known.LastSeenUtc,
					stored?.AvatarUrlHash,
					GameDataResolver.ResolveDataCenterName(dataManager, known.Data.HomeWorldId),
					NameHistory: nameHistories.GetValueOrDefault(known.Data.ContentId));
			}).ToArray();
		log.Verbose(
			$"Reloaded Database Matched tab: {this.matched.Count} in {stopwatch.ElapsedMilliseconds} ms.");
	}

	private void ReloadHiddenCore()
	{
		var stopwatch = Stopwatch.StartNew();
		var hiddenKnown = characterDirectory.GetHidden()
			.Where(known => !echoList.IsPinned(known.Data.ContentId, known.LodestoneId))
			.ToArray();
		var (heldIds, _) = characterDirectory.GetUnseenLinks();
		var avatarByName = lodestoneCache
			.FindByNames(hiddenKnown.Select(known => (known.Data.Name, known.Data.HomeWorldId)))
			.Where(stored => !heldIds.Contains(stored.LodestoneId))
			.GroupBy(
				stored => CharacterKey.Build(stored.Name, stored.HomeWorldId),
				StringComparer.OrdinalIgnoreCase)
			.ToDictionary(
				group => group.Key,
				group => group.MaxBy(stored => stored.ResolvedAtUtc)!.AvatarUrlHash,
				StringComparer.OrdinalIgnoreCase);
		var nameHistories =
			characterDirectory.GetNameHistories(hiddenKnown.Select(known => known.Data.ContentId));

		this.hidden = hiddenKnown
			.OrderByDescending(known => known.LastSeenUtc)
			.Select(known => new DatabaseEntryViewModel(
				DatabaseOverviewService.RowKey(known, null),
				known.Data.Name,
				GameDataResolver.ResolveWorldName(dataManager, known.Data.HomeWorldId),
				false, null, null, known.Data, known.LastSeenUtc,
				avatarByName.GetValueOrDefault(
					CharacterKey.Build(known.Data.Name, known.Data.HomeWorldId)),
				GameDataResolver.ResolveDataCenterName(dataManager, known.Data.HomeWorldId),
				NameHistory: nameHistories.GetValueOrDefault(known.Data.ContentId)))
			.ToArray();
		log.Verbose(
			$"Reloaded Database Hidden tab: {this.hidden.Count} in {stopwatch.ElapsedMilliseconds} ms.");
	}

	private void ReloadUnseenCore()
	{
		var stopwatch = Stopwatch.StartNew();
		var (heldIds, unresolvedNames) = characterDirectory.GetUnseenLinks();
		var ownKey = playerState.IsLoaded
			? CharacterKey.Build(playerState.CharacterName, playerState.HomeWorld.RowId)
			: null;

		this.unseen = lodestoneCache.GetAllResolved()
			.Where(stored =>
				!heldIds.Contains(stored.LodestoneId) &&
				!echoList.IsPinnedLodestoneId(stored.LodestoneId))
			.Where(stored =>
			{
				var key = CharacterKey.Build(stored.Name, stored.HomeWorldId);
				return !unresolvedNames.Contains(key) &&
					!string.Equals(key, ownKey, StringComparison.OrdinalIgnoreCase);
			})
			.OrderByDescending(stored => stored.ResolvedAtUtc)
			.Select(stored =>
			{
				var profile = stored.ToProfile(isPrivate: false);
				return new DatabaseEntryViewModel(
					DatabaseOverviewService.RowKey(null, stored.LodestoneId), stored.Name,
					GameDataResolver.ResolveWorldName(dataManager, stored.HomeWorldId), false,
					new Lazy<LodestoneProfile>(() => profile), stored.ProfileFetchedAtUtc,
					null, null,
					stored.AvatarUrlHash,
					GameDataResolver.ResolveDataCenterName(dataManager, stored.HomeWorldId));
			})
			.ToArray();
		log.Verbose(
			$"Reloaded Database Unseen tab: {this.unseen.Count} in {stopwatch.ElapsedMilliseconds} ms.");
	}

	private static string RowKey(KnownCharacter? known, ulong? lodestoneId) =>
		known != null ? $"c{known.Data.ContentId}" : $"l{lodestoneId}";

	private static LodestoneProfile BuildReportProfile(PinnedCharacter pin) =>
		LodestoneProfile.BuildPartial(
			pin.LodestoneId, pin.Name, pin.HomeWorldId, pin.AvatarUrlHash, pin.FreeCompanyId,
			pin.FreeCompanyName, isPrivate: false);
}
