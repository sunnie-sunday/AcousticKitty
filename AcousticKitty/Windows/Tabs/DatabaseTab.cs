// SPDX-License-Identifier: GPL-3.0-or-later
// SPDX-FileCopyrightText: 2026 https://echo-unvaulted.net
// SPDX-FileType: SOURCE
// SPDX-FileContributor: Contributions by /xivg/

using System;
using System.Collections.Generic;
using AcousticKitty.Character;
using AcousticKitty.Common;
using AcousticKitty.Windows.Views;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Colors;

namespace AcousticKitty.Windows.Tabs;

internal sealed class DatabaseTab(Plugin plugin)
{
	private enum DatabaseSubTab
	{
		Stalkers,
		Matched,
		Hidden,
		Unseen,
	}

	private readonly int[] pages = new int[4];
	private readonly Dictionary<string, string> hiddenLodestoneIdInputs = new();

	private string nameFilter = string.Empty;
	private DatabaseSubTab? lastDrawnSubTab;
	private int reloadedHiddenChangeCount;
	private bool refreshRequested;

	public void Draw(bool justSelected)
	{
		var overview = plugin.DatabaseOverviewService;

		this.DrawFilterAndRefresh(overview);
		ImGui.Spacing();

		if (!ImGui.BeginTabBar("DatabaseSubTabs"))
		{
			return;
		}

		DatabaseSubTab? activeSubTab = null;
		foreach (var tab in Enum.GetValues<DatabaseSubTab>())
		{
			var source = DatabaseTab.SourceOf(overview, tab);
			if (!ImGui.BeginTabItem($"{this.TabLabel(tab, source)}###Database{tab}Tab"))
			{
				continue;
			}

			activeSubTab = tab;
			this.DrawSection(source, ref this.pages[(int)tab], tab);
			ImGui.EndTabItem();
		}

		ImGui.EndTabBar();

		if (activeSubTab is { } active)
		{
			var hiddenChangeCount = plugin.GroupSearchService.ResolvedHiddenCount +
				plugin.NearbyCharactersService.OverrideChangeCount;
			var hiddenChanged = active == DatabaseSubTab.Hidden &&
				hiddenChangeCount != this.reloadedHiddenChangeCount;
			var refresh = justSelected || this.lastDrawnSubTab != active || this.refreshRequested ||
				hiddenChanged;
			if (refresh && active == DatabaseSubTab.Hidden)
			{
				this.reloadedHiddenChangeCount = hiddenChangeCount;
			}

			DatabaseTab.SourceOf(overview, active)
				.Request(this.nameFilter, this.pages[(int)active], refresh);
		}

		this.refreshRequested = false;
		this.lastDrawnSubTab = activeSubTab ?? this.lastDrawnSubTab;
	}

	private static DatabasePageSource SourceOf(
		DatabaseOverviewService overview, DatabaseSubTab tab) =>
		tab switch
		{
			DatabaseSubTab.Stalkers => overview.Pinned,
			DatabaseSubTab.Matched => overview.Matched,
			DatabaseSubTab.Hidden => overview.Hidden,
			_ => overview.Unseen,
		};

	private string TabLabel(DatabaseSubTab tab, DatabasePageSource source) =>
		this.lastDrawnSubTab == tab && source.Current.Count is { } count
			? $"{tab} ({count})"
			: tab.ToString();

	private void DrawFilterAndRefresh(DatabaseOverviewService overview)
	{
		var isReloading = this.lastDrawnSubTab is { } tab &&
			DatabaseTab.SourceOf(overview, tab).IsLoading;

		FilterAndButtonsRow.Draw(
			ref this.nameFilter,
			onFilterChanged: () => Array.Clear(this.pages),
			button: ("Refresh", !isReloading, () => this.refreshRequested = true),
			idSuffix: "DatabaseRefresh",
			busyMessage: isReloading ? "Refreshing..." : null);
	}

	private void DrawSection(DatabasePageSource source, ref int page, DatabaseSubTab tab)
	{
		var current = source.Current;
		if (!source.IsLoading && current.TotalPages is { } totalPages)
		{
			page = Math.Min(page, totalPages - 1);
		}

		var childId = $"Database{tab}";
		if (current.Rows.Count == 0)
		{
			if (source.IsLoading || current.Generation < 0)
			{
				ImGui.TextColored(ImGuiColors.DalamudGrey3, "Loading...");
			}
			else
			{
				ImGui.TextWrapped(
					this.nameFilter.Length == 0
						? DatabaseTab.EmptyMessage(tab)
						: "No characters match this filter.");
			}

			if (page > 0)
			{
				PagedList.DrawPager(ref page, current.TotalPages, current.HasNext, childId);
			}

			return;
		}

		PagedList.DrawScrollableList(
			childId, current.Rows.Count, current.Rows, "No characters match this filter.",
			entry => this.DrawEntry(entry, tab == DatabaseSubTab.Hidden));

		PagedList.DrawPager(ref page, current.TotalPages, current.HasNext, childId);
	}

	private static string EmptyMessage(DatabaseSubTab tab) => tab switch
	{
		DatabaseSubTab.Stalkers => "The bundled list has no pinned characters.",
		DatabaseSubTab.Matched =>
			"No character has both Character Data and a matched Lodestone profile yet.",
		DatabaseSubTab.Hidden =>
			"No character with Character Data is hidden, held or failing its lookups yet.",
		_ => "No Lodestone match is known for a character without Character Data yet.",
	};

	private static string HiddenStatusMessage(DatabaseEntryViewModel entry) =>
		entry.LookupState switch
		{
			NearbyLookupState.ConflictHold when entry.DueAtUtc is { } dueAtUtc =>
				"Another character holds this name. Retrying after " +
				$"{DisplayFormat.Date(dueAtUtc)}.",
			NearbyLookupState.ConflictHold => "Another character holds this name.",
			NearbyLookupState.Transferred => "Another character now has this name and world.",
			NearbyLookupState.Error => "Lookup failed, add a Lodestone ID to try again.",
			_ => "This character is hidden from search results.",
		};

	private void DrawEntry(DatabaseEntryViewModel entry, bool isHidden)
	{
		var primaryLine = ProfileView.FormatPrimaryLine(
			entry.CharacterData, entry.Profile?.Value, entry.Name, entry.World, entry.DataCenter);
		var badge = ProfileView.FormatJobLine(entry.CharacterData);

		var (rowStartX, rowStartY, availWidth) = RowOverlay.CaptureStart();

		var statusMessage = isHidden ? DatabaseTab.HiddenStatusMessage(entry) : null;
		var showsOverride = isHidden && entry.CharacterData != null &&
			entry.LookupState is NearbyLookupState.NotFound or NearbyLookupState.Error;

		MemberRow.Draw(
			plugin,
			new CharacterRowData(
				entry.RowKey,
				entry.IsPinned,
				ProfileView.ResolveAvatar(
					entry.Profile?.Value, entry.Name, entry.AvatarUrlHash, entry.World),
				primaryLine,
				badge,
				IsBusy: false,
				statusMessage,
				entry.Profile,
				entry.CharacterData,
				entry.CharacterDataAsOfUtc,
				entry.NameHistory,
				entry.ProfileParsedAtUtc,
				ShowsBadge: !isHidden,
				ShowsBackground: !isHidden,
				IsConflicted: entry.IsConflicted,
				LookupState: entry.LookupState));

		var rowEndY = ImGui.GetCursorPosY();

		if (showsOverride && entry.CharacterData is { } data)
		{
			this.DrawOverride(entry, data, rowStartX, rowStartY, availWidth);
		}

		RowOverlay.RestoreBelow(rowEndY);
	}

	private void DrawOverride(
		DatabaseEntryViewModel entry, PlayerLocalData data, float rowStartX, float rowStartY,
		float availWidth) =>
		LodestoneOverride.Draw(
			this.hiddenLodestoneIdInputs, entry.RowKey, data.Name, data.FreeCompanyTag, entry.World,
			data.ContentId, plugin.NearbyCharactersService.QueueOverride, rowStartX, rowStartY,
			availWidth);
}
