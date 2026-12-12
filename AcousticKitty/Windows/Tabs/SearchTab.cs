// SPDX-License-Identifier: GPL-3.0-or-later
// SPDX-FileCopyrightText: 2026 https://echo-unvaulted.net
// SPDX-FileType: SOURCE
// SPDX-FileContributor: Contributions by /xivg/

using System;
using System.Collections.Generic;
using System.Numerics;
using AcousticKitty.Character;
using AcousticKitty.Common;
using AcousticKitty.Lodestone;
using AcousticKitty.Windows.Views;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Colors;

namespace AcousticKitty.Windows.Tabs;

internal sealed class SearchTab(Plugin plugin)
{
	private const int PageSize = 50;
	private const int MaxListedGroups = 1000;

	private static readonly SocialGroupKind[] GroupKinds =
	[
		SocialGroupKind.FreeCompany,
		SocialGroupKind.Linkshell,
		SocialGroupKind.CrossWorldLinkshell,
		SocialGroupKind.PvpTeam,
	];

	private static readonly string[] GroupKindNames =
		["Free Company", "Linkshell", "Cross-world Linkshell", "PvP Team"];
	private static readonly string[] SearchModeNames = ["Name", "ID"];

	private readonly string[] dataCenterOptions =
		["(Any)", .. GameDataResolver.GetAllDataCenterNames(Plugin.DataManager)];
	private readonly string[] regionOptions =
		["(Any)", .. GameDataResolver.GetAllRegionNames(Plugin.DataManager)];

	private int groupKindIndex;
	private int searchModeIndex;
	private string nameInput = string.Empty;
	private int dataCenterIndex;
	private int regionIndex;
	private string idInput = string.Empty;
	private string membersNameFilter = string.Empty;
	private int membersPage;
	private readonly FilterCache<GroupMemberViewModel> membersFilterCache = new();

	public void Draw()
	{
		var search = plugin.GroupSearchService;
		var busy = search.State is GroupSearchState.SearchingGroups or GroupSearchState.FetchingRoster
			or GroupSearchState.FetchingProfiles;

		if (search.SelectedGroup is { } group)
		{
			this.DrawRosterHeader(search, group, busy);
		}
		else
		{
			this.DrawSearchInputs(search, busy);
		}

		ImGui.Separator();
		ImGui.Spacing();
		if (busy && plugin.LodestoneClient.PagePause is { } pause)
		{
			ImGui.TextColored(
				ImGuiColors.WarningForeground, pause.Describe("Lodestone requests"));
		}

		this.DrawResults(search);
	}

	private void DrawSearchInputs(GroupSearchService search, bool busy)
	{
		var shownKindIndex = this.groupKindIndex;
		var kindPicked = ImGui.Combo(
			"Group Type", ref this.groupKindIndex, GroupKindNames, GroupKindNames.Length);
		if (kindPicked && this.groupKindIndex != shownKindIndex)
		{
			this.ResetMembersView();
			search.ClearResults();
		}

		ImGui.Combo("Search By", ref this.searchModeIndex, SearchModeNames, SearchModeNames.Length);

		var byRegion = GroupKinds[this.groupKindIndex].BelongsToRegion();
		var areaOptions = byRegion ? this.regionOptions : this.dataCenterOptions;
		ref var areaIndex = ref byRegion ? ref this.regionIndex : ref this.dataCenterIndex;

		bool enterPressed;
		if (this.searchModeIndex == (int)GroupSearchMode.Name)
		{
			enterPressed = ImGui.InputText(
				"Name", ref this.nameInput, 128, ImGuiInputTextFlags.EnterReturnsTrue);
			ImGui.Combo(
				byRegion ? "Region (optional)" : "Data Center (optional)", ref areaIndex,
				areaOptions, areaOptions.Length);
		}
		else
		{
			enterPressed = ImGui.InputText(
				"ID", ref this.idInput, 64, ImGuiInputTextFlags.EnterReturnsTrue);
		}

		var searching = search.State == GroupSearchState.SearchingGroups;
		var input = this.searchModeIndex == (int)GroupSearchMode.Name
			? this.nameInput
			: this.idInput;
		var canSearch = !searching && !string.IsNullOrWhiteSpace(input);
		ImGui.BeginDisabled(!canSearch);
		var clicked = ImGui.Button("Search");
		ImGui.EndDisabled();
		if ((clicked || enterPressed) && canSearch)
		{
			var dataCenterOrRegion = areaIndex == 0 ? null : areaOptions[areaIndex];
			this.SubmitSearch(search, dataCenterOrRegion);
		}

		SearchTab.DrawCancelButton(search, busy);
	}

	private void SubmitSearch(GroupSearchService search, string? dataCenterOrRegion)
	{
		var kind = GroupKinds[this.groupKindIndex];
		var mode = (GroupSearchMode)this.searchModeIndex;
		var nameOrId = mode == GroupSearchMode.Name ? this.nameInput.Trim() : this.idInput.Trim();
		if (string.IsNullOrEmpty(nameOrId))
		{
			return;
		}

		this.ResetMembersView();
		search.StartSearch(kind, mode, nameOrId, dataCenterOrRegion);
	}

	private void DrawRosterHeader(GroupSearchService search, GroupSearchResult group, bool busy)
	{
		ProfileView.DrawLayeredIcon(plugin, group.IconUrls, 64f);
		ImGui.SameLine();
		ImGui.BeginGroup();
		ImGui.TextUnformatted(group.Name);
		if (SearchTab.FormatPlaceLine(group) is { } placeLine)
		{
			ImGui.TextColored(ImGuiColors.DalamudGrey3, placeLine);
		}

		var memberCount = search.Members.Count;
		var countNote = search.State is GroupSearchState.Ready or GroupSearchState.FetchingProfiles
			? memberCount == 1 ? ", 1 member" : $", {memberCount} members"
			: string.Empty;
		ImGui.TextColored(ImGuiColors.DalamudGrey3, search.Kind.DisplayName() + countNote);
		ImGui.EndGroup();

		if (ImGui.Button("Back to search"))
		{
			this.ResetMembersView();
			search.BackToSearch();
		}

		SearchTab.DrawCancelButton(search, busy);
	}

	private static void DrawCancelButton(GroupSearchService search, bool busy)
	{
		if (!busy)
		{
			return;
		}

		ImGui.SameLine();
		if (ImGui.Button("Cancel"))
		{
			search.Cancel();
		}
	}

	private static string? FormatPlaceLine(GroupSearchResult group)
	{
		var dataManager = Plugin.DataManager;
		var place = group.DataCenterId is { } dataCenterId
			? GameDataResolver.ResolveDataCenterNameById(dataManager, dataCenterId)
			: group.RegionId is { } regionId
				? GameDataResolver.ResolveRegionName(dataManager, regionId)
				: null;
		var world = group.WorldId is { } worldId
			? GameDataResolver.ResolveWorldName(dataManager, worldId)
			: null;
		return (world, place) switch
		{
			({ } worldName, { } placeName) => $"{worldName} [{placeName}]",
			({ } worldName, null) => worldName,
			(null, { } placeName) => $"[{placeName}]",
			_ => null,
		};
	}

	private void DrawResults(GroupSearchService search)
	{
		switch (search.State)
		{
			case GroupSearchState.SearchingGroups:
				ImGui.TextWrapped(search.MatchPage != null && search.SelectedGroup == null
					? $"Loading page {search.LoadingPage}..."
					: "Searching...");
				return;
			case GroupSearchState.NoMembers:
				ImGui.TextWrapped("This group has no members.");
				return;
			case GroupSearchState.NotFound:
				ImGui.TextColored(ImGuiColors.ErrorForeground, "No matching group found.");
				return;
			case GroupSearchState.Error:
				ImGui.TextColored(ImGuiColors.ErrorForeground, "Something went wrong:");
				ImGui.TextWrapped(search.ErrorMessage ?? "Unknown error.");
				return;
			case GroupSearchState.AwaitingSelection when search.MatchPage is { } matchPage:
				this.DrawMatchPage(matchPage);
				return;
			case GroupSearchState.FetchingRoster:
				ImGui.TextWrapped($"Fetching roster... ({search.Members.Count} members so far)");
				break;
			case GroupSearchState.FetchingProfiles when search.ProfileProgress is { } progress:
				ImGui.TextWrapped(plugin.NearbyCharactersService.IsDraining
					? $"Fetching member profiles... ({progress.Done} of {progress.Total} done)"
					: $"Member profiles queued, the Lodestone queue is stopped. " +
						$"({progress.Done} of {progress.Total} done)");
				break;
			case GroupSearchState.Cancelled:
				ImGui.TextWrapped("Search cancelled.");
				return;
		}

		if (search.Members.Count == 0)
		{
			return;
		}

		var (pageItems, filteredCount, totalPages) = PagedList.Apply(
			this.membersFilterCache, search.Members, this.membersNameFilter, member => member.Entry.Name,
			ref this.membersPage, PageSize);

		PagedList.DrawScrollableList(
			"SearchResults", filteredCount, pageItems, "No members match this filter.",
			this.DrawMemberRow);

		PagedList.DrawFilterAndPagerFooter(
			ref this.membersNameFilter, ref this.membersPage, totalPages, "SearchResults");
	}

	private void ResetMembersView()
	{
		this.membersNameFilter = string.Empty;
		this.membersPage = 0;
	}

	private void DrawMatchPage(GroupSearchPage matchPage)
	{
		var listedNote = matchPage.Total > MaxListedGroups
			? $" The Lodestone lists the first {MaxListedGroups}."
			: string.Empty;
		var foundLine = matchPage.Total == 1
			? "1 group found."
			: $"{matchPage.Total} groups found, pick one.";
		ImGui.TextWrapped(foundLine + listedNote);
		ImGui.Spacing();

		PagedList.DrawScrollableList(
			"GroupMatches", matchPage.Results.Count, matchPage.Results, "No groups on this page.",
			this.DrawGroupMatchRow);

		var page = matchPage.Page - 1;
		PagedList.DrawPager(ref page, matchPage.PageCount, "GroupMatches");
		if (page != matchPage.Page - 1)
		{
			plugin.GroupSearchService.ShowMatchesPage(page + 1);
		}
	}

	private void DrawGroupMatchRow(GroupSearchResult match)
	{
		var placeLine = SearchTab.FormatPlaceLine(match) ?? string.Empty;

		var rowStart = ImGui.GetCursorScreenPos();
		var rowWidth = ImGui.GetContentRegionAvail().X;

		ProfileView.DrawLayeredIcon(plugin, match.IconUrls, 64f);
		ImGui.SameLine();
		ImGui.BeginGroup();
		ImGui.TextUnformatted(match.Name);
		ImGui.TextColored(ImGuiColors.DalamudGrey3, placeLine);
		ImGui.EndGroup();

		var rowHeight = ImGui.GetCursorScreenPos().Y - rowStart.Y;
		ImGui.SetCursorScreenPos(rowStart);
		var rowSize = new Vector2(rowWidth, rowHeight);
		if (ImGui.Selectable($"##{match.Id}", false, ImGuiSelectableFlags.None, rowSize))
		{
			this.ResetMembersView();
			plugin.GroupSearchService.SelectGroup(match);
		}
	}

	private void DrawMemberRow(GroupMemberViewModel member)
	{
		var dataManager = Plugin.DataManager;
		var fallbackWorld = GameDataResolver.ResolveWorldName(dataManager, member.Entry.HomeWorldId);
		var fallbackDataCenter =
			GameDataResolver.ResolveDataCenterName(dataManager, member.Entry.HomeWorldId);
		var primaryLine = ProfileView.FormatPrimaryLine(
			member.KnownCharacter?.Data, member.Profile, member.Entry.Name, fallbackWorld,
			fallbackDataCenter);

		var badge = ProfileView.FormatJobLine(member.KnownCharacter?.Data);

		var statusMessage =
			member.Profile == null &&
				member.KnownCharacter?.LookupState == NearbyLookupState.AccessRestricted
				? "This character's profile is private."
				: null;

		MemberRow.Draw(
			plugin,
			new CharacterRowData(
				member.Entry.CharacterId.ToString(),
				member.IsPinned,
				ProfileView.ResolveAvatar(
					member.Profile, member.Entry.Name, member.Entry.AvatarUrlHash, fallbackWorld),
				primaryLine,
				badge,
				IsBusy: member.Entry.CharacterId == plugin.MemberProfiles.ActiveLodestoneIdOrZero,
				statusMessage,
				member.Profile is { } profile ? new Lazy<LodestoneProfile>(() => profile) : null,
				member.KnownCharacter?.Data,
				member.KnownCharacter?.LastSeenUtc,
				member.NameHistory,
				member.ProfileParsedAtUtc,
				IsConflicted: member.IsConflicted,
				LookupState: member.KnownCharacter?.LookupState));
	}
}
