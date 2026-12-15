// SPDX-License-Identifier: GPL-3.0-or-later
// SPDX-FileCopyrightText: 2026 https://echo-unvaulted.net
// SPDX-FileType: SOURCE
// SPDX-FileContributor: Contributions by /xivg/

using System;
using System.Collections.Generic;
using System.Linq;
using AcousticKitty.Character;
using AcousticKitty.Lodestone;
using AcousticKitty.Echo;
using Dalamud.Plugin.Services;

namespace AcousticKitty.Common;

public sealed class DatabaseOverviewService
{
	public const int PageSize = 50;

	private readonly LodestoneCache lodestoneCache;
	private readonly EchoList echoList;
	private readonly CharacterDirectory characterDirectory;
	private readonly IDataManager dataManager;
	private readonly IPlayerState playerState;
	private readonly DirectoryTier matchedTier;
	private readonly DirectoryTier hiddenTier;
	private readonly IReadOnlyCollection<ulong> pinnedLodestoneIds;
	private IReadOnlyList<DatabaseEntryViewModel> allPinned = Array.Empty<DatabaseEntryViewModel>();

	public DatabaseOverviewService(
		LodestoneCache lodestoneCache,
		EchoList echoList,
		CharacterDirectory characterDirectory,
		IDataManager dataManager,
		IPlayerState playerState,
		IPluginLog log)
	{
		this.lodestoneCache = lodestoneCache;
		this.echoList = echoList;
		this.characterDirectory = characterDirectory;
		this.dataManager = dataManager;
		this.playerState = playerState;
		this.pinnedLodestoneIds = echoList.All.Select(pin => pin.LodestoneId).ToHashSet();
		var pinnedContentIds = echoList.All.Select(pin => pin.ContentId).ToHashSet();
		this.matchedTier = new DirectoryTier(
			[
				NearbyLookupState.Found, NearbyLookupState.AccessRestricted,
				NearbyLookupState.Deleted, NearbyLookupState.Transferred, NearbyLookupState.Error,
			],
			HasLodestoneId: true, pinnedContentIds, this.pinnedLodestoneIds);
		this.hiddenTier = new DirectoryTier(
			[
				NearbyLookupState.NotFound, NearbyLookupState.Error,
				NearbyLookupState.ConflictHold,
			],
			HasLodestoneId: false, pinnedContentIds,
			this.pinnedLodestoneIds);
		this.Pinned = new DatabasePageSource("Stalkers", this.LoadPinned, log);
		this.Matched = new DatabasePageSource(
			"Matched",
			(request, previous) =>
				this.LoadTier(request, previous, this.matchedTier, this.MatchedRows),
			log);
		this.Hidden = new DatabasePageSource(
			"Hidden",
			(request, previous) =>
				this.LoadTier(request, previous, this.hiddenTier, this.HiddenRows),
			log);
		this.Unseen = new DatabasePageSource("Unseen", this.LoadUnseen, log);
	}

	public DatabasePageSource Pinned { get; }
	public DatabasePageSource Matched { get; }
	public DatabasePageSource Hidden { get; }
	public DatabasePageSource Unseen { get; }

	private static int PageCount(int count) => Math.Max(1, (count + PageSize - 1) / PageSize);

	private static string? FilterOf(DatabasePageRequest request) =>
		request.Filter.Length > 0 ? request.Filter : null;

	private DatabasePage LoadPinned(DatabasePageRequest request, DatabasePage previous)
	{
		if (previous.Generation != request.Generation)
		{
			this.allPinned = this.PinnedRows();
		}

		var matches = FilterOf(request) is { } filter
			? this.allPinned.Where(entry => NameFilter.Matches(entry.Name, filter)).ToArray()
			: this.allPinned;
		var totalPages = DatabaseOverviewService.PageCount(matches.Count);
		var page = Math.Min(request.Page, totalPages - 1);
		return new DatabasePage(
			matches.Skip(page * PageSize).Take(PageSize).ToArray(), page, totalPages,
			page < totalPages - 1, this.allPinned.Count, request.Generation);
	}

	private DatabasePage LoadTier(
		DatabasePageRequest request,
		DatabasePage previous,
		DirectoryTier tier,
		Func<IReadOnlyList<KnownCharacter>, IReadOnlyList<DatabaseEntryViewModel>> toRows)
	{
		var count = previous.Generation == request.Generation && previous.Count is { } known
			? known
			: this.characterDirectory.Pages.CountTier(tier);
		var filter = FilterOf(request);
		var collect = filter != null && NameFilter.Collects(
			this.characterDirectory.Pages.CountNameMatches(filter), request.Page * PageSize,
			PageSize, count);
		int? matches = filter == null
			? count
			: collect ? this.characterDirectory.Pages.CountMatches(tier, filter) : null;
		var page = matches is { } total
			? Math.Min(request.Page, DatabaseOverviewService.PageCount(total) - 1)
			: request.Page;
		var rows = this.characterDirectory.Pages.GetPage(
			tier, filter, collect, page * PageSize, PageSize + 1);
		return new DatabasePage(
			toRows(rows.Take(PageSize).ToArray()), page,
			matches is { } pages ? DatabaseOverviewService.PageCount(pages) : null,
			rows.Count > PageSize, count, request.Generation);
	}

	private DatabasePage LoadUnseen(DatabasePageRequest request, DatabasePage previous)
	{
		var count = previous.Generation == request.Generation
			? previous.Count
			: this.CountUnseen();
		var query = new UnseenQuery(
			this.characterDirectory.DatabasePath, this.pinnedLodestoneIds,
			this.playerState.IsLoaded ? this.playerState.CharacterName : null,
			this.playerState.IsLoaded ? this.playerState.HomeWorld.RowId : 0);
		var filter = FilterOf(request);
		var collect = filter != null && NameFilter.Collects(
			this.lodestoneCache.Unseen.CountNameMatches(filter), request.Page * PageSize, PageSize,
			this.lodestoneCache.ResolvedCount ?? count ?? 0);
		int? matches = collect ? this.lodestoneCache.Unseen.CountMatches(query, filter!) : null;
		var page = matches is { } total
			? Math.Min(request.Page, DatabaseOverviewService.PageCount(total) - 1)
			: request.Page;
		var rows = this.lodestoneCache.Unseen.GetPage(
			query, filter, collect, page * PageSize, PageSize + 1);
		return new DatabasePage(
			this.UnseenRows(rows.Take(PageSize).ToArray()), page,
			matches is { } pages ? DatabaseOverviewService.PageCount(pages) : null,
			rows.Count > PageSize, count, request.Generation);
	}

	private int? CountUnseen()
	{
		if (this.lodestoneCache.ResolvedCount is not { } resolved)
		{
			return null;
		}

		var unlinkedPins = this.echoList.All
			.Where(pin =>
				this.characterDirectory.TryGetByContentId(pin.ContentId) == null &&
				this.characterDirectory.TryGetByLodestoneId(pin.LodestoneId) == null)
			.Select(pin => pin.LodestoneId);
		var pinsWithRow = this.lodestoneCache.GetResolvedForLodestoneIds(unlinkedPins).Count;
		return (int)Math.Max(
			0, resolved - this.characterDirectory.CountWithLodestoneId() - pinsWithRow);
	}

	private IReadOnlyList<DatabaseEntryViewModel> PinnedRows()
	{
		var pins = this.echoList.All
			.Select(pin => (Pin: pin, Known:
				this.characterDirectory.TryGetByContentId(pin.ContentId) ??
				this.characterDirectory.TryGetByLodestoneId(pin.LodestoneId)))
			.ToList();
		var storedById = this.lodestoneCache
			.GetResolvedForLodestoneIds(pins.Select(row => row.Pin.LodestoneId))
			.ToDictionary(stored => stored.LodestoneId);
		var history = this.HistoryLookup(
			pins.Select(row => row.Known?.Data.ContentId ?? row.Pin.ContentId),
			pins.Select(row => row.Pin.LodestoneId));

		return pins
			.OrderByDescending(row => row.Known?.LastSeenUtc ?? DateTime.MinValue)
			.ThenBy(row => row.Known?.Data.Name ?? row.Pin.Name, StringComparer.OrdinalIgnoreCase)
			.Select(row =>
			{
				var (pin, known) = row;
				var isPrivate = pin.LodestoneStatus == PinStatus.Private;
				LodestoneProfile profile;
				DateTime? profileParsedAtUtc;
				if (storedById.GetValueOrDefault(pin.LodestoneId) is { } stored)
				{
					profile = stored.ToProfile(isPrivate);
					profileParsedAtUtc = stored.ResolvedAtUtc;
				}
				else if (this.lodestoneCache.TryGetPinnedProfileSnapshot(pin.LodestoneId) is
					{ } snapshot)
				{
					profile = snapshot.Profile;
					profileParsedAtUtc = snapshot.ParsedAtUtc;
				}
				else
				{
					profile = DatabaseOverviewService.BuildReportProfile(pin);
					profileParsedAtUtc = null;
				}

				return this.Entry(
					DatabaseOverviewService.RowKey(known, pin.LodestoneId),
					known?.Data.Name ?? profile.Name,
					known?.Data.HomeWorldId ?? profile.HomeWorldId, true,
					new Lazy<LodestoneProfile>(() => profile), profileParsedAtUtc, known,
					profile.AvatarUrlHash,
					history.For(known, pin.LodestoneId, profile, pin.ContentId),
					isConflicted: known is { LookupState: NearbyLookupState.Transferred });
			}).ToArray();
	}

	private IReadOnlyList<DatabaseEntryViewModel> MatchedRows(IReadOnlyList<KnownCharacter> rows)
	{
		var ids = rows.Select(known => known.LodestoneId!.Value).ToArray();
		var storedById = this.lodestoneCache.GetResolvedForLodestoneIds(ids)
			.ToDictionary(stored => stored.LodestoneId);
		var history = this.HistoryLookup(rows.Select(known => known.Data.ContentId), ids);

		return rows
			.Select(known =>
			{
				var stored = storedById.GetValueOrDefault(known.LodestoneId!.Value);
				var profile =
					stored?.ToProfile(known.LookupState == NearbyLookupState.AccessRestricted);
				return this.Entry(
					DatabaseOverviewService.RowKey(known, known.LodestoneId!.Value),
					known.Data.Name, known.Data.HomeWorldId, false,
					profile != null ? new Lazy<LodestoneProfile>(() => profile) : null,
					stored?.ResolvedAtUtc, known, stored?.AvatarUrlHash,
					history.For(known, known.LodestoneId, profile));
			}).ToArray();
	}

	private IReadOnlyList<DatabaseEntryViewModel> HiddenRows(IReadOnlyList<KnownCharacter> rows)
	{
		var found = this.lodestoneCache.FindByNames(
			rows.Select(known => (known.Data.Name, known.Data.HomeWorldId)));
		var held = this.characterDirectory.GetHeldLodestoneIds(
			found.Select(stored => stored.LodestoneId).ToArray());
		var avatarByName = found
			.Where(stored => !held.Contains(stored.LodestoneId))
			.GroupBy(stored => (stored.Name.ToUpperInvariant(), stored.HomeWorldId))
			.ToDictionary(
				group => group.Key,
				group => group.MaxBy(stored => stored.ResolvedAtUtc)!.AvatarUrlHash);
		var history = this.HistoryLookup(
			rows.Select(known => known.Data.ContentId), Array.Empty<ulong>());

		return rows
			.Select(known => this.Entry(
				DatabaseOverviewService.RowKey(known, null), known.Data.Name,
				known.Data.HomeWorldId, false, null, null, known,
				avatarByName.GetValueOrDefault(
					(known.Data.Name.ToUpperInvariant(), known.Data.HomeWorldId)),
				history.For(known, null, null)))
			.ToArray();
	}

	private IReadOnlyList<DatabaseEntryViewModel> UnseenRows(
		IReadOnlyList<ResolvedCharacterEntry> rows)
	{
		var history = this.HistoryLookup(
			Array.Empty<ulong>(), rows.Select(stored => stored.LodestoneId));
		return rows
			.Select(stored =>
			{
				var profile = stored.ToProfile(isPrivate: false);
				return this.Entry(
					DatabaseOverviewService.RowKey(null, stored.LodestoneId), stored.Name,
					stored.HomeWorldId, false, new Lazy<LodestoneProfile>(() => profile),
					stored.ResolvedAtUtc, null, stored.AvatarUrlHash,
					history.For(null, stored.LodestoneId, profile));
			})
			.ToArray();
	}

	private NameHistoryLookup HistoryLookup(
		IEnumerable<ulong> contentIds, IEnumerable<ulong> lodestoneIds) =>
		NameHistoryLookup.Load(
			this.characterDirectory, this.lodestoneCache, this.dataManager, contentIds,
			lodestoneIds);

	private DatabaseEntryViewModel Entry(
		string rowKey,
		string name,
		uint homeWorldId,
		bool isPinned,
		Lazy<LodestoneProfile>? profile,
		DateTime? profileParsedAtUtc,
		KnownCharacter? known,
		string? avatarUrlHash,
		IReadOnlyList<NameHistoryEntry>? history,
		bool isConflicted = false) =>
		new(
			rowKey, name, this.WorldName(homeWorldId), isPinned, profile, profileParsedAtUtc,
			known?.Data, known?.LastSeenUtc, avatarUrlHash,
			GameDataResolver.ResolveDataCenterName(this.dataManager, homeWorldId), history,
			isConflicted, known?.LookupState, known?.DueAtUtc);

	private string WorldName(uint homeWorldId) =>
		GameDataResolver.ResolveWorldName(this.dataManager, homeWorldId);

	private static string RowKey(KnownCharacter? known, ulong? lodestoneId) =>
		known != null ? $"c{known.Data.ContentId}" : $"l{lodestoneId}";

	private static LodestoneProfile BuildReportProfile(PinnedCharacter pin) =>
		new(
			pin.LodestoneId, pin.Name, pin.HomeWorldId, pin.AvatarUrlHash,
			isPartiallyPrivate: pin.LodestoneStatus == PinStatus.Private, pin.FreeCompanyId,
			pin.FreeCompanyName);
}
