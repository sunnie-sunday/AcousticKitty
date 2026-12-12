// SPDX-License-Identifier: GPL-3.0-or-later
// SPDX-FileCopyrightText: 2026 https://echo-unvaulted.net
// SPDX-FileType: SOURCE
// SPDX-FileContributor: Contributions by /xivg/

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AcousticKitty.Character;
using AcousticKitty.Common;
using AcousticKitty.Echo;
using Dalamud.Plugin.Services;

namespace AcousticKitty.Lodestone;

public sealed class GroupSearchService(
	ILodestoneClient client,
	LodestoneCache lodestoneCache,
	EchoList echoList,
	CharacterDirectory characterDirectory,
	IDataManager dataManager,
	IPlayerState playerState,
	AvatarTextureCache avatarCache,
	FreeCompanyStore freeCompanies,
	IPluginLog log) : IDisposable
{
	private const int MaxRosterPages = 11;

	private readonly CancellationTokenSource disposalCts = new();
	private readonly object forceSearchGate = new();
	private readonly HashSet<(SocialGroupKind Kind, string GroupId)> forceSearchedGroups = new();
	private readonly SemaphoreSlim forceResolveGate = new(1, 1);
	private readonly object activeRosterFetchesGate = new();
	private readonly List<RosterFetch> activeRosterFetches = new();

	private volatile GroupSearchState state = GroupSearchState.Idle;
	private string? errorMessage;
	private volatile GroupSearchPage? matchPage;
	private volatile GroupSearchResult? selectedGroup;
	private volatile IReadOnlyList<GroupMemberViewModel> members = Array.Empty<GroupMemberViewModel>();
	private volatile ProfileFetchProgress? profileProgress;
	private SocialGroupKind currentKind;
	private string currentQuery = string.Empty;
	private string? currentDataCenterOrRegion;
	private readonly object runGate = new();
	private CancellationTokenSource? searchCts;
	private int resolvedHiddenCount;

	#region Public API

	public GroupSearchState State => this.state;
	public GroupSearchPage? MatchPage => this.matchPage;
	public GroupSearchResult? SelectedGroup => this.selectedGroup;
	public SocialGroupKind Kind => this.currentKind;
	public IReadOnlyList<GroupMemberViewModel> Members => this.members;
	public ProfileFetchProgress? ProfileProgress => this.profileProgress;

	public int LoadingPage { get; private set; }
	public int ResolvedHiddenCount => Volatile.Read(ref this.resolvedHiddenCount);

	public string? ErrorMessage => this.errorMessage;

	public IReadOnlyList<RosterFetch> ActiveRosterFetches
	{
		get
		{
			lock (this.activeRosterFetchesGate)
			{
				return this.activeRosterFetches.ToArray();
			}
		}
	}

	public void StartSearch(
		SocialGroupKind kind,
		GroupSearchMode mode,
		string nameOrId,
		string? dataCenterOrRegion)
	{
		this.currentKind = kind;
		this.currentQuery = nameOrId.Trim();
		this.currentDataCenterOrRegion = dataCenterOrRegion;
		this.Restart(
			mode == GroupSearchMode.Id
				? GroupSearchState.FetchingRoster
				: GroupSearchState.SearchingGroups,
			newSearch: true,
			selected: null,
			ct => this.RunSearchAsync(kind, mode, this.currentQuery, dataCenterOrRegion, 1, ct));
	}

	public void ShowMatchesPage(int page)
	{
		this.LoadingPage = page;
		var (kind, query, dataCenterOrRegion) =
			(this.currentKind, this.currentQuery, this.currentDataCenterOrRegion);
		this.Restart(
			GroupSearchState.SearchingGroups,
			newSearch: false,
			selected: null,
			ct => this.RunSearchAsync(
				kind, GroupSearchMode.Name, query, dataCenterOrRegion, page, ct));
	}

	public void SelectGroup(GroupSearchResult group) =>
		this.Restart(
			GroupSearchState.FetchingRoster,
			newSearch: false,
			selected: group,
			ct => this.RunRosterAsync(this.currentKind, group.Id, ct, group.Name));

	public void BackToSearch()
	{
		lock (this.runGate)
		{
			this.searchCts?.Cancel();
			this.errorMessage = null;
			this.selectedGroup = null;
			this.members = Array.Empty<GroupMemberViewModel>();
			this.profileProgress = null;
			this.state = this.matchPage != null
				? GroupSearchState.AwaitingSelection
				: GroupSearchState.Idle;
		}
	}

	public void ClearResults()
	{
		lock (this.runGate)
		{
			this.searchCts?.Cancel();
			this.errorMessage = null;
			this.matchPage = null;
			this.selectedGroup = null;
			this.members = Array.Empty<GroupMemberViewModel>();
			this.profileProgress = null;
			this.state = GroupSearchState.Idle;
		}
	}

	public void Cancel()
	{
		lock (this.runGate)
		{
			this.searchCts?.Cancel();
			this.state = this.state switch
			{
				GroupSearchState.FetchingRoster or GroupSearchState.FetchingProfiles =>
					GroupSearchState.Cancelled,
				GroupSearchState.SearchingGroups when this.selectedGroup != null =>
					GroupSearchState.Cancelled,
				GroupSearchState.SearchingGroups when this.matchPage != null =>
					GroupSearchState.AwaitingSelection,
				GroupSearchState.SearchingGroups => GroupSearchState.Idle,
				var unchanged => unchanged,
			};
			if (this.state == GroupSearchState.Cancelled)
			{
				this.members = Array.Empty<GroupMemberViewModel>();
				this.profileProgress = null;
			}
		}
	}

	internal Task ForceResolveFreeCompanyRosterAsync(ulong freeCompanyId, string freeCompanyName) =>
		this.ForceResolveRosterAsync(
			SocialGroupKind.FreeCompany, freeCompanyId.ToString(CultureInfo.InvariantCulture),
			freeCompanyName);

	internal async Task ForceResolveRosterAsync(
		SocialGroupKind kind, string groupId, string groupName)
	{
		if (this.disposalCts.IsCancellationRequested)
		{
			return;
		}

		var cancellationToken = this.disposalCts.Token;
		lock (this.forceSearchGate)
		{
			if (!this.forceSearchedGroups.Add((kind, groupId)))
			{
				return;
			}
		}

		var knownFreeCompanyId = GroupSearchService.ParseFreeCompanyId(kind, groupId);
		if (knownFreeCompanyId is { } skippedId &&
			!freeCompanies.IsRosterFetchDue(skippedId, DateTime.UtcNow))
		{
			log.Information(
				$"{kind.DisplayName()} {groupName} ({groupId}) skipped: its roster was fetched " +
				"in the last 7 days, or it was disbanded.");
			return;
		}

		var fetch = this.TrackRosterFetch(kind, groupId, groupName);
		try
		{
			await this.forceResolveGate.WaitAsync(cancellationToken).ConfigureAwait(false);
			try
			{
				var startedUtc = DateTime.UtcNow;
				var roster = await client
					.GetGroupRosterAsync(
						kind, groupId, MaxRosterPages, dataManager,
						(pageEntries, header) => this.ResolveEntries(
							pageEntries, kind, knownFreeCompanyId, header?.Name ?? groupName,
							fromSearchTab: false, cancellationToken),
						highPriority: false,
						cancellationToken)
					.ConfigureAwait(false);
				this.RecordRosterFetched(kind, groupId, knownFreeCompanyId, roster, startedUtc);
			}
			finally
			{
				this.forceResolveGate.Release();
			}
		}
		catch (OperationCanceledException)
		{
		}
		catch (LodestoneNotFoundException)
		{
			this.MarkDisbanded(kind, groupId, groupName, knownFreeCompanyId);
		}
		catch (LodestoneUnavailableException ex)
		{
			lock (this.forceSearchGate)
			{
				this.forceSearchedGroups.Remove((kind, groupId));
			}

			log.Warning(
				$"{kind.DisplayName()} {groupName} ({groupId}) roster interrupted: {ex.Message}");
		}
		catch (Exception ex)
		{
			log.Error(ex, $"Failed to force-resolve {kind.DisplayName()} roster {groupId}.");
		}
		finally
		{
			this.UntrackRosterFetch(fetch);
		}
	}

	internal void ForceResolveForHiddenWithTag(
		KnownCharacter source, ulong? freeCompanyId, string? freeCompanyName)
	{
		if (source.Data.FreeCompanyTag is { Length: > 0 } tag && freeCompanyId is { } id &&
			freeCompanyName != null &&
			characterDirectory.HasHiddenWithFreeCompanyTag(
				tag, source.Data.HomeWorldId, source.Data.ContentId))
		{
			_ = this.ForceResolveFreeCompanyRosterAsync(id, freeCompanyName);
		}
	}

	internal void ApplyFetchedProfile(
		ulong lodestoneId, LodestoneProfile profile, DateTime fetchedAtUtc)
	{
		var matched = this.members
			.Where(member => member.Entry.CharacterId == lodestoneId)
			.ToArray();
		if (matched.Length == 0)
		{
			return;
		}

		var history = this.LoadNameHistory(matched);
		foreach (var member in matched)
		{
			member.Profile = profile;
			member.ProfileParsedAtUtc = fetchedAtUtc;
			member.NameHistory = history.For(member.KnownCharacter, lodestoneId, profile);
		}
	}

	public void Dispose()
	{
		this.searchCts?.Cancel();
		this.disposalCts.Cancel();
	}

	#endregion

	#region Private Implementation

	private void Restart(
		GroupSearchState initialState,
		bool newSearch,
		GroupSearchResult? selected,
		Func<CancellationToken, Task> work)
	{
		CancellationTokenSource cts;
		lock (this.runGate)
		{
			this.searchCts?.Cancel();
			cts = new CancellationTokenSource();
			this.searchCts = cts;
			this.errorMessage = null;
			if (newSearch)
			{
				this.matchPage = null;
			}

			this.selectedGroup = selected;
			this.members = Array.Empty<GroupMemberViewModel>();
			this.profileProgress = null;
			this.state = initialState;
		}

		_ = this.RunGuardedAsync(work, cts.Token);
	}

	private void PublishIfCurrent(CancellationToken cancellationToken, Action publish)
	{
		lock (this.runGate)
		{
			if (!cancellationToken.IsCancellationRequested)
			{
				publish();
			}
		}
	}

	private async Task RunGuardedAsync(
		Func<CancellationToken, Task> work,
		CancellationToken cancellationToken)
	{
		try
		{
			await work(cancellationToken).ConfigureAwait(false);
		}
		catch (OperationCanceledException)
		{
		}
		catch (LodestoneNotFoundException)
		{
			this.PublishIfCurrent(
				cancellationToken, () => this.state = GroupSearchState.NotFound);
		}
		catch (Exception ex)
		{
			log.Error(ex, "Group search failed.");
			this.PublishIfCurrent(cancellationToken, () =>
			{
				this.errorMessage = ex.Message;
				this.state = GroupSearchState.Error;
			});
		}
	}

	private async Task RunSearchAsync(
		SocialGroupKind kind,
		GroupSearchMode mode,
		string nameOrId,
		string? dataCenterOrRegion,
		int page,
		CancellationToken cancellationToken)
	{
		if (mode == GroupSearchMode.Id)
		{
			await this.RunRosterAsync(kind, nameOrId, cancellationToken).ConfigureAwait(false);
			return;
		}

		var matches = await client
			.SearchGroupAsync(kind, nameOrId, dataCenterOrRegion, page, dataManager, cancellationToken)
			.ConfigureAwait(false);

		if (matches.Results.Count == 0)
		{
			this.PublishIfCurrent(
				cancellationToken, () => this.state = GroupSearchState.NotFound);
			return;
		}

		if (matches.Results.Count > 1 || matches.PageCount > 1)
		{
			this.PublishIfCurrent(cancellationToken, () =>
			{
				this.matchPage = matches;
				this.state = GroupSearchState.AwaitingSelection;
			});
			return;
		}

		var match = matches.Results[0];
		this.PublishIfCurrent(cancellationToken, () =>
		{
			this.matchPage = matches;
			this.selectedGroup = match;
		});
		await this.RunRosterAsync(kind, match.Id, cancellationToken, match.Name)
			.ConfigureAwait(false);
	}

	private async Task RunRosterAsync(
		SocialGroupKind kind,
		string groupId,
		CancellationToken cancellationToken,
		string? knownGroupName = null)
	{
		var runMembers = new List<GroupMemberViewModel>();
		this.PublishIfCurrent(
			cancellationToken, () => this.state = GroupSearchState.FetchingRoster);

		var knownFreeCompanyId = GroupSearchService.ParseFreeCompanyId(kind, groupId);
		var fetch = this.TrackRosterFetch(kind, groupId, knownGroupName ?? groupId);
		var named = knownGroupName != null;

		try
		{
			var startedUtc = DateTime.UtcNow;
			var roster = await client
				.GetGroupRosterAsync(
					kind, groupId, MaxRosterPages, dataManager,
					(pageEntries, header) =>
					{
						if (!named && header != null)
						{
							fetch = this.RenameRosterFetch(fetch, header.Name);
							named = true;
						}

						runMembers.AddRange(this.ResolveEntries(
							pageEntries, kind, knownFreeCompanyId, header?.Name ?? knownGroupName,
							fromSearchTab: true, cancellationToken));
						var published = runMembers.ToArray();
						this.PublishIfCurrent(cancellationToken, () =>
						{
							this.selectedGroup ??= header;
							this.members = published;
						});
					},
					highPriority: true,
					cancellationToken)
				.ConfigureAwait(false);
			this.RecordRosterFetched(kind, groupId, knownFreeCompanyId, roster, startedUtc);
			if (kind == SocialGroupKind.PvpTeam)
			{
				await this.FetchMemberProfilesAsync(runMembers, cancellationToken)
					.ConfigureAwait(false);
			}
		}
		catch (LodestoneNotFoundException)
		{
			this.MarkDisbanded(kind, groupId, knownGroupName ?? groupId, knownFreeCompanyId);
			throw;
		}
		finally
		{
			this.UntrackRosterFetch(fetch);
		}

		var finished = false;
		this.PublishIfCurrent(cancellationToken, () =>
		{
			this.state = runMembers.Count == 0
				? GroupSearchState.NoMembers
				: GroupSearchState.Ready;
			finished = true;
		});
		if (finished && kind is SocialGroupKind.Linkshell or SocialGroupKind.CrossWorldLinkshell)
		{
			this.QueueMemberFreeCompanies(runMembers);
		}
	}

	private void QueueMemberFreeCompanies(IReadOnlyList<GroupMemberViewModel> runMembers)
	{
		var memberFreeCompanies = runMembers
			.Select(member => member.Entry)
			.Where(entry => entry.FreeCompanyId is { } id &&
				FreeCompanyIds.HomeWorldId(id) == entry.HomeWorldId)
			.GroupBy(entry => entry.FreeCompanyId!.Value)
			.OrderByDescending(group => group.Count())
			.Select(group => (Id: group.Key, Name: group
				.Select(entry => entry.FreeCompanyName)
				.FirstOrDefault(name => !string.IsNullOrEmpty(name))))
			.ToArray();
		foreach (var (id, name) in memberFreeCompanies)
		{
			_ = this.ForceResolveFreeCompanyRosterAsync(
				id, name ?? id.ToString(CultureInfo.InvariantCulture));
		}
	}

	private async Task FetchMemberProfilesAsync(
		IReadOnlyList<GroupMemberViewModel> runMembers, CancellationToken cancellationToken)
	{
		var ownNameWorldKey = this.OwnNameWorldKey();
		var candidates = runMembers
			.Where(member =>
				member.KnownCharacter is not { LookupState: NearbyLookupState.AccessRestricted } &&
				CharacterKey.Build(member.Entry.Name, member.Entry.HomeWorldId) != ownNameWorldKey)
			.ToArray();
		var recent = lodestoneCache.GetProfileFetchedSince(
			candidates.Select(member => member.Entry.CharacterId),
			DateTime.UtcNow - CharacterDirectory.RecheckCooldown);
		var due = candidates
			.Where(member => !recent.Contains(member.Entry.CharacterId))
			.ToArray();
		if (due.Length == 0)
		{
			return;
		}

		this.PublishIfCurrent(cancellationToken, () =>
		{
			this.profileProgress = new ProfileFetchProgress(0, due.Length);
			this.state = GroupSearchState.FetchingProfiles;
		});

		for (var index = 0; index < due.Length; index++)
		{
			var member = due[index];
			var lodestoneId = member.Entry.CharacterId;
			var done = index + 1;
			LodestoneProfile profile;
			member.IsFetchingProfile = true;
			try
			{
				profile = await client
					.GetProfileAsync(lodestoneId, dataManager, cancellationToken)
					.ConfigureAwait(false);
			}
			catch (Exception ex) when (
				ex is LodestoneAccessRestrictedException or LodestoneNotFoundException)
			{
				continue;
			}
			catch (LodestoneDataResolutionException ex)
			{
				log.Warning($"Profile of {member.Entry.Name} ({lodestoneId}) skipped: {ex.Message}");
				continue;
			}
			catch (LodestoneUnavailableException ex)
			{
				log.Warning($"Member profiles interrupted: {ex.Message}");
				return;
			}
			catch (Exception ex) when (ex is not OperationCanceledException)
			{
				log.Error(ex, $"Failed to fetch the profile of {member.Entry.Name} ({lodestoneId}).");
				continue;
			}
			finally
			{
				member.IsFetchingProfile = false;
				this.PublishIfCurrent(cancellationToken, () =>
					this.profileProgress = new ProfileFetchProgress(done, due.Length));
			}

			var fetchedAtUtc = DateTime.UtcNow;
			lodestoneCache.SaveCachedProfile(profile, fetchedAtUtc);
			this.ApplyFetchedProfile(lodestoneId, profile, fetchedAtUtc);
			if (member.KnownCharacter is { } known &&
				FreeCompanyTagSighting.From(known, profile.FreeCompanyId, dataManager) is
					{ } sighting &&
				freeCompanies.RecordTags([sighting])[0])
			{
				this.ForceResolveForHiddenWithTag(
					known, profile.FreeCompanyId, profile.FreeCompanyName);
			}
		}
	}

	private NameHistoryLookup LoadNameHistory(IReadOnlyCollection<GroupMemberViewModel> members) =>
		NameHistoryLookup.Load(
			characterDirectory, lodestoneCache, dataManager,
			members.Select(member => member.KnownCharacter).OfType<KnownCharacter>(),
			members.Select(member => member.Entry.CharacterId));

	private string? OwnNameWorldKey() =>
		playerState.IsLoaded
			? CharacterKey.Build(playerState.CharacterName, playerState.HomeWorld.RowId)
			: null;

	private void RecordRosterFetched(
		SocialGroupKind kind, string groupId, ulong? freeCompanyId, GroupRoster roster,
		DateTime startedUtc)
	{
		if (!roster.IsComplete)
		{
			var name = roster.Header?.Name ?? groupId;
			log.Information(
				$"{kind.DisplayName()} {name} ({groupId}) roster cut at {MaxRosterPages} of its " +
				$"{roster.PageCount} pages.");
			return;
		}

		if (freeCompanyId is { } id)
		{
			freeCompanies.RecordRosterFetched(id, roster.Header?.Name, startedUtc);
		}
	}

	private void MarkDisbanded(
		SocialGroupKind kind, string groupId, string groupName, ulong? freeCompanyId)
	{
		var marked = freeCompanyId is { } id && freeCompanies.MarkDisbanded(id, DateTime.UtcNow);
		log.Information(
			$"{kind.DisplayName()} {groupName} ({groupId}) wasn't found on the Lodestone" +
			(marked ? "; marked disbanded." : "."));
	}

	private static ulong? ParseFreeCompanyId(SocialGroupKind kind, string groupId) =>
		kind == SocialGroupKind.FreeCompany && ulong.TryParse(groupId, out var freeCompanyId)
			? freeCompanyId
			: null;

	private RosterFetch TrackRosterFetch(SocialGroupKind kind, string groupId, string name)
	{
		var fetch = new RosterFetch(kind, groupId, name);
		lock (this.activeRosterFetchesGate)
		{
			this.activeRosterFetches.Add(fetch);
		}

		return fetch;
	}

	private RosterFetch RenameRosterFetch(RosterFetch fetch, string name)
	{
		var renamed = fetch with { Name = name };
		lock (this.activeRosterFetchesGate)
		{
			var index = this.activeRosterFetches.IndexOf(fetch);
			if (index >= 0)
			{
				this.activeRosterFetches[index] = renamed;
			}
		}

		return renamed;
	}

	private void UntrackRosterFetch(RosterFetch fetch)
	{
		lock (this.activeRosterFetchesGate)
		{
			this.activeRosterFetches.Remove(fetch);
		}
	}

	private List<GroupMemberViewModel> ResolveEntries(
		IReadOnlyList<MemberListEntry> entries,
		SocialGroupKind kind,
		ulong? knownFreeCompanyId,
		string? knownFreeCompanyName,
		bool fromSearchTab,
		CancellationToken cancellationToken)
	{
		var stopwatch = Stopwatch.StartNew();
		var collected = new List<GroupMemberViewModel>(entries.Count);

		var resolvedEntries = new List<MemberListEntry>(entries.Count);
		var profileMembers = new List<(GroupMemberViewModel Member, bool IsPrivate)>();

		var tagSightings = new List<FreeCompanyTagSighting>();

		var ownNameWorldKey = this.OwnNameWorldKey();

		foreach (var rawEntry in entries)
		{
			var entry = knownFreeCompanyId != null
				? rawEntry with { FreeCompanyId = knownFreeCompanyId, FreeCompanyName = knownFreeCompanyName }
				: rawEntry;

			var viewModel = new GroupMemberViewModel(entry);
			var nameWorldKey = CharacterKey.Build(entry.Name, entry.HomeWorldId);

			if (ownNameWorldKey != null && nameWorldKey == ownNameWorldKey)
			{
				viewModel.Profile = new LodestoneProfile(
					entry.CharacterId, entry.Name, entry.HomeWorldId, entry.AvatarUrlHash,
					isPartiallyPrivate: false, entry.FreeCompanyId, entry.FreeCompanyName);
				collected.Add(viewModel);
				continue;
			}

			if (characterDirectory.TryGetByLodestoneId(entry.CharacterId) is { } matchedByLodestoneId)
			{
				var renamed = !string.Equals(
					matchedByLodestoneId.Data.Name, entry.Name, StringComparison.OrdinalIgnoreCase);
				if (renamed ||
					matchedByLodestoneId.Data.HomeWorldId != entry.HomeWorldId)
				{
					CharacterTransferRecorder.Record(
						characterDirectory, dataManager,
						matchedByLodestoneId.Data.ContentId, matchedByLodestoneId.Data.Name,
						matchedByLodestoneId.Data.HomeWorldId, matchedByLodestoneId.LastSeenUtc,
						entry.Name, entry.HomeWorldId, matchedByLodestoneId.LodestoneId);
					characterDirectory.UpdateNameWorld(
						matchedByLodestoneId.Data.ContentId, entry.Name, entry.HomeWorldId);
				}

				viewModel.KnownCharacter =
					characterDirectory.TryGetByContentId(matchedByLodestoneId.Data.ContentId);
			}
			else if (characterDirectory.TryGetByNameWorld(entry.Name, entry.HomeWorldId) is
				{ LodestoneId: null } matchedByName)
			{
				viewModel.KnownCharacter = matchedByName;
			}

			if (viewModel.KnownCharacter is {
				LookupState: NearbyLookupState.Pending or NearbyLookupState.NotFound
					or NearbyLookupState.Error or NearbyLookupState.Deleted,
			} unresolved)
			{
				this.ResolveMatchedMember(unresolved.Data.ContentId, entry.CharacterId);
				viewModel.KnownCharacter = characterDirectory.TryGetByContentId(unresolved.Data.ContentId);
				var wasHidden = unresolved.LookupState is
					NearbyLookupState.NotFound or NearbyLookupState.Error;
				if (wasHidden && viewModel.KnownCharacter?.LookupState != unresolved.LookupState)
				{
					Interlocked.Increment(ref this.resolvedHiddenCount);
				}
			}

			if (viewModel.KnownCharacter is { LookupState: NearbyLookupState.ConflictHold })
			{
				viewModel.IsConflicted = true;
				viewModel.KnownCharacter = null;
			}

			resolvedEntries.Add(entry);

			if (viewModel.KnownCharacter is { } matchedCharacter &&
				FreeCompanyTagSighting.From(matchedCharacter, entry.FreeCompanyId, dataManager)
					is { } tagSighting)
			{
				tagSightings.Add(tagSighting);
			}

			viewModel.IsPinned = echoList.IsPinnedLodestoneId(entry.CharacterId) ||
				(viewModel.KnownCharacter is { } pinCandidate &&
					echoList.IsPinned(pinCandidate.Data.ContentId, null));

			profileMembers.Add((viewModel,
				viewModel.KnownCharacter?.LookupState == NearbyLookupState.AccessRestricted));

			collected.Add(viewModel);

			if (fromSearchTab)
			{
				var worldName = GameDataResolver.ResolveWorldName(dataManager, entry.HomeWorldId);
				if (AvatarRequest.For(entry.Name, entry.AvatarUrlHash, worldName) is { } prefetch)
				{
					_ = avatarCache.GetOrFetchAsync(prefetch, cancellationToken);
				}
			}
		}

		lodestoneCache.SaveResolvedIds(
			resolvedEntries, DateTime.UtcNow, freeCompanyKnown: kind != SocialGroupKind.PvpTeam);
		this.ApplyStoredProfiles(profileMembers);

		freeCompanies.RecordTags(tagSightings.ToArray());

		if (fromSearchTab)
		{
			var history = this.LoadNameHistory(collected);
			foreach (var member in collected)
			{
				member.NameHistory =
					history.For(member.KnownCharacter, member.Entry.CharacterId, member.Profile);
			}
		}

		log.Verbose(
			$"GroupSearchService.ResolveEntries: {entries.Count} member(s) processed in " +
			$"{stopwatch.ElapsedMilliseconds} ms.");

		return collected;
	}

	private void ApplyStoredProfiles(
		IReadOnlyList<(GroupMemberViewModel Member, bool IsPrivate)> profileMembers)
	{
		var stored = lodestoneCache
			.GetResolvedForLodestoneIds(
				profileMembers.Select(item => item.Member.Entry.CharacterId))
			.ToDictionary(row => row.LodestoneId);
		foreach (var (member, isPrivate) in profileMembers)
		{
			var entry = member.Entry;
			if (stored.TryGetValue(entry.CharacterId, out var row))
			{
				member.Profile = row.ToProfile(isPrivate);
				member.ProfileParsedAtUtc = row.ResolvedAtUtc;
			}
			else
			{
				member.Profile = new LodestoneProfile(
					entry.CharacterId, entry.Name, entry.HomeWorldId, entry.AvatarUrlHash,
					isPrivate, entry.FreeCompanyId, entry.FreeCompanyName);
			}
		}
	}

	private void ResolveMatchedMember(ulong contentId, ulong lodestoneId)
	{
		var pinnedLodestoneId = echoList.TryGetByContentId(contentId)?.LodestoneId;
		if (pinnedLodestoneId != null && pinnedLodestoneId != lodestoneId)
		{
			return;
		}

		characterDirectory.ClaimLodestoneId(
			contentId, lodestoneId, NearbyLookupState.Found,
			releaseOthers: pinnedLodestoneId == lodestoneId, DateTime.UtcNow);
	}

	#endregion
}
