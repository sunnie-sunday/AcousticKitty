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
	private static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(10);
	private static readonly TimeSpan PresenceInterval = TimeSpan.FromMilliseconds(250);
	private static readonly TimeSpan FlushInterval = TimeSpan.FromSeconds(1);
	private static readonly TimeSpan UnloadWriteTimeout = TimeSpan.FromSeconds(5);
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
	private readonly GroupSearchService groupSearch;
	private readonly FreeCompanyStore freeCompanies;
	private readonly ReportImport reportImport;
	private readonly MemberProfileQueue memberProfiles;
	private readonly RosterQueue rosterQueue;
	private readonly IPluginLog log;
	private readonly CancellationTokenSource disposalCts = new();

	private readonly List<(PlayerLocalData Data, DateTime SeenUtc)> pendingSightings = new();
	private readonly List<(ulong ContentId, DateTime LastSeenUtc)> pendingDepartures = new();

	private DateTime lastRefreshUtc = DateTime.MinValue;
	private DateTime lastPresenceCheckUtc = DateTime.MinValue;
	private DateTime lastFlushUtc = DateTime.MinValue;
	private DateTime presenceSeenUtc = DateTime.MinValue;
	private uint refreshedTerritoryId;
	private Dictionary<ulong, int> inRange = new();
	private Dictionary<ulong, int> presentNow = new();
	private List<(ulong ContentId, byte Distance)> inRangeOrder = new();
	private List<(ulong ContentId, byte Distance)> presentOrder = new();
	private volatile bool isNearbyStale;
	private Task processing = Task.CompletedTask;
	private DateTime lastQueueRebuildUtc = DateTime.MinValue;
	private int queueRebuildInFlight;
	private int drainingFlag;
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
		GroupSearchService groupSearch,
		FreeCompanyStore freeCompanies,
		ReportImport reportImport,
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
		this.groupSearch = groupSearch;
		this.freeCompanies = freeCompanies;
		this.reportImport = reportImport;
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
				this.MarkNearbyStaleIfListed(contentId);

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
		this.WriteRemaining();
		this.disposalCts.Cancel();
	}

	#endregion

	#region Private Implementation

	private void OnLogout(int type, int code) => this.DepartAll();

	private void OnFrameworkUpdate(IFramework unused)
	{
		var now = DateTime.UtcNow;
		if (!this.playerState.IsLoaded || this.objectTable.LocalPlayer is not { } localPlayer)
		{
			this.FlushIfDue(now);
			return;
		}

		// Duty Recorder playback skip was compared to PlayerTrack: https://github.com/kalilistic/PlayerTrack
		if (this.condition[ConditionFlag.DutyRecorderPlayback])
		{
			this.DepartAll();
			this.FlushIfDue(now);
			return;
		}

		var territoryId = this.clientState.TerritoryType;
		if (now - this.lastPresenceCheckUtc >= PresenceInterval)
		{
			this.lastPresenceCheckUtc = now;
			this.CheckPresence(localPlayer.EntityId, territoryId, now);
		}

		if (!this.processing.IsCompleted)
		{
			return;
		}

		if (now - this.lastRefreshUtc >= RefreshInterval ||
			territoryId != this.refreshedTerritoryId)
		{
			this.lastRefreshUtc = now;
			this.lastFlushUtc = now;
			this.refreshedTerritoryId = territoryId;
			this.RefreshAll(localPlayer.EntityId, territoryId, now);
		}
		else
		{
			this.FlushIfDue(now);
		}
	}

	// Nearby change detection compared to PlayerTrack: https://github.com/kalilistic/PlayerTrack
	private unsafe void CheckPresence(uint localEntityId, uint territoryId, DateTime nowUtc)
	{
		this.presentNow.Clear();
		this.presentOrder.Clear();
		foreach (var gameObject in this.objectTable.PlayerObjects)
		{
			if (gameObject.ObjectKind != ObjectKind.Pc || gameObject.EntityId == localEntityId ||
				gameObject is not IPlayerCharacter character)
			{
				continue;
			}

			var native = (NativeCharacter*)character.Address;
			var contentId = native->ContentId;
			if (contentId == 0)
			{
				continue;
			}

			var fingerprint = NearbyCharactersService.Fingerprint(native);
			var wasInRange = this.inRange.TryGetValue(contentId, out var seenFingerprint);
			if (!wasInRange || seenFingerprint != fingerprint)
			{
				var data = NearbyCharactersService.SnapshotCharacter(character, territoryId);
				if (data != null)
				{
					if (wasInRange)
					{
						this.log.Verbose(
							$"Nearby change: {data.Name}, job {data.JobId} level {data.Level}, " +
							$"FC tag {data.FreeCompanyTag ?? "none"}, title {data.TitleId}, " +
							$"world {data.CurrentWorldId}.");
					}

					this.pendingSightings.Add((data, nowUtc));
					seenFingerprint = fingerprint;
				}
				else if (!wasInRange)
				{
					continue;
				}
			}

			this.presentNow[contentId] = seenFingerprint;
			this.presentOrder.Add((contentId, character.CurrentDistance));
		}

		foreach (var contentId in this.inRange.Keys)
		{
			if (!this.presentNow.ContainsKey(contentId))
			{
				this.pendingDepartures.Add((contentId, this.presenceSeenUtc));
			}
		}

		(this.inRange, this.presentNow) = (this.presentNow, this.inRange);
		(this.inRangeOrder, this.presentOrder) = (this.presentOrder, this.inRangeOrder);
		this.presenceSeenUtc = nowUtc;
	}

	private static unsafe int Fingerprint(NativeCharacter* native)
	{
		var hash = new HashCode();
		hash.AddBytes(native->Name);
		hash.AddBytes(native->FreeCompanyTag);
		hash.Add(native->HomeWorld);
		hash.Add(native->CurrentWorld);
		hash.Add(native->CharacterData.ClassJob);
		hash.Add(native->CharacterData.Level);
		hash.Add(native->CharacterData.TitleId);
		return hash.ToHashCode();
	}

	private void DepartAll()
	{
		foreach (var contentId in this.inRange.Keys)
		{
			this.pendingDepartures.Add((contentId, this.presenceSeenUtc));
		}

		this.inRange.Clear();
		this.inRangeOrder.Clear();
	}

	private void FlushIfDue(DateTime nowUtc)
	{
		if (!this.processing.IsCompleted || nowUtc - this.lastFlushUtc < FlushInterval ||
			(this.pendingSightings.Count == 0 && this.pendingDepartures.Count == 0 &&
				!this.isNearbyStale))
		{
			return;
		}

		this.lastFlushUtc = nowUtc;
		this.isNearbyStale = false;
		var sightings = this.pendingSightings.ToArray();
		var departures = this.pendingDepartures.ToArray();
		this.pendingSightings.Clear();
		this.pendingDepartures.Clear();
		this.processing = this.ProcessScanAsync(
			sightings, departures, this.inRangeOrder.ToArray(), nowUtc, isRefresh: false);
	}

	private void RefreshAll(uint localEntityId, uint territoryId, DateTime refreshUtc)
	{
		var snapshots = new List<(PlayerLocalData Data, DateTime SeenUtc)>();
		foreach (var gameObject in this.objectTable.PlayerObjects)
		{
			if (gameObject.ObjectKind != ObjectKind.Pc || gameObject.EntityId == localEntityId)
			{
				continue;
			}

			if (gameObject is not IPlayerCharacter character ||
				NearbyCharactersService.SnapshotCharacter(character, territoryId) is not { } data ||
				data.ContentId == 0)
			{
				continue;
			}

			snapshots.Add((data, refreshUtc));
		}

		var refreshed = snapshots.Select(sighting => sighting.Data.ContentId).ToHashSet();
		snapshots.AddRange(
			this.pendingSightings.Where(sighting => !refreshed.Contains(sighting.Data.ContentId)));
		var departures = this.pendingDepartures.ToArray();
		this.pendingSightings.Clear();
		this.pendingDepartures.Clear();
		this.isNearbyStale = false;
		this.processing = this.ProcessScanAsync(
			snapshots, departures, this.inRangeOrder.ToArray(), refreshUtc, isRefresh: true);
	}

	private void WriteRemaining()
	{
		this.DepartAll();
		try
		{
			this.processing.Wait(UnloadWriteTimeout);
			this.WriteSightings(this.pendingSightings, this.pendingDepartures);
		}
		catch (Exception ex)
		{
			this.log.Error(ex, "Failed to write the last nearby sightings.");
		}
	}

	private async Task ProcessScanAsync(
		IReadOnlyList<(PlayerLocalData Data, DateTime SeenUtc)> sightings,
		IReadOnlyList<(ulong ContentId, DateTime LastSeenUtc)> departures,
		IReadOnlyList<(ulong ContentId, byte Distance)> nearby, DateTime scanUtc,
		bool isRefresh)
	{
		try
		{
			await Task.Run(
					() => this.ProcessScan(sightings, departures, nearby, scanUtc, isRefresh),
					this.disposalCts.Token)
				.ConfigureAwait(false);
		}
		catch (OperationCanceledException)
		{
		}
		catch (Exception ex)
		{
			this.log.Error(ex, "Failed to process a nearby scan.");
		}
	}

	private void ProcessScan(
		IReadOnlyList<(PlayerLocalData Data, DateTime SeenUtc)> sightings,
		IReadOnlyList<(ulong ContentId, DateTime LastSeenUtc)> departures,
		IReadOnlyList<(ulong ContentId, byte Distance)> nearby, DateTime scanUtc,
		bool isRefresh)
	{
		this.WriteSightings(sightings, departures);
		this.characterDirectory.PromoteMatureConflictHolds(scanUtc);
		var stopwatch = Stopwatch.StartNew();
		this.RebuildNearby(nearby);
		var listed = $"listed {nearby.Count} nearby in {stopwatch.ElapsedMilliseconds} ms";
		if (isRefresh)
		{
			var gone = sightings.Count(sighting => sighting.SeenUtc != scanUtc);
			this.log.Verbose(
				$"Refreshed {sightings.Count - gone} sighting(s), wrote {gone} gone before the " +
				$"refresh, {listed}.");
		}
		else
		{
			this.log.Verbose(
				$"Wrote {sightings.Count} sighting(s) and {departures.Count} departure(s) " +
				$"between nearby refreshes, {listed}.");
		}

		this.RebuildQueueSnapshot();

		if (this.configuration.NearbySearchMode == QueueMode.Auto)
		{
			this.RunSearchOnce();
		}
	}

	private void WriteSightings(
		IReadOnlyList<(PlayerLocalData Data, DateTime SeenUtc)> sightings,
		IReadOnlyList<(ulong ContentId, DateTime LastSeenUtc)> departures)
	{
		var rows = sightings.Select(sighting =>
		{
			this.RecordRenameIfChanged(sighting.Data);
			this.RefetchIfFreeCompanyTagChanged(sighting.Data);
			return (
				sighting.Data, sighting.SeenUtc,
				GameDataResolver.IsFreeCompanyTagShown(this.dataManager, sighting.Data));
		}).ToArray();
		this.characterDirectory.UpsertSnapshots(rows);

		foreach (var (data, seenUtc) in sightings)
		{
			this.HandleNameReuseIfDetected(data, seenUtc);
			this.ResolvePinIfPending(data.ContentId);
		}

		this.characterDirectory.RecordDepartures(departures);
	}

	private void RebuildNearby(IReadOnlyList<(ulong ContentId, byte Distance)> nearby)
	{
		var nearbyKnown = nearby
			.OrderBy(member => member.Distance)
			.Select(member => this.characterDirectory.TryGetByContentId(member.ContentId))
			.OfType<KnownCharacter>()
			.ToArray();
		var history = NameHistoryLookup.Load(
			this.characterDirectory, this.lodestoneCache, this.dataManager,
			nearbyKnown.Select(known => known.Data.ContentId),
			nearbyKnown.Select(known => known.LodestoneId).OfType<ulong>());
		var liveList = new List<NearbyMemberViewModel>(nearbyKnown.Length);
		foreach (var known in nearbyKnown)
		{
			liveList.Add(this.BuildViewModel(known, history));
		}

		this.currentlyNearby = liveList;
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
		var profileParsedAtUtc = entry != null
			? this.echoList.ParsedAtUtc(entry.LodestoneId, entry.ResolvedAtUtc)
			: null;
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
		ulong? lodestoneId = null;
		try
		{
			if (this.echoList.TryGetByContentId(contentId) is { } pin)
			{
				this.reportImport.ResolvePin(pin);
				return;
			}

			MemberListEntry? searchEntry = null;
			LodestoneProfile? profile = null;
			var isPrivate = false;
			if (known.OverrideLodestoneId is { } overrideId)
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

				if (profile != null && !NearbyCharactersService.SameNameWorld(profile, known.Data))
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

			if (!this.characterDirectory.ClaimLodestoneId(
				contentId, lodestoneId.Value,
				isPrivate ? NearbyLookupState.AccessRestricted : NearbyLookupState.Found,
				releaseOthers: false, DateTime.UtcNow))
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
			this.MarkNearbyStaleIfListed(contentId);
			this.RebuildQueueSnapshot();
		}
	}

	private void MarkNearbyStaleIfListed(ulong contentId)
	{
		if (this.currentlyNearby.Any(member => member.KnownCharacter.Data.ContentId == contentId))
		{
			this.isNearbyStale = true;
		}
	}

	private ulong? FindUnheldCachedId(KnownCharacter known) =>
		this.lodestoneCache
			.FindIdsByName(known.Data.Name, known.Data.HomeWorldId)
			.Where(id => !this.echoList.IsPinnedLodestoneId(id) &&
				!this.characterDirectory.IsLodestoneIdHeldByOther(id, known.Data.ContentId))
			.Select(id => (ulong?)id)
			.FirstOrDefault();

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

			if (this.characterDirectory.TryGetByLodestoneId(cachedId) == null)
			{
				this.lodestoneCache.DeleteCharacter(cachedId);
			}
		}

		return (null, null, false);
	}

	private void MarkDeleted(KnownCharacter known, ulong lodestoneId)
	{
		this.characterDirectory.SetLookupResult(
			known.Data.ContentId, lodestoneId, NearbyLookupState.Deleted, null);
		this.log.Information($"{known.Data.Name} was deleted from The Lodestone ({lodestoneId}).");
	}

	private void ResolvePinIfPending(ulong contentId)
	{
		if (this.echoList.TryGetByContentId(contentId) is { } pin &&
			this.characterDirectory.TryGetByContentId(contentId) is
				{ LookupState: NearbyLookupState.Pending })
		{
			this.reportImport.ResolvePin(pin);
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
