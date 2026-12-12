// SPDX-License-Identifier: GPL-3.0-or-later
// SPDX-FileCopyrightText: 2026 https://echo-unvaulted.net
// SPDX-FileType: SOURCE
// SPDX-FileContributor: Contributions by /xivg/

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AcousticKitty.Common;
using AcousticKitty.Lodestone;
using AcousticKitty.Echo;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Plugin.Services;
using NativeCharacter = FFXIVClientStructs.FFXIV.Client.Game.Character.Character;

namespace AcousticKitty.Character;

public sealed partial class NearbyCharactersService : IDisposable
{
	private static readonly TimeSpan ScanInterval = TimeSpan.FromSeconds(10);
	private static readonly TimeSpan QueueRebuildInterval = TimeSpan.FromSeconds(1);
	private static readonly TimeSpan NoWorkPollInterval = TimeSpan.FromSeconds(1);

	internal const int MaxQueueSnapshotSize = 5_000;

	private readonly IPlayerState playerState;
	private readonly IObjectTable objectTable;
	private readonly IClientState clientState;
	private readonly ICondition condition;
	private readonly IFramework framework;
	private readonly IDataManager dataManager;
	private readonly ILodestoneClient client;
	private readonly LodestoneCache lodestoneCache;
	private readonly EchoList echoList;
	private readonly CharacterDirectory characterDirectory;
	private readonly Configuration configuration;
	private readonly AvatarWorldHistoryService avatarWorldHistory;
	private readonly GroupSearchService groupSearch;
	private readonly FreeCompanyStore freeCompanies;
	private readonly ProfileRefresh profileRefresh;
	private readonly MemberProfileQueue memberProfiles;
	private readonly RosterQueue rosterQueue;
	private readonly IPluginLog log;
	private readonly CancellationTokenSource disposalCts = new();

	private DateTime lastScanUtc = DateTime.MinValue;
	private DateTime lastQueueRebuildUtc = DateTime.MinValue;
	private int queueRebuildInFlight;
	private int drainingFlag;
	private volatile bool isProcessingScan;
	private CancellationTokenSource? drainStopCts;

	private ulong activeContentIdOrZero;

	private volatile IReadOnlyList<NearbyMemberViewModel> currentlyNearby =
		Array.Empty<NearbyMemberViewModel>();
	private volatile IReadOnlyList<NearbyMemberViewModel> queue =
		Array.Empty<NearbyMemberViewModel>();

	#region Public API

	public NearbyCharactersService(
		IPlayerState playerState,
		IObjectTable objectTable,
		IClientState clientState,
		ICondition condition,
		IFramework framework,
		IDataManager dataManager,
		ILodestoneClient client,
		LodestoneCache lodestoneCache,
		EchoList echoList,
		CharacterDirectory characterDirectory,
		Configuration configuration,
		AvatarWorldHistoryService avatarWorldHistory,
		GroupSearchService groupSearch,
		FreeCompanyStore freeCompanies,
		ProfileRefresh profileRefresh,
		MemberProfileQueue memberProfiles,
		RosterQueue rosterQueue,
		IPluginLog log)
	{
		this.playerState = playerState;
		this.objectTable = objectTable;
		this.clientState = clientState;
		this.condition = condition;
		this.framework = framework;
		this.dataManager = dataManager;
		this.client = client;
		this.lodestoneCache = lodestoneCache;
		this.echoList = echoList;
		this.characterDirectory = characterDirectory;
		this.configuration = configuration;
		this.avatarWorldHistory = avatarWorldHistory;
		this.groupSearch = groupSearch;
		this.freeCompanies = freeCompanies;
		this.profileRefresh = profileRefresh;
		this.memberProfiles = memberProfiles;
		this.rosterQueue = rosterQueue;
		this.log = log;

		this.clientState.Logout += this.OnLogout;
		this.framework.Update += this.OnFrameworkUpdate;

		this.RebuildQueueSnapshot();
	}

	public IReadOnlyList<NearbyMemberViewModel> CurrentlyNearby => this.currentlyNearby;

	public IReadOnlyList<NearbyMemberViewModel> Queue => this.queue;

	public bool QueueMightHaveMore => this.queue.Count >= MaxQueueSnapshotSize;

	public bool IsDraining => this.drainingFlag != 0;

	public void RunSearchOnce()
	{
		if (Interlocked.CompareExchange(ref this.drainingFlag, 1, 0) != 0)
		{
			return;
		}

		_ = this.DrainQueueAsync();
	}

	public void StopSearch()
	{
		try
		{
			this.drainStopCts?.Cancel();
		}
		catch (ObjectDisposedException)
		{
		}
	}

	public void QueueOverride(ulong contentId, ulong lodestoneId)
	{
		var queuedAtUtc = DateTime.UtcNow;
		_ = Task.Run(() =>
		{
			try
			{
				this.characterDirectory.QueueOverride(contentId, lodestoneId, queuedAtUtc);

				this.lastQueueRebuildUtc = DateTime.MinValue;
				this.RebuildQueueSnapshot();

				if (this.configuration.NearbySearchMode == QueueMode.Auto)
				{
					this.RunSearchOnce();
				}
			}
			catch (Exception ex)
			{
				this.log.Error(ex, $"Failed to queue Lodestone ID {lodestoneId} for {contentId}.");
			}
		});
	}

	public void Dispose()
	{
		this.framework.Update -= this.OnFrameworkUpdate;
		this.clientState.Logout -= this.OnLogout;
		this.disposalCts.Cancel();
	}

	#endregion

	#region Private Implementation

	private void OnLogout(int type, int code) =>
		this.currentlyNearby = Array.Empty<NearbyMemberViewModel>();

	private void OnFrameworkUpdate(IFramework unused)
	{
		if (!this.playerState.IsLoaded || this.objectTable.LocalPlayer is not { } localPlayer)
		{
			return;
		}

		// Duty Recorder playback skip was compared to PlayerTrack: https://github.com/kalilistic/PlayerTrack
		if (this.condition[ConditionFlag.DutyRecorderPlayback])
		{
			this.currentlyNearby = Array.Empty<NearbyMemberViewModel>();
			return;
		}

		var now = DateTime.UtcNow;
		if (now - this.lastScanUtc < ScanInterval || this.isProcessingScan)
		{
			return;
		}

		this.lastScanUtc = now;

		var territoryId = this.clientState.TerritoryType;
		var snapshots = new List<PlayerLocalData>();
		foreach (var gameObject in this.objectTable)
		{
			if (gameObject.ObjectKind != ObjectKind.Pc || gameObject.EntityId == localPlayer.EntityId)
			{
				continue;
			}

			if (gameObject is not IPlayerCharacter character ||
				NearbyCharactersService.SnapshotCharacter(character, territoryId) is not { } data ||
				data.ContentId == 0)
			{
				continue;
			}

			snapshots.Add(data);
		}

		this.isProcessingScan = true;
		_ = this.ProcessScanAsync(snapshots, now);
	}

	private async Task ProcessScanAsync(List<PlayerLocalData> snapshots, DateTime scanUtc)
	{
		try
		{
			await Task.Run(() => this.ProcessScan(snapshots, scanUtc), this.disposalCts.Token)
				.ConfigureAwait(false);
		}
		catch (OperationCanceledException)
		{
		}
		catch (Exception ex)
		{
			this.log.Error(ex, "Failed to process a nearby scan.");
		}
		finally
		{
			this.isProcessingScan = false;
		}
	}

	private void ProcessScan(List<PlayerLocalData> snapshots, DateTime scanUtc)
	{
		var rows = snapshots.Select(data =>
		{
			this.RecordRenameIfChanged(data);
			this.RefetchIfFreeCompanyTagChanged(data);
			return (data, scanUtc, GameDataResolver.IsFreeCompanyTagShown(this.dataManager, data));
		}).ToArray();
		this.characterDirectory.UpsertSnapshots(rows);

		foreach (var data in snapshots)
		{
			this.HandleNameReuseIfDetected(data, scanUtc);
			this.QueuePinnedFetchIfUnresolved(data.ContentId, scanUtc);
		}

		this.characterDirectory.PromoteMatureConflictHolds(scanUtc);

		var nearbyKnown = snapshots
			.Select(data => this.characterDirectory.TryGetByContentId(data.ContentId))
			.OfType<KnownCharacter>()
			.ToArray();
		var history = NameHistoryLookup.Load(
			this.characterDirectory, this.lodestoneCache, this.dataManager, nearbyKnown,
			nearbyKnown.Select(known => known.LodestoneId).OfType<ulong>());
		var liveList = new List<NearbyMemberViewModel>(nearbyKnown.Length);
		foreach (var known in nearbyKnown)
		{
			liveList.Add(this.BuildViewModel(known, history));
		}

		this.currentlyNearby = liveList;
		this.RebuildQueueSnapshot();

		if (this.configuration.NearbySearchMode == QueueMode.Auto)
		{
			this.RunSearchOnce();
		}
	}

	private static unsafe PlayerLocalData? SnapshotCharacter(
		IPlayerCharacter character, uint territoryId)
	{
		if (!character.IsValid())
		{
			return null;
		}

		var name = character.Name.TextValue;
		if (string.IsNullOrEmpty(name))
		{
			return null;
		}

		var tag = character.CompanyTag.TextValue.Trim('«', '»', ' ');
		var freeCompanyTag = string.IsNullOrEmpty(tag) ? null : tag;

		var native = (NativeCharacter*)character.Address;

		return new PlayerLocalData(
			name,
			character.HomeWorld.RowId,
			native->ContentId,
			character.ClassJob.RowId,
			character.Level,
			freeCompanyTag,
			native->CharacterData.TitleId,
			territoryId,
			character.CurrentWorld.RowId,
			CustomizeEncoding.Encode(character.Customize.ToArray()));
	}

	private void RefetchIfFreeCompanyTagChanged(PlayerLocalData data)
	{
		if (this.characterDirectory.TryGetByContentId(data.ContentId) is not {
			LookupState: NearbyLookupState.Found,
			LodestoneId: not null,
		} known ||
			known.Data.HomeWorldId != data.HomeWorldId ||
			known.Data.FreeCompanyTag == data.FreeCompanyTag ||
			(data.FreeCompanyTag == null &&
				!GameDataResolver.IsFreeCompanyTagShown(this.dataManager, data)))
		{
			return;
		}

		this.characterDirectory.QueueRefetch(data.ContentId);
	}

	private void RecordRenameIfChanged(PlayerLocalData data)
	{
		var known = this.characterDirectory.TryGetByContentId(data.ContentId);
		if (known == null)
		{
			return;
		}

		if (string.Equals(known.Data.Name, data.Name, StringComparison.OrdinalIgnoreCase) &&
			known.Data.HomeWorldId == data.HomeWorldId)
		{
			return;
		}

		CharacterTransferRecorder.Record(
			this.characterDirectory, this.dataManager,
			data.ContentId, known.Data.Name, known.Data.HomeWorldId, known.LastSeenUtc,
			data.Name, data.HomeWorldId, known.LodestoneId);
	}

	private void HandleNameReuseIfDetected(PlayerLocalData data, DateTime seenUtc)
	{
		var priorHolder = this.characterDirectory.TryGetActiveHolder(
			data.Name, data.HomeWorldId, data.ContentId);
		if (priorHolder == null || priorHolder.LastSeenUtc > seenUtc)
		{
			return;
		}

		this.characterDirectory.SetLookupResult(
			priorHolder.Data.ContentId, priorHolder.LodestoneId, NearbyLookupState.Transferred,
			null, clearOverride: false);

		if (this.characterDirectory.TryGetByContentId(data.ContentId)?.LodestoneId != null)
		{
			return;
		}

		if (!this.echoList.IsPinned(data.ContentId, null))
		{
			this.characterDirectory.SetLookupResult(
				data.ContentId, null, NearbyLookupState.ConflictHold, null,
				dueAtUtc: seenUtc + CharacterDirectory.ReuseHoldDuration);
		}
	}

	private void RebuildQueueSnapshot()
	{
		var now = DateTime.UtcNow;
		if (now - this.lastQueueRebuildUtc < QueueRebuildInterval)
		{
			return;
		}

		if (Interlocked.CompareExchange(ref this.queueRebuildInFlight, 1, 0) != 0)
		{
			return;
		}

		this.lastQueueRebuildUtc = now;
		_ = Task.Run(() =>
		{
			try
			{
				var stopwatch = Stopwatch.StartNew();
				var pending = this.characterDirectory.GetPending(MaxQueueSnapshotSize);
				this.queue = pending.Select(this.BuildQueueRowViewModel).ToArray();
				if (this.queue.Count > 0)
				{
					this.log.Verbose(
						$"Rebuilt Lodestone queue snapshot: {this.queue.Count} row(s) in " +
						$"{stopwatch.ElapsedMilliseconds} ms.");
				}
			}
			catch (Exception ex)
			{
				this.log.Error(ex, "Failed to rebuild the Lodestone queue snapshot.");
			}
			finally
			{
				Interlocked.Exchange(ref this.queueRebuildInFlight, 0);
			}
		});
	}

	private NearbyMemberViewModel BuildQueueRowViewModel(KnownCharacter known)
	{
		var worldName = GameDataResolver.ResolveWorldName(this.dataManager, known.Data.HomeWorldId);
		var isSearching = known.Data.ContentId == this.activeContentIdOrZero;
		return new NearbyMemberViewModel(
			known, false, null, null, isSearching, worldName, string.Empty);
	}

	private NearbyMemberViewModel BuildViewModel(KnownCharacter known, NameHistoryLookup history)
	{
		var isPinned = this.echoList.IsPinned(known.Data.ContentId, known.LodestoneId);
		var entry = known.LodestoneId is { } lodestoneId
			? this.lodestoneCache.TryGetById(lodestoneId)
			: null;
		var profile = entry?.ToProfile(known.LookupState == NearbyLookupState.AccessRestricted);
		var profileParsedAtUtc = entry?.ResolvedAtUtc;
		var avatarUrlHash = entry?.AvatarUrlHash;

		var worldName = GameDataResolver.ResolveWorldName(this.dataManager, known.Data.HomeWorldId);
		var dataCenterName =
			GameDataResolver.ResolveDataCenterName(this.dataManager, known.Data.HomeWorldId);

		var isSearching = known.Data.ContentId == this.activeContentIdOrZero;
		return new NearbyMemberViewModel(
			known, isPinned, profile, avatarUrlHash, isSearching, worldName, dataCenterName,
			profileParsedAtUtc, known.LookupState == NearbyLookupState.ConflictHold,
			history.For(known, known.LodestoneId, profile));
	}

	private async Task DrainQueueAsync()
	{
		this.drainStopCts = CancellationTokenSource.CreateLinkedTokenSource(this.disposalCts.Token);
		try
		{
			while (true)
			{
				await this.client.WaitUntilAvailableAsync(this.drainStopCts.Token).ConfigureAwait(false);

				if (await this.profileRefresh
					.TryRefreshNextAsync(this.drainStopCts.Token)
					.ConfigureAwait(false))
				{
					continue;
				}

				if (await this.memberProfiles
					.TryFetchNextAsync(this.drainStopCts.Token)
					.ConfigureAwait(false))
				{
					continue;
				}

				IReadOnlyList<KnownCharacter> pending;
				try
				{
					pending = this.characterDirectory.GetPending(1);
				}
				catch (Exception ex)
				{
					this.log.Error(ex, "Failed to read the Lodestone queue; retrying shortly.");
					await Task.Delay(NoWorkPollInterval, this.drainStopCts.Token).ConfigureAwait(false);
					continue;
				}

				if (pending.Count == 0)
				{
					await Task.Delay(NoWorkPollInterval, this.drainStopCts.Token).ConfigureAwait(false);
					continue;
				}

				await this.ResolveOneAsync(pending[0], this.drainStopCts.Token).ConfigureAwait(false);
			}
		}
		catch (OperationCanceledException)
		{
		}
		finally
		{
			var stop = this.drainStopCts;
			this.drainStopCts = null;
			stop?.Dispose();
			this.drainingFlag = 0;
		}
	}

	private async Task ResolveOneAsync(KnownCharacter known, CancellationToken cancellationToken)
	{
		var contentId = known.Data.ContentId;
		this.activeContentIdOrZero = contentId;
		var worldName = GameDataResolver.ResolveWorldName(this.dataManager, known.Data.HomeWorldId);
		var overrideLodestoneId = known.OverrideLodestoneId ?? (known.LodestoneId == null
			? this.echoList.TryGetByContentId(contentId)?.LodestoneId
			: null);
		ulong? lodestoneId = null;
		try
		{
			MemberListEntry? searchEntry = null;
			LodestoneProfile? profile = null;
			var isPrivate = false;
			if (overrideLodestoneId is { } overrideId)
			{
				try
				{
					profile = await this.client
						.GetProfileAsync(overrideId, this.dataManager, cancellationToken)
						.ConfigureAwait(false);
				}
				catch (LodestoneAccessRestrictedException)
				{
					isPrivate = true;
				}
				catch (LodestoneNotFoundException) when (
					this.echoList.IsPinned(contentId, overrideId))
				{
					this.MarkDeleted(known, overrideId);
					return;
				}

				if (profile != null &&
					this.echoList.TryGetByContentId(contentId)?.LodestoneId != overrideId &&
					!NearbyCharactersService.SameNameWorld(profile, known.Data))
				{
					this.MarkHidden(known);
					return;
				}

				lodestoneId = overrideId;
			}
			else if (known.LodestoneId is { } existingId)
			{
				try
				{
					profile = await this.client
						.GetProfileAsync(existingId, this.dataManager, cancellationToken)
						.ConfigureAwait(false);
				}
				catch (LodestoneAccessRestrictedException)
				{
					isPrivate = true;
				}
				catch (LodestoneNotFoundException)
				{
					this.MarkDeleted(known, existingId);
					return;
				}

				lodestoneId = existingId;
			}
			else if (this.FindUnheldCachedId(known) is { } cachedId)
			{
				(lodestoneId, profile, isPrivate) = await this
					.VerifyCachedIdAsync(cachedId, known, cancellationToken)
					.ConfigureAwait(false);
			}

			if (lodestoneId == null)
			{
				searchEntry = await this.client
					.SearchCharacterAsync(known.Data.Name, worldName, this.dataManager, cancellationToken)
					.ConfigureAwait(false);
				if (searchEntry == null)
				{
					this.MarkHidden(known);
					return;
				}

				lodestoneId = searchEntry.CharacterId;
			}

			var isPinRow = this.echoList.TryGetByContentId(contentId)?.LodestoneId == lodestoneId;
			if (!this.characterDirectory.ClaimLodestoneId(
				contentId, lodestoneId.Value,
				isPrivate ? NearbyLookupState.AccessRestricted : NearbyLookupState.Found,
				releaseOthers: isPinRow, DateTime.UtcNow))
			{
				return;
			}

			if (searchEntry != null)
			{
				this.lodestoneCache.SaveResolvedId(
					lodestoneId.Value, searchEntry.Name, searchEntry.HomeWorldId, DateTime.UtcNow,
					searchEntry.AvatarUrlHash, searchEntry.FreeCompanyId,
					searchEntry.FreeCompanyName, freeCompanyKnown: true);
				this.RecordFreeCompanyTag(
					known, searchEntry.FreeCompanyId, searchEntry.FreeCompanyName);
			}
			else if (profile != null)
			{
				var fetchedAtUtc = DateTime.UtcNow;
				this.lodestoneCache.SaveCachedProfile(profile, fetchedAtUtc);
				this.groupSearch.ApplyFetchedProfile(lodestoneId.Value, profile, fetchedAtUtc);
				this.RecordFreeCompanyTag(known, profile.FreeCompanyId, profile.FreeCompanyName);
			}

			if (isPrivate || profile is { IsPartiallyPrivate: true, FreeCompanyId: null })
			{
				this.CheckUnseenFreeCompany(lodestoneId.Value);
			}

			if (this.echoList.IsPinned(contentId, lodestoneId) &&
				this.lodestoneCache.TryGetById(lodestoneId.Value) is { } stored)
			{
				_ = this.DiscoverPinnedWorldHistoryAsync(
					contentId, stored.Name, stored.AvatarUrlHash,
					GameDataResolver.ResolveWorldName(this.dataManager, stored.HomeWorldId));
			}
		}
		catch (LodestoneNotFoundException)
		{
			this.MarkHidden(known);
		}
		catch (LodestoneAccessRestrictedException)
		{
			this.MarkHidden(known);
		}
		catch (LodestoneUnavailableException ex)
		{
			this.log.Warning($"Postponed {known.Data.Name}'s Lodestone lookup: {ex.Message}");
		}
		catch (Exception ex) when (ex is not OperationCanceledException)
		{
			this.log.Error(ex, "Failed to resolve a nearby character's Lodestone profile.");
			this.characterDirectory.SetLookupResult(
				contentId, known.LodestoneId, NearbyLookupState.Pending, ex.Message,
				clearOverride: false);
		}
		finally
		{
			this.activeContentIdOrZero = 0;
			this.RebuildQueueSnapshot();
		}
	}

	private ulong? FindUnheldCachedId(KnownCharacter known) =>
		this.lodestoneCache
			.FindIdsByName(known.Data.Name, known.Data.HomeWorldId)
			.Select(id => (ulong?)id)
			.FirstOrDefault(id => !this.characterDirectory.IsLodestoneIdHeldByOther(
				id!.Value, known.Data.ContentId));

	private static bool SameNameWorld(LodestoneProfile profile, PlayerLocalData data) =>
		string.Equals(profile.Name, data.Name, StringComparison.OrdinalIgnoreCase) &&
		profile.HomeWorldId == data.HomeWorldId;

	private bool IsPastNameWorld(LodestoneProfile profile, KnownCharacter known)
	{
		var worldName = GameDataResolver.ResolveWorldName(this.dataManager, profile.HomeWorldId);
		return this.characterDirectory
			.GetNameHistories([known.Data.ContentId])
			.GetValueOrDefault(known.Data.ContentId)?
			.Any(entry =>
				string.Equals(entry.Name, profile.Name, StringComparison.OrdinalIgnoreCase) &&
				string.Equals(entry.HomeWorldName, worldName, StringComparison.OrdinalIgnoreCase))
			?? false;
	}

	private async Task<(ulong? LodestoneId, LodestoneProfile? Profile, bool IsPrivate)>
		VerifyCachedIdAsync(
			ulong cachedId, KnownCharacter known, CancellationToken cancellationToken)
	{
		try
		{
			var profile = await this.client
				.GetProfileAsync(cachedId, this.dataManager, cancellationToken)
				.ConfigureAwait(false);
			if (NearbyCharactersService.SameNameWorld(profile, known.Data) ||
				this.IsPastNameWorld(profile, known))
			{
				return (cachedId, profile, false);
			}

			this.lodestoneCache.SaveCachedProfile(profile, DateTime.UtcNow);
		}
		catch (LodestoneAccessRestrictedException)
		{
			return (cachedId, null, true);
		}
		catch (LodestoneNotFoundException)
		{
			if (this.characterDirectory.TryGetByLodestoneId(cachedId) is {
				LookupState: NearbyLookupState.Found or NearbyLookupState.AccessRestricted,
			} owner)
			{
				this.MarkDeleted(owner, cachedId);
			}
			else if (this.echoList.IsPinnedLodestoneId(cachedId))
			{
				this.lodestoneCache.SavePinnedProfileSnapshot(cachedId, isPrivate: false);
			}

			if (this.characterDirectory.TryGetByLodestoneId(cachedId) == null)
			{
				this.lodestoneCache.DeleteCharacter(cachedId);
			}
		}

		return (null, null, false);
	}

	private void MarkDeleted(KnownCharacter known, ulong lodestoneId)
	{
		if (this.echoList.IsPinned(known.Data.ContentId, lodestoneId))
		{
			this.lodestoneCache.SavePinnedProfileSnapshot(
				lodestoneId, known.LookupState == NearbyLookupState.AccessRestricted);
		}

		this.characterDirectory.SetLookupResult(
			known.Data.ContentId, lodestoneId, NearbyLookupState.Deleted, null);
		this.log.Information($"{known.Data.Name} was deleted from The Lodestone ({lodestoneId}).");
	}

	private void QueuePinnedFetchIfUnresolved(ulong contentId, DateTime scanUtc)
	{
		if (this.echoList.TryGetByContentId(contentId) is not { } pin)
		{
			return;
		}

		if (this.characterDirectory.TryGetByContentId(contentId) is {
			LookupState: NearbyLookupState.Pending, LodestoneId: null, OverrideLodestoneId: null,
		})
		{
			this.characterDirectory.QueueOverride(contentId, pin.LodestoneId, scanUtc);
		}
	}

	private async Task DiscoverPinnedWorldHistoryAsync(
		ulong contentId, string name, string? avatarUrlHash, string worldName)
	{
		try
		{
			await this.avatarWorldHistory
				.DiscoverWorldHistoryAsync(
					contentId, name, avatarUrlHash, worldName, this.disposalCts.Token)
				.ConfigureAwait(false);
		}
		catch (OperationCanceledException)
		{
		}
		catch (Exception ex)
		{
			this.log.Warning(
				$"Failed to discover a pinned character's world history: {ex.GetType()}: {ex.Message}");
		}
	}

	private void RecordFreeCompanyTag(
		KnownCharacter known, ulong? freeCompanyId, string? freeCompanyName)
	{
		if (FreeCompanyTagSighting.From(known, freeCompanyId, this.dataManager) is { } sighting &&
			this.freeCompanies.RecordTags([sighting])[0])
		{
			this.rosterQueue.ForceResolveForHiddenWithTag(known, freeCompanyId, freeCompanyName);
		}
	}

	private void CheckUnseenFreeCompany(ulong lodestoneId)
	{
		if (this.lodestoneCache.TryGetById(lodestoneId) is
			{ FreeCompanyId: { } freeCompanyId, FreeCompanyName: { } freeCompanyName })
		{
			_ = this.rosterQueue.ForceResolveFreeCompanyRosterAsync(freeCompanyId, freeCompanyName);
		}
	}

	private void MarkHidden(KnownCharacter known)
	{
		this.characterDirectory.SetLookupResult(
			known.Data.ContentId, null, NearbyLookupState.NotFound, null);
		this.TryForceResolveViaKnownFreeCompany(known);
	}

	private void TryForceResolveViaKnownFreeCompany(KnownCharacter known)
	{
		foreach (var (freeCompanyId, freeCompanyName) in this.freeCompanies.GetFreeCompanies(
			known.Data.FreeCompanyTag, known.Data.HomeWorldId))
		{
			_ = this.rosterQueue.ForceResolveFreeCompanyRosterAsync(freeCompanyId, freeCompanyName);
		}
	}

	#endregion
}
