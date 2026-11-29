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
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Plugin.Services;
using NativeCharacter = FFXIVClientStructs.FFXIV.Client.Game.Character.Character;

namespace AcousticKitty.Character;

public sealed partial class NearbyCharactersService : IDisposable
{
	private static readonly TimeSpan ScanInterval = TimeSpan.FromSeconds(10);
	private static readonly TimeSpan QueueRebuildInterval = TimeSpan.FromSeconds(1);
	private static readonly TimeSpan PeriodicUpkeepInterval = TimeSpan.FromMinutes(15);
	private static readonly TimeSpan NoWorkPollInterval = TimeSpan.FromSeconds(1);

	internal const int MaxQueueSnapshotSize = 5_000;

	private readonly IPlayerState playerState;
	private readonly IObjectTable objectTable;
	private readonly IClientState clientState;
	private readonly IFramework framework;
	private readonly IDataManager dataManager;
	private readonly ILodestoneClient client;
	private readonly LodestoneCache lodestoneCache;
	private readonly EchoList echoList;
	private readonly CharacterDirectory characterDirectory;
	private readonly Configuration configuration;
	private readonly AvatarWorldHistoryService avatarWorldHistory;
	private readonly GroupSearchService groupSearch;
	private readonly FreeCompanyIdIndex freeCompanyIdIndex;
	private readonly ProfileRefresh profileRefresh;
	private readonly IPluginLog log;
	private readonly CancellationTokenSource disposalCts = new();

	private DateTime lastScanUtc = DateTime.MinValue;
	private DateTime lastQueueRebuildUtc = DateTime.MinValue;
	private int queueRebuildInFlight;
	private DateTime lastPeriodicUpkeepUtc = DateTime.MinValue;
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
		IFramework framework,
		IDataManager dataManager,
		ILodestoneClient client,
		LodestoneCache lodestoneCache,
		EchoList echoList,
		CharacterDirectory characterDirectory,
		Configuration configuration,
		AvatarWorldHistoryService avatarWorldHistory,
		GroupSearchService groupSearch,
		FreeCompanyIdIndex freeCompanyIdIndex,
		ProfileRefresh profileRefresh,
		IPluginLog log)
	{
		this.playerState = playerState;
		this.objectTable = objectTable;
		this.clientState = clientState;
		this.framework = framework;
		this.dataManager = dataManager;
		this.client = client;
		this.lodestoneCache = lodestoneCache;
		this.echoList = echoList;
		this.characterDirectory = characterDirectory;
		this.configuration = configuration;
		this.avatarWorldHistory = avatarWorldHistory;
		this.groupSearch = groupSearch;
		this.freeCompanyIdIndex = freeCompanyIdIndex;
		this.profileRefresh = profileRefresh;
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

	public void StopSearch() => this.drainStopCts?.Cancel();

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

				if (this.configuration.NearbySearchMode == NearbySearchMode.Auto)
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
		this.disposalCts.Dispose();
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
			var nameWorldKey = CharacterKey.Build(data.Name, data.HomeWorldId);
			return (data.ContentId, nameWorldKey, data, scanUtc,
				GameDataResolver.IsFreeCompanyTagShown(this.dataManager, data));
		}).ToArray();
		this.characterDirectory.UpsertSnapshots(rows);

		foreach (var data in snapshots)
		{
			this.HandleNameReuseIfDetected(data, scanUtc);
			this.QueuePinnedFetchIfUnresolved(data.ContentId, scanUtc);
		}

		this.characterDirectory.PromoteMatureConflictHolds(scanUtc);

		var nameHistories =
			this.characterDirectory.GetNameHistories(snapshots.Select(data => data.ContentId));
		var liveList = new List<NearbyMemberViewModel>(snapshots.Count);
		foreach (var data in snapshots)
		{
			if (this.characterDirectory.TryGetByContentId(data.ContentId) is { } known)
			{
				liveList.Add(this.BuildViewModel(
					known, nameHistories.GetValueOrDefault(data.ContentId)));
			}
		}

		this.currentlyNearby = liveList;
		this.RebuildQueueSnapshot();
		this.RunPeriodicUpkeepIfDue();

		if (this.configuration.NearbySearchMode == NearbySearchMode.Auto)
		{
			this.RunSearchOnce();
		}
	}

	private void RunPeriodicUpkeepIfDue()
	{
		var now = DateTime.UtcNow;
		if (now - this.lastPeriodicUpkeepUtc < PeriodicUpkeepInterval)
		{
			return;
		}

		this.lastPeriodicUpkeepUtc = now;

		var cap = DatabaseCapEnforcer.ResolveCap(this.configuration.DatabaseCacheTier);
		DatabaseCapEnforcer.EnforceHidden(this.characterDirectory, this.echoList, cap);
		DatabaseCapEnforcer.EnforceUnseen(
			this.characterDirectory, this.lodestoneCache, this.echoList, cap);
		DatabaseCapEnforcer.EnforceMatched(
			this.characterDirectory, this.lodestoneCache, this.echoList, cap);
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

		if (known.Data.Name == data.Name && known.Data.HomeWorldId == data.HomeWorldId)
		{
			return;
		}

		CharacterTransferRecorder.Record(
			this.characterDirectory, this.lodestoneCache, this.dataManager,
			data.ContentId, known.Data.Name, known.Data.HomeWorldId, known.LastSeenUtc,
			data.Name, data.HomeWorldId, known.LodestoneId);
	}

	private void HandleNameReuseIfDetected(PlayerLocalData data, DateTime seenUtc)
	{
		var nameWorldKey = CharacterKey.Build(data.Name, data.HomeWorldId);
		var priorHolder = this.characterDirectory.TryGetActiveHolder(nameWorldKey, data.ContentId);
		if (priorHolder == null || priorHolder.LastSeenUtc > seenUtc)
		{
			return;
		}

		if (priorHolder.LodestoneId is { } priorLodestoneId &&
			this.echoList.IsPinned(priorHolder.Data.ContentId, priorLodestoneId))
		{
			this.lodestoneCache.SavePinnedProfileSnapshot(
				priorLodestoneId, nameWorldKey,
				priorHolder.LookupState == NearbyLookupState.AccessRestricted);
		}

		this.characterDirectory.SetLookupResult(
			priorHolder.Data.ContentId, priorHolder.LodestoneId, NearbyLookupState.Transferred,
			null, clearOverride: false);

		if (this.characterDirectory.TryGetByContentId(data.ContentId)?.LodestoneId != null)
		{
			return;
		}

		this.lodestoneCache.DeleteCharacters(new[] { nameWorldKey });
		if (!this.echoList.IsPinned(data.ContentId, null))
		{
			this.characterDirectory.SetLookupResult(
				data.ContentId, null, NearbyLookupState.ConflictHold, null,
				priorityAtUtc: seenUtc + CharacterDirectory.ReuseHoldDuration);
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
				this.log.Verbose(
					$"Rebuilt Lodestone queue snapshot: {this.queue.Count} row(s) in " +
					$"{stopwatch.ElapsedMilliseconds} ms.");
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

	private NearbyMemberViewModel BuildViewModel(
		KnownCharacter known, IReadOnlyList<NameHistoryEntry>? nameHistory)
	{
		var cacheKey = CharacterKey.Build(known.Data.Name, known.Data.HomeWorldId);
		var isPinned = this.echoList.IsPinned(known.Data.ContentId, known.LodestoneId);

		LodestoneProfile? profile = null;
		DateTime? profileAsOfUtc = null;
		string? avatarUrlHash = null;

		if (known.LodestoneId != null)
		{
			(profile, profileAsOfUtc) = this.lodestoneCache.ResolveProfileOrPartial(
				cacheKey, known.LookupState == NearbyLookupState.AccessRestricted);
			avatarUrlHash = profile?.AvatarUrlHash ?? this.lodestoneCache.TryGetResolvedAvatarUrlHash(cacheKey);
		}

		var worldName = GameDataResolver.ResolveWorldName(this.dataManager, known.Data.HomeWorldId);
		var dataCenterName =
			GameDataResolver.ResolveDataCenterName(this.dataManager, known.Data.HomeWorldId);

		var isSearching = known.Data.ContentId == this.activeContentIdOrZero;
		return new NearbyMemberViewModel(
			known, isPinned, profile, avatarUrlHash, isSearching, worldName, dataCenterName,
			profileAsOfUtc, known.LookupState == NearbyLookupState.ConflictHold, nameHistory);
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
			this.drainStopCts?.Dispose();
			this.drainStopCts = null;
			this.drainingFlag = 0;
		}
	}

	private async Task ResolveOneAsync(KnownCharacter known, CancellationToken cancellationToken)
	{
		var contentId = known.Data.ContentId;
		this.activeContentIdOrZero = contentId;
		var worldName = GameDataResolver.ResolveWorldName(this.dataManager, known.Data.HomeWorldId);
		var cacheKey = CharacterKey.Build(known.Data.Name, known.Data.HomeWorldId);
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
					(profile.Name != known.Data.Name ||
						profile.HomeWorldId != known.Data.HomeWorldId))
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
			else if (this.lodestoneCache.TryGetResolvedId(cacheKey) is { } cachedId)
			{
				(lodestoneId, profile, isPrivate) = await this
					.VerifyCachedIdAsync(cachedId, known, cacheKey, cancellationToken)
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

			if (this.echoList.TryGetByContentId(contentId)?.LodestoneId == lodestoneId)
			{
				this.characterDirectory.ReleaseLodestoneId(
					lodestoneId.Value, contentId, DateTime.UtcNow);
			}
			else if (this.characterDirectory.HoldIfLodestoneIdTaken(
				contentId, lodestoneId.Value, DateTime.UtcNow))
			{
				return;
			}

			this.lodestoneCache.SaveResolvedId(
				cacheKey, lodestoneId.Value, known.Data.Name, known.Data.HomeWorldId, DateTime.UtcNow,
				searchEntry?.AvatarUrlHash ?? profile?.AvatarUrlHash,
				searchEntry?.FreeCompanyId ?? profile?.FreeCompanyId,
				searchEntry?.FreeCompanyName ?? profile?.FreeCompanyName,
				freeCompanyKnown: searchEntry != null || profile is { IsPartiallyPrivate: false });

			this.characterDirectory.SetLookupResult(
				contentId, lodestoneId,
				isPrivate ? NearbyLookupState.AccessRestricted : NearbyLookupState.Found, null);

			if (searchEntry != null)
			{
				this.RecordFreeCompanyTag(
					known, searchEntry.FreeCompanyId, searchEntry.FreeCompanyName);
			}
			else if (profile != null)
			{
				var fetchedAtUtc = DateTime.UtcNow;
				if (this.lodestoneCache.SaveCachedProfile(cacheKey, profile, fetchedAtUtc))
				{
					this.groupSearch.ApplyFetchedProfile(lodestoneId.Value, profile, fetchedAtUtc);
					this.RecordFreeCompanyTag(
						known, profile.FreeCompanyId, profile.FreeCompanyName);
				}
				else
				{
					this.log.Warning(ProfileRegressionGuard.LogMessage(known.Data.Name));
				}
			}

			if (this.echoList.IsPinned(contentId, lodestoneId))
			{
				var avatarUrlHash = profile?.AvatarUrlHash ?? searchEntry?.AvatarUrlHash ??
					this.lodestoneCache.TryGetResolvedAvatarUrlHash(cacheKey);
				_ = this.DiscoverPinnedWorldHistoryAsync(contentId, avatarUrlHash, worldName);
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

	private async Task<(ulong? LodestoneId, LodestoneProfile? Profile, bool IsPrivate)>
		VerifyCachedIdAsync(
			ulong cachedId, KnownCharacter known, string cacheKey,
			CancellationToken cancellationToken)
	{
		try
		{
			var profile = await this.client
				.GetProfileAsync(cachedId, this.dataManager, cancellationToken)
				.ConfigureAwait(false);
			if (profile.Name == known.Data.Name && profile.HomeWorldId == known.Data.HomeWorldId)
			{
				return (cachedId, profile, false);
			}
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
				this.lodestoneCache.SavePinnedProfileSnapshot(cachedId, cacheKey, isPrivate: false);
			}
		}

		this.lodestoneCache.DeleteCharacters(new[] { cacheKey });
		return (null, null, false);
	}

	private void MarkDeleted(KnownCharacter known, ulong lodestoneId)
	{
		if (this.echoList.IsPinned(known.Data.ContentId, lodestoneId))
		{
			this.lodestoneCache.SavePinnedProfileSnapshot(
				lodestoneId, CharacterKey.Build(known.Data.Name, known.Data.HomeWorldId),
				known.LookupState == NearbyLookupState.AccessRestricted);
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
		ulong contentId, string? avatarUrlHash, string worldName)
	{
		try
		{
			await this.avatarWorldHistory
				.DiscoverWorldHistoryAsync(contentId, avatarUrlHash, worldName, this.disposalCts.Token)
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
		if (this.freeCompanyIdIndex.Record(known.Data, freeCompanyId, freeCompanyName))
		{
			this.groupSearch.ForceResolveForHiddenWithTag(known, freeCompanyId, freeCompanyName);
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
		foreach (var (freeCompanyId, freeCompanyName) in this.freeCompanyIdIndex.GetFreeCompanies(
			known.Data.FreeCompanyTag, known.Data.HomeWorldId))
		{
			_ = this.groupSearch.ForceResolveFreeCompanyRosterAsync(freeCompanyId, freeCompanyName);
		}
	}

	#endregion
}
