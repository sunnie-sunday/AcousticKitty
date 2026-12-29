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

public sealed partial class NearbyCharactersService(
	IPlayerState playerState,
	IObjectTable objectTable,
	IClientState clientState,
	ICondition condition,
	IFramework framework,
	IDataManager dataManager,
	ILodestoneClient client,
	LodestoneCache lodestoneCache,
	EchoList echoList,
	StalkerAlert stalkerAlert,
	CharacterDirectory characterDirectory,
	Configuration configuration,
	GroupSearchService groupSearch,
	ReportImport reportImport,
	MemberProfileQueue memberProfiles,
	RosterQueue rosterQueue,
	IPluginLog log) : IDisposable
{
	private static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(10);
	private static readonly TimeSpan PresenceInterval = TimeSpan.FromMilliseconds(250);
	private static readonly TimeSpan FlushInterval = TimeSpan.FromSeconds(1);
	private static readonly TimeSpan UnloadWriteTimeout = TimeSpan.FromSeconds(5);
	private static readonly TimeSpan QueueRebuildInterval = TimeSpan.FromSeconds(1);
	private static readonly TimeSpan NoWorkPollInterval = TimeSpan.FromSeconds(1);
	private static readonly TimeSpan DrainFailureDelay = TimeSpan.FromSeconds(10);

	internal const int MaxQueueSnapshotSize = 5_000;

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

	private int overrideChangeCount;
	private ulong activeContentIdOrZero;
	private bool started;
	private bool isLoggingOut;

	private volatile IReadOnlyList<NearbyMemberViewModel> currentlyNearby =
		Array.Empty<NearbyMemberViewModel>();
	private volatile IReadOnlyList<KnownCharacter> queue = Array.Empty<KnownCharacter>();

	#region Public API

	public IReadOnlyList<NearbyMemberViewModel> CurrentlyNearby => this.currentlyNearby;

	public IReadOnlyList<KnownCharacter> Queue => this.queue;

	public bool QueueMightHaveMore => this.queue.Count >= MaxQueueSnapshotSize;

	public bool IsDraining => this.drainingFlag != 0;

	public int OverrideChangeCount => Volatile.Read(ref this.overrideChangeCount);

	public void Start()
	{
		if (this.started)
		{
			return;
		}

		this.started = true;
		clientState.Login += this.OnLogin;
		clientState.Logout += this.OnLogout;
		framework.Update += this.OnFrameworkUpdate;
		this.RebuildQueueSnapshot();
		this.RunSearchIfAuto();
	}

	public void RunSearchOnce()
	{
		if (Interlocked.CompareExchange(ref this.drainingFlag, 1, 0) != 0)
		{
			return;
		}

		var stop = CancellationTokenSource.CreateLinkedTokenSource(this.disposalCts.Token);
		this.drainStopCts = stop;
		_ = Task.Run(() => this.DrainQueueAsync(stop));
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
				characterDirectory.QueueOverride(contentId, lodestoneId, queuedAtUtc);
				Interlocked.Increment(ref this.overrideChangeCount);
				this.MarkNearbyStaleIfListed(contentId);
				this.ForceQueueRebuild();
				this.RunSearchIfAuto();
			}
			catch (Exception ex)
			{
				log.Error(ex, $"Failed to queue the manual Lodestone ID {lodestoneId}.");
			}
		});
	}

	public void Dispose()
	{
		framework.Update -= this.OnFrameworkUpdate;
		clientState.Login -= this.OnLogin;
		clientState.Logout -= this.OnLogout;
		this.WriteRemaining();
		this.disposalCts.Cancel();
	}

	#endregion

	#region Private Implementation

	private void OnLogin()
	{
		if (!clientState.IsLoggedIn)
		{
			return;
		}

		this.isLoggingOut = false;
		stalkerAlert.Reset();
	}

	private void OnLogout(int type, int code)
	{
		this.isLoggingOut = true;
		this.DepartAll();
	}

	private void OnFrameworkUpdate(IFramework unused)
	{
		var now = DateTime.UtcNow;
		if (!this.isLoggingOut && clientState.IsLoggedIn &&
			playerState.IsLoaded && objectTable.LocalPlayer is { } localPlayer &&
			!condition[ConditionFlag.BetweenAreas] &&
			!condition[ConditionFlag.BetweenAreas51])
		{
			// Duty Recorder playback skip was compared to PlayerTrack: https://github.com/kalilistic/PlayerTrack
			if (condition[ConditionFlag.DutyRecorderPlayback])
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
		var territoryId = clientState.TerritoryType;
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
		foreach (var gameObject in objectTable.PlayerObjects)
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

			stalkerAlert.Check(contentId, character, territoryId);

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
		foreach (var gameObject in objectTable.PlayerObjects)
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
				log.Warning("Timeout writing the last nearby sightings.");
				return;
			}

			this.WriteSightings(this.pendingSightings, this.pendingDepartures);
		}
		catch (Exception ex)
		{
			log.Error(ex, "Failed to write the last nearby sightings.");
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
						characterDirectory.PromoteMatureConflictHolds(scanUtc);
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
			log.Error(ex, "Failed to process a nearby scan.");
		}
	}

	private void RunSearchIfAuto()
	{
		if (configuration.NearbySearchMode == QueueMode.Auto)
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
			var known = characterDirectory.TryGetByContentId(data.ContentId);
			this.RecordRenameIfChanged(known, data);
			this.RefetchIfFreeCompanyTagChanged(known, data);
		}

		characterDirectory.UpsertSnapshots(sightings
			.Select(sighting => this.UpsertRow(sighting.Data, sighting.SeenUtc))
			.ToArray());

		foreach (var (data, seenUtc) in sightings)
		{
			this.HandleNameReuseIfDetected(data, seenUtc);
			this.ResolvePinIfPending(data.ContentId);
		}

		characterDirectory.RecordDepartures(departures);
	}

	private (PlayerLocalData, DateTime, bool) UpsertRow(PlayerLocalData data, DateTime seenUtc) =>
		(data, seenUtc, GameDataResolver.IsFreeCompanyTagShown(dataManager, data));

	private void RebuildNearby(IReadOnlyList<(ulong ContentId, byte Distance)> nearby) =>
		this.currentlyNearby = this.BuildViewModels(
			nearby.OrderBy(member => member.Distance).Select(member => member.ContentId));

	private NearbyMemberViewModel[] BuildViewModels(IEnumerable<ulong> contentIds)
	{
		var rows = contentIds
			.Select(characterDirectory.TryGetByContentId)
			.OfType<KnownCharacter>()
			.ToArray();
		var history = NameHistoryLookup.Load(
			characterDirectory, lodestoneCache, dataManager,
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
				!GameDataResolver.IsFreeCompanyTagShown(dataManager, data)))
		{
			return;
		}

		characterDirectory.QueueRefetch(data.ContentId);
	}

	private void RecordRenameIfChanged(KnownCharacter? known, PlayerLocalData data) =>
		CharacterTransferRecorder.RecordIfMoved(
			characterDirectory, dataManager, known, data.Name, data.HomeWorldId);

	private void HandleNameReuseIfDetected(PlayerLocalData data, DateTime seenUtc)
	{
		var priorHolder = characterDirectory.TryGetActiveHolder(
			data.Name, data.HomeWorldId, data.ContentId);
		if (priorHolder == null || priorHolder.LastSeenUtc > seenUtc)
		{
			return;
		}

		characterDirectory.SetLookupResult(
			priorHolder.Data.ContentId, priorHolder.LodestoneId, NearbyLookupState.Transferred,
			null, clearOverride: false);

		if (characterDirectory.TryGetByContentId(data.ContentId)?.LodestoneId != null)
		{
			return;
		}

		if (!echoList.IsPinned(data.ContentId, null))
		{
			characterDirectory.SetLookupResult(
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
				this.queue = characterDirectory.GetPending(MaxQueueSnapshotSize);
				if (this.queue.Count > 0)
				{
					log.Verbose(
						$"Profile queue updated: {this.queue.Count} character(s) in " +
						$"{stopwatch.ElapsedMilliseconds} ms.");
				}
			}
			catch (Exception ex)
			{
				log.Error(ex, "Failed to update the profile queue.");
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

	private NearbyMemberViewModel BuildViewModel(KnownCharacter known, NameHistoryLookup history)
	{
		var isPinned = echoList.IsPinned(known.Data.ContentId, known.LodestoneId);
		var entry = known.LodestoneId is { } lodestoneId
			? lodestoneCache.TryGetById(lodestoneId)
			: null;
		var profile = entry?.ToProfile(known.LookupState == NearbyLookupState.AccessRestricted);
		var profileParsedAtUtc = entry != null
			? echoList.ParsedAtUtc(entry.LodestoneId, entry.ResolvedAtUtc)
			: null;
		var avatarUrlHash = entry?.AvatarUrlHash;

		var worldName = GameDataResolver.ResolveWorldName(dataManager, known.Data.HomeWorldId);
		var dataCenterName =
			GameDataResolver.ResolveDataCenterName(dataManager, known.Data.HomeWorldId);

		var isSearching = known.Data.ContentId == Volatile.Read(ref this.activeContentIdOrZero);
		return new NearbyMemberViewModel(
			known, isPinned, profile, avatarUrlHash, isSearching, worldName, dataCenterName,
			profileParsedAtUtc, known.LookupState == NearbyLookupState.ConflictHold,
			history.For(known, known.LodestoneId, profile));
	}

	/// <summary>
	/// Loop for the profiles queue running one lookup per pass.
	/// The head of the queue is read again before every lookup to handle priority changes.
	/// </summary>
	private async Task DrainQueueAsync(CancellationTokenSource stop)
	{
		var cancellationToken = stop.Token;
		try
		{
			while (!cancellationToken.IsCancellationRequested)
			{
				try
				{
					await this.DrainNextAsync(cancellationToken).ConfigureAwait(false);
				}
				catch (Exception ex) when (ex is not OperationCanceledException ||
					!cancellationToken.IsCancellationRequested)
				{
					log.Error(ex, "The Lodestone profile queue failed.");
					await Task.Delay(DrainFailureDelay, cancellationToken).ConfigureAwait(false);
				}
			}
		}
		catch (OperationCanceledException)
		{
		}
		finally
		{
			this.drainStopCts = null;
			stop.Dispose();
			this.drainingFlag = 0;
		}
	}

	private async Task DrainNextAsync(CancellationToken cancellationToken)
	{
		await client.WaitUntilAvailableAsync(cancellationToken).ConfigureAwait(false);

		if (await memberProfiles.TryFetchNextAsync(cancellationToken).ConfigureAwait(false))
		{
			return;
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

	private KnownCharacter? TryGetNextPending()
	{
		try
		{
			return characterDirectory.GetPending(1).FirstOrDefault();
		}
		catch (Exception ex)
		{
			log.Error(ex, "Failed to read the Lodestone queue.");
			return null;
		}
	}

	private async Task ResolveOneAsync(KnownCharacter known, CancellationToken cancellationToken)
	{
		var contentId = known.Data.ContentId;
		Volatile.Write(ref this.activeContentIdOrZero, contentId);
		try
		{
			if (echoList.TryGetByContentId(contentId) is { } pin)
			{
				reportImport.ResolvePin(pin);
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
			log.Warning($"Postponed {known.Data.Name}'s Lodestone lookup: {ex.Message}");
		}
		catch (Exception ex) when (ex is not OperationCanceledException)
		{
			log.Error(ex, "Failed to resolve a nearby character's Lodestone profile.");
			characterDirectory.SetLookupResult(
				contentId, known.LodestoneId, NearbyLookupState.Pending, ex.Message,
				clearOverride: false, lookedUp: known);
		}
		finally
		{
			Volatile.Write(ref this.activeContentIdOrZero, 0UL);
			if (known.OverrideLodestoneId != null)
			{
				Interlocked.Increment(ref this.overrideChangeCount);
			}

			this.MarkNearbyStaleIfListed(contentId);
			this.RebuildQueueSnapshot();
		}
	}

	private async Task<Lookup?> FindIdAsync(
		KnownCharacter known, CancellationToken cancellationToken)
	{
		if (known.OverrideLodestoneId is { } overrideId &&
			await this.VerifyOverrideAsync(overrideId, known, cancellationToken)
				.ConfigureAwait(false) is { } typed)
		{
			return typed;
		}

		if (known.LodestoneId is { } storedId)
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
				GameDataResolver.ResolveWorldName(dataManager, known.Data.HomeWorldId);
			if (await client
				.SearchCharacterAsync(
					known.Data.Name, worldName, dataManager, cancellationToken)
				.ConfigureAwait(false) is { } entry)
			{
				return new Lookup(entry.CharacterId, null, false, entry);
			}
		}

		this.MarkHidden(known);
		return null;
	}

	private async Task<Lookup?> VerifyOverrideAsync(
		ulong overrideId, KnownCharacter known, CancellationToken cancellationToken)
	{
		try
		{
			var lookup =
				await this.FetchByIdAsync(overrideId, cancellationToken).ConfigureAwait(false);
			if (lookup.Profile is not { } profile ||
				NearbyCharactersService.SameNameWorld(profile, known.Data))
			{
				return lookup;
			}
		}
		catch (LodestoneNotFoundException)
		{
		}

		log.Information($"Skipped wrong Lodestone ID {overrideId} for {known.Data.Name}.");
		return null;
	}

	private async Task<Lookup> FetchByIdAsync(
		ulong lodestoneId, CancellationToken cancellationToken)
	{
		try
		{
			var profile = await client
				.GetProfileAsync(lodestoneId, dataManager, cancellationToken)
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
		if (!characterDirectory.ClaimLodestoneId(
			known.Data.ContentId, lodestoneId,
			isPrivate ? NearbyLookupState.AccessRestricted : NearbyLookupState.Found,
			releaseOthers: false, DateTime.UtcNow, lookedUp: known))
		{
			return;
		}

		if (searchEntry != null)
		{
			lodestoneCache.SaveResolvedIds([searchEntry], DateTime.UtcNow, freeCompanyKnown: true);
			rosterQueue.RecordTagAndBackfill(
				known, searchEntry.FreeCompanyId, searchEntry.FreeCompanyName);
		}
		else if (profile != null)
		{
			var fetchedAtUtc = DateTime.UtcNow;
			lodestoneCache.SaveCachedProfile(profile, fetchedAtUtc);
			groupSearch.ApplyFetchedProfile(lodestoneId, profile, fetchedAtUtc);
			rosterQueue.RecordTagAndBackfill(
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
		lodestoneCache
			.FindIdsByName(known.Data.Name, known.Data.HomeWorldId)
			.Where(id => !echoList.IsPinnedLodestoneId(id) &&
				!characterDirectory.IsLodestoneIdHeldByOther(id, known.Data.ContentId))
			.Select(id => (ulong?)id)
			.FirstOrDefault();

	private static bool SameNameWorld(LodestoneProfile profile, PlayerLocalData data) =>
		CharacterKey.SameNameWorld(profile.Name, profile.HomeWorldId, data.Name, data.HomeWorldId);

	private bool IsPastNameWorld(LodestoneProfile profile, KnownCharacter known)
	{
		var worldName = GameDataResolver.ResolveWorldName(dataManager, profile.HomeWorldId);
		return characterDirectory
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

			lodestoneCache.SaveCachedProfile(profile, DateTime.UtcNow);
		}
		catch (LodestoneNotFoundException)
		{
			if (characterDirectory.TryGetByLodestoneId(cachedId) is {
				LookupState: NearbyLookupState.Found or NearbyLookupState.AccessRestricted,
			} owner)
			{
				this.MarkDeleted(owner, cachedId);
			}

			if (characterDirectory.TryGetByLodestoneId(cachedId) == null)
			{
				lodestoneCache.DeleteCharacter(cachedId);
			}
		}

		return null;
	}

	private void MarkDeleted(KnownCharacter known, ulong lodestoneId)
	{
		characterDirectory.SetLookupResult(
			known.Data.ContentId, lodestoneId, NearbyLookupState.Deleted, null, lookedUp: known);
		log.Information($"{known.Data.Name} was deleted from The Lodestone ({lodestoneId}).");
	}

	private void ResolvePinIfPending(ulong contentId)
	{
		if (echoList.TryGetByContentId(contentId) is { } pin &&
			characterDirectory.TryGetByContentId(contentId) is
				{ LookupState: NearbyLookupState.Pending })
		{
			reportImport.ResolvePin(pin);
		}
	}

	private void CheckUnseenFreeCompany(ulong lodestoneId)
	{
		if (lodestoneCache.TryGetById(lodestoneId) is
			{ FreeCompanyId: { } freeCompanyId, FreeCompanyName: { } freeCompanyName })
		{
			_ = rosterQueue.ForceResolveFreeCompanyRosterAsync(freeCompanyId, freeCompanyName);
		}
	}

	private void MarkHidden(KnownCharacter known)
	{
		characterDirectory.SetLookupResult(
			known.Data.ContentId, null, NearbyLookupState.NotFound, null, lookedUp: known);
		rosterQueue.BackfillByTag(known);
	}

	private sealed record Lookup(
		ulong LodestoneId, LodestoneProfile? Profile, bool IsPrivate,
		MemberListEntry? SearchEntry = null);

	#endregion
}
