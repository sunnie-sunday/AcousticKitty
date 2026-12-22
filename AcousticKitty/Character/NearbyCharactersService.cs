// SPDX-License-Identifier: GPL-3.0-or-later
// SPDX-FileCopyrightText: 2026 https://echo-unvaulted.net
// SPDX-FileType: SOURCE
// SPDX-FileContributor: Contributions by /xivg/

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AcousticKitty.Common;
using AcousticKitty.Lodestone;
using AcousticKitty.Echo;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.ClientState.Objects.Types;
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
				this.ForceQueueRebuild();
				this.RunSearchIfAuto();
			}
			catch (Exception ex)
			{
				this.log.Error(ex, $"Failed to queue the manual Lodestone ID {lodestoneId}.");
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
		if (this.playerState.IsLoaded && this.objectTable.LocalPlayer is { } localPlayer &&
			!this.condition[ConditionFlag.BetweenAreas] &&
			!this.condition[ConditionFlag.BetweenAreas51])
		{
			// Duty Recorder playback skip was compared to PlayerTrack: https://github.com/kalilistic/PlayerTrack
			if (this.condition[ConditionFlag.DutyRecorderPlayback])
			{
				this.DepartAll();
			}
			else
			{
				this.Scan(localPlayer.EntityId, now);
			}
		}

		this.FlushIfDue(now);
	}

	private void Scan(uint localEntityId, DateTime nowUtc)
	{
		var territoryId = this.clientState.TerritoryType;
		if (nowUtc - this.lastPresenceCheckUtc >= PresenceInterval)
		{
			this.lastPresenceCheckUtc = nowUtc;
			this.CheckPresence(localEntityId, territoryId, nowUtc);
		}

		if (this.processing.IsCompleted &&
			(nowUtc - this.lastRefreshUtc >= RefreshInterval ||
				territoryId != this.refreshedTerritoryId))
		{
			this.lastRefreshUtc = nowUtc;
			this.refreshedTerritoryId = territoryId;
			this.RefreshAll(localEntityId, territoryId, nowUtc);
		}
	}

	// Nearby change detection compared to PlayerTrack: https://github.com/kalilistic/PlayerTrack
	private unsafe void CheckPresence(uint localEntityId, uint territoryId, DateTime nowUtc)
	{
		this.presentNow.Clear();
		this.presentOrder.Clear();
		foreach (var gameObject in this.objectTable.PlayerObjects)
		{
			if (!NearbyCharactersService.IsOtherPlayer(
				gameObject, localEntityId, out var character))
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

		this.StartWrite(this.pendingSightings.ToArray(), nowUtc);
	}

	private void RefreshAll(uint localEntityId, uint territoryId, DateTime refreshUtc)
	{
		var snapshots = new List<(PlayerLocalData Data, DateTime SeenUtc)>();
		foreach (var gameObject in this.objectTable.PlayerObjects)
		{
			if (NearbyCharactersService.IsOtherPlayer(
					gameObject, localEntityId, out var character) &&
				NearbyCharactersService.SnapshotCharacter(character, territoryId) is
					{ ContentId: not 0 } data)
			{
				snapshots.Add((data, refreshUtc));
			}
		}

		var refreshed = snapshots.Select(sighting => sighting.Data.ContentId).ToHashSet();
		snapshots.AddRange(
			this.pendingSightings.Where(sighting => !refreshed.Contains(sighting.Data.ContentId)));
		this.StartWrite(snapshots, refreshUtc);
	}

	private void StartWrite(
		IReadOnlyList<(PlayerLocalData Data, DateTime SeenUtc)> sightings, DateTime nowUtc)
	{
		var departures = this.pendingDepartures.ToArray();
		this.pendingSightings.Clear();
		this.pendingDepartures.Clear();
		this.isNearbyStale = false;
		this.lastFlushUtc = nowUtc;
		this.processing = this.ProcessScanAsync(
			sightings, departures, this.inRangeOrder.ToArray(), nowUtc);
	}

	private static bool IsOtherPlayer(
		IGameObject gameObject, uint localEntityId,
		[NotNullWhen(true)] out IPlayerCharacter? character)
	{
		character = gameObject as IPlayerCharacter;
		return character != null && gameObject.ObjectKind == ObjectKind.Pc &&
			gameObject.EntityId != localEntityId;
	}

	/// <summary>
	/// Writes the last sightings and departures synchronously.
	/// Runs on the framework thread (<c>CanUnloadAsync: false</c>).
	/// Gives up if the write takes longer than <see cref="UnloadWriteTimeout"/>.
	/// </summary>
	private void WriteRemaining()
	{
		this.DepartAll();
		try
		{
			if (!this.processing.Wait(UnloadWriteTimeout))
			{
				this.log.Warning("Timeout writing the last nearby sightings.");
				return;
			}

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
		IReadOnlyList<(ulong ContentId, byte Distance)> nearby, DateTime scanUtc)
	{
		try
		{
			await Task.Run(
					() =>
					{
						this.WriteSightings(sightings, departures);
						this.characterDirectory.PromoteMatureConflictHolds(scanUtc);
						this.RebuildNearby(nearby);
						this.RebuildQueueSnapshot();
						this.RunSearchIfAuto();
					},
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

	private void RunSearchIfAuto()
	{
		if (this.configuration.NearbySearchMode == QueueMode.Auto)
		{
			this.RunSearchOnce();
		}
	}

	private void WriteSightings(
		IReadOnlyList<(PlayerLocalData Data, DateTime SeenUtc)> sightings,
		IReadOnlyList<(ulong ContentId, DateTime LastSeenUtc)> departures)
	{
		foreach (var (data, _) in sightings)
		{
			var known = this.characterDirectory.TryGetByContentId(data.ContentId);
			this.RecordRenameIfChanged(known, data);
			this.RefetchIfFreeCompanyTagChanged(known, data);
		}

		this.characterDirectory.UpsertSnapshots(sightings
			.Select(sighting => this.UpsertRow(sighting.Data, sighting.SeenUtc))
			.ToArray());

		foreach (var (data, seenUtc) in sightings)
		{
			this.HandleNameReuseIfDetected(data, seenUtc);
			this.ResolvePinIfPending(data.ContentId);
		}

		this.characterDirectory.RecordDepartures(departures);
	}

	private (PlayerLocalData, DateTime, bool) UpsertRow(PlayerLocalData data, DateTime seenUtc) =>
		(data, seenUtc, GameDataResolver.IsFreeCompanyTagShown(this.dataManager, data));

	private void RebuildNearby(IReadOnlyList<(ulong ContentId, byte Distance)> nearby) =>
		this.currentlyNearby = this.BuildViewModels(
			nearby.OrderBy(member => member.Distance).Select(member => member.ContentId));

	private NearbyMemberViewModel[] BuildViewModels(IEnumerable<ulong> contentIds)
	{
		var rows = contentIds
			.Select(this.characterDirectory.TryGetByContentId)
			.OfType<KnownCharacter>()
			.ToArray();
		var history = NameHistoryLookup.Load(
			this.characterDirectory, this.lodestoneCache, this.dataManager,
			rows.Select(known => known.Data.ContentId),
			rows.Select(known => known.LodestoneId).OfType<ulong>());
		return rows.Select(known => this.BuildViewModel(known, history)).ToArray();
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

	private void RefetchIfFreeCompanyTagChanged(KnownCharacter? known, PlayerLocalData data)
	{
		if (known is not { LookupState: NearbyLookupState.Found, LodestoneId: not null } ||
			known.Data.HomeWorldId != data.HomeWorldId ||
			known.Data.FreeCompanyTag == data.FreeCompanyTag ||
			(data.FreeCompanyTag == null &&
				!GameDataResolver.IsFreeCompanyTagShown(this.dataManager, data)))
		{
			return;
		}

		this.characterDirectory.QueueRefetch(data.ContentId);
	}

	private void RecordRenameIfChanged(KnownCharacter? known, PlayerLocalData data) =>
		CharacterTransferRecorder.RecordIfMoved(
			this.characterDirectory, this.dataManager, known, data.Name, data.HomeWorldId);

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
						$"Profile queue updated: {this.queue.Count} character(s) in " +
						$"{stopwatch.ElapsedMilliseconds} ms.");
				}
			}
			catch (Exception ex)
			{
				this.log.Error(ex, "Failed to update the profile queue.");
			}
			finally
			{
				Interlocked.Exchange(ref this.queueRebuildInFlight, 0);
			}
		});
	}

	private void ForceQueueRebuild()
	{
		this.lastQueueRebuildUtc = DateTime.MinValue;
		this.RebuildQueueSnapshot();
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

	/// <summary>
	/// Loop for the profiles queue running one lookup per pass.
	/// The head of the queue is read again before every lookup to handle priority changes.
	/// </summary>
	private async Task DrainQueueAsync()
	{
		this.drainStopCts = CancellationTokenSource.CreateLinkedTokenSource(this.disposalCts.Token);
		var cancellationToken = this.drainStopCts.Token;
		try
		{
			while (true)
			{
				await this.client.WaitUntilAvailableAsync(cancellationToken).ConfigureAwait(false);

				if (await this.memberProfiles
					.TryFetchNextAsync(cancellationToken)
					.ConfigureAwait(false))
				{
					continue;
				}

				if (this.TryGetNextPending() is { } next)
				{
					await this.ResolveOneAsync(next, cancellationToken).ConfigureAwait(false);
				}
				else
				{
					await Task.Delay(NoWorkPollInterval, cancellationToken).ConfigureAwait(false);
				}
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

	private KnownCharacter? TryGetNextPending()
	{
		try
		{
			return this.characterDirectory.GetPending(1).FirstOrDefault();
		}
		catch (Exception ex)
		{
			this.log.Error(ex, "Failed to read the Lodestone queue; retrying shortly.");
			return null;
		}
	}

	private async Task ResolveOneAsync(KnownCharacter known, CancellationToken cancellationToken)
	{
		var contentId = known.Data.ContentId;
		this.activeContentIdOrZero = contentId;
		try
		{
			if (this.echoList.TryGetByContentId(contentId) is { } pin)
			{
				this.reportImport.ResolvePin(pin);
			}
			else if (await this.FindIdAsync(known, cancellationToken).ConfigureAwait(false) is
				{ } lookup)
			{
				this.SaveLookup(known, lookup);
			}
		}
		catch (Exception ex) when (
			ex is LodestoneNotFoundException or LodestoneAccessRestrictedException)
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

	private async Task<Lookup?> FindIdAsync(
		KnownCharacter known, CancellationToken cancellationToken)
	{
		if (known.OverrideLodestoneId is { } overrideId)
		{
			var lookup = await this.FetchByIdAsync(overrideId, cancellationToken)
				.ConfigureAwait(false);
			if (lookup.Profile is not { } profile ||
				NearbyCharactersService.SameNameWorld(profile, known.Data))
			{
				return lookup;
			}
		}
		else if (known.LodestoneId is { } storedId)
		{
			try
			{
				return await this.FetchByIdAsync(storedId, cancellationToken).ConfigureAwait(false);
			}
			catch (LodestoneNotFoundException)
			{
				this.MarkDeleted(known, storedId);
				return null;
			}
		}
		else
		{
			if (this.FindUnheldCachedId(known) is { } cachedId &&
				await this.VerifyCachedIdAsync(cachedId, known, cancellationToken)
					.ConfigureAwait(false) is { } verified)
			{
				return verified;
			}

			var worldName =
				GameDataResolver.ResolveWorldName(this.dataManager, known.Data.HomeWorldId);
			if (await this.client
				.SearchCharacterAsync(
					known.Data.Name, worldName, this.dataManager, cancellationToken)
				.ConfigureAwait(false) is { } entry)
			{
				return new Lookup(entry.CharacterId, null, false, entry);
			}
		}

		this.MarkHidden(known);
		return null;
	}

	private async Task<Lookup> FetchByIdAsync(
		ulong lodestoneId, CancellationToken cancellationToken)
	{
		try
		{
			var profile = await this.client
				.GetProfileAsync(lodestoneId, this.dataManager, cancellationToken)
				.ConfigureAwait(false);
			return new Lookup(lodestoneId, profile, false);
		}
		catch (LodestoneAccessRestrictedException)
		{
			return new Lookup(lodestoneId, null, true);
		}
	}

	private void SaveLookup(KnownCharacter known, Lookup lookup)
	{
		var (lodestoneId, profile, isPrivate, searchEntry) = lookup;
		if (!this.characterDirectory.ClaimLodestoneId(
			known.Data.ContentId, lodestoneId,
			isPrivate ? NearbyLookupState.AccessRestricted : NearbyLookupState.Found,
			releaseOthers: false, DateTime.UtcNow))
		{
			return;
		}

		if (searchEntry != null)
		{
			this.lodestoneCache.SaveResolvedId(
				lodestoneId, searchEntry.Name, searchEntry.HomeWorldId, DateTime.UtcNow,
				searchEntry.AvatarUrlHash, searchEntry.FreeCompanyId,
				searchEntry.FreeCompanyName, freeCompanyKnown: true);
			this.rosterQueue.RecordTagAndBackfill(
				known, searchEntry.FreeCompanyId, searchEntry.FreeCompanyName);
		}
		else if (profile != null)
		{
			var fetchedAtUtc = DateTime.UtcNow;
			this.lodestoneCache.SaveCachedProfile(profile, fetchedAtUtc);
			this.groupSearch.ApplyFetchedProfile(lodestoneId, profile, fetchedAtUtc);
			this.rosterQueue.RecordTagAndBackfill(
				known, profile.FreeCompanyId, profile.FreeCompanyName);
		}

		if (isPrivate || profile is { IsPartiallyPrivate: true, FreeCompanyId: null })
		{
			this.CheckUnseenFreeCompany(lodestoneId);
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
		CharacterKey.SameNameWorld(profile.Name, profile.HomeWorldId, data.Name, data.HomeWorldId);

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

	private async Task<Lookup?> VerifyCachedIdAsync(
		ulong cachedId, KnownCharacter known, CancellationToken cancellationToken)
	{
		try
		{
			var lookup =
				await this.FetchByIdAsync(cachedId, cancellationToken).ConfigureAwait(false);
			if (lookup.Profile is not { } profile ||
				NearbyCharactersService.SameNameWorld(profile, known.Data) ||
				this.IsPastNameWorld(profile, known))
			{
				return lookup;
			}

			this.lodestoneCache.SaveCachedProfile(profile, DateTime.UtcNow);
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

		return null;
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
		this.rosterQueue.BackfillByTag(known);
	}

	private sealed record Lookup(
		ulong LodestoneId, LodestoneProfile? Profile, bool IsPrivate,
		MemberListEntry? SearchEntry = null);

	#endregion
}
