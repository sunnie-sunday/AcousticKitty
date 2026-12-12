// SPDX-License-Identifier: GPL-3.0-or-later
// SPDX-FileCopyrightText: 2026 https://echo-unvaulted.net
// SPDX-FileType: SOURCE
// SPDX-FileContributor: Contributions by /xivg/

using System;
using System.Collections.Generic;
using System.Linq;
using AcousticKitty.Character;
using AcousticKitty.Lodestone;
using AcousticKitty.Windows.Views;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Colors;

namespace AcousticKitty.Windows.Tabs;

internal sealed class QueuesTab(Plugin plugin)
{
	private const int PageSize = 100;

	private string profileNameFilter = string.Empty;
	private int profilePage;
	private string rosterNameFilter = string.Empty;
	private int rosterPage;
	private string avatarNameFilter = string.Empty;
	private int avatarPage;

	private readonly FilterCache<ProfileQueueRow> profileFilterCache = new();
	private readonly FilterCache<RosterFetch> rosterFilterCache = new();
	private readonly FilterCache<AvatarRequest> avatarFilterCache = new();

	private IReadOnlyList<NearbyMemberViewModel>? profileRowsQueue;
	private int profileRowsPinCount = -1;
	private IReadOnlyList<MemberProfileRequest>? profileRowsMembers;
	private IReadOnlyList<ProfileQueueRow> profileRows = Array.Empty<ProfileQueueRow>();

	public void Draw()
	{
		if (!ImGui.BeginTabBar("QueuesSubTabs"))
		{
			return;
		}

		var nearby = plugin.NearbyCharactersService;
		var profileCount = nearby.Queue.Count + plugin.ProfileRefresh.PendingCount +
			plugin.MemberProfiles.Pending.Count;
		var profileCountLabel =
			nearby.QueueMightHaveMore ? $"{profileCount}+" : profileCount.ToString();
		if (ImGui.BeginTabItem($"Profiles ({profileCountLabel})###QueuesProfilesTab"))
		{
			this.DrawProfileQueue(nearby);
			ImGui.EndTabItem();
		}

		var rosterFetches = plugin.RosterQueue.ActiveRosterFetches;
		if (ImGui.BeginTabItem($"Rosters ({rosterFetches.Count})###QueuesRostersTab"))
		{
			this.DrawRosterQueue(rosterFetches);
			ImGui.EndTabItem();
		}

		var avatars = plugin.AvatarRequests.Pending;
		var avatarCountLabel = avatars.HasMore ? $"{avatars.Count}+" : avatars.Count.ToString();
		if (ImGui.BeginTabItem($"Avatars ({avatarCountLabel})###QueuesAvatarsTab"))
		{
			QueuesTab.DrawPause(plugin.LodestoneClient.AvatarPause, "Avatar requests");
			QueuesTab.DrawQueue(
				avatars, "No avatar is waiting.", this.avatarFilterCache,
				ref this.avatarNameFilter, ref this.avatarPage, request => request.Name,
				"AvatarQueue", QueuesTab.DrawAvatarRow);
			ImGui.EndTabItem();
		}

		ImGui.EndTabBar();
	}

	private void DrawProfileQueue(NearbyCharactersService nearby)
	{
		var isManual = plugin.Configuration.NearbySearchMode == QueueMode.Manual;
		var isDraining = nearby.IsDraining;

		if (isDraining)
		{
			ImGui.TextColored(ImGuiColors.SuccessForeground, "Lodestone search active...");
		}
		else
		{
			ImGui.TextColored(ImGuiColors.ErrorForeground, "Lodestone search stopped.");
		}

		ImGui.SameLine();

		if (isManual)
		{
			RightAlignedButton.Draw(
				isDraining ? "Stop Lodestone queue" : "Start Lodestone queue",
				true,
				isDraining ? nearby.StopSearch : nearby.RunSearchOnce,
				"QueueRunSearch");
		}
		else
		{
			RightAlignedButton.Draw(
				"Auto Lodestone queue", false, nearby.RunSearchOnce, "QueueRunSearch");
		}

		QueuesTab.DrawPause(plugin.LodestoneClient.PagePause, "Lodestone requests");
		QueuesTab.DrawQueue(
			this.GetProfileRows(nearby), "The Lodestone profile queue is empty.",
			this.profileFilterCache, ref this.profileNameFilter, ref this.profilePage,
			row => row.Name, "ProfileQueue", QueuesTab.DrawProfileRow);
	}

	private void DrawRosterQueue(IReadOnlyList<RosterFetch> rosterFetches)
	{
		var rosterQueue = plugin.RosterQueue;
		var isRunning = rosterQueue.IsRunning;

		if (isRunning)
		{
			ImGui.TextColored(ImGuiColors.SuccessForeground, "Roster search active...");
		}
		else
		{
			ImGui.TextColored(ImGuiColors.ErrorForeground, "Roster search stopped.");
		}

		ImGui.SameLine();

		if (plugin.Configuration.RosterQueueMode == QueueMode.Manual)
		{
			RightAlignedButton.Draw(
				isRunning ? "Stop roster queue" : "Start roster queue",
				true,
				isRunning ? rosterQueue.Stop : rosterQueue.Start,
				"QueueRunRosters");
		}
		else
		{
			RightAlignedButton.Draw(
				"Auto roster queue", false, rosterQueue.Start, "QueueRunRosters");
		}

		QueuesTab.DrawPause(plugin.LodestoneClient.PagePause, "Lodestone requests");
		QueuesTab.DrawQueue(
			rosterFetches, "No roster is being fetched.", this.rosterFilterCache,
			ref this.rosterNameFilter, ref this.rosterPage, fetch => fetch.Name,
			"RosterQueue", QueuesTab.DrawRosterRow);
	}

	private IReadOnlyList<ProfileQueueRow> GetProfileRows(NearbyCharactersService nearby)
	{
		var queue = nearby.Queue;
		var pinCount = plugin.ProfileRefresh.PendingCount;
		var members = plugin.MemberProfiles.Pending;
		if (ReferenceEquals(queue, this.profileRowsQueue) &&
			pinCount == this.profileRowsPinCount &&
			ReferenceEquals(members, this.profileRowsMembers))
		{
			return this.profileRows;
		}

		this.profileRows = plugin.ProfileRefresh.Pending
			.Select(pending => new ProfileQueueRow(
				pending.Pin.Name, pending.WorldName, "Lodestone ID", pending.Pin.LodestoneId))
			.Concat(members.Select(request => new ProfileQueueRow(
				request.Name, request.WorldName, "Lodestone ID", request.LodestoneId)))
			.Concat(queue.Select(member => new ProfileQueueRow(
				member.KnownCharacter.Data.Name, member.WorldName, "Content ID",
				member.KnownCharacter.Data.ContentId)))
			.ToArray();
		this.profileRowsQueue = queue;
		this.profileRowsPinCount = pinCount;
		this.profileRowsMembers = members;
		return this.profileRows;
	}

	private static void DrawQueue<T>(
		IReadOnlyList<T> items,
		string emptyMessage,
		FilterCache<T> filterCache,
		ref string nameFilter,
		ref int page,
		Func<T, string> nameSelector,
		string idSuffix,
		Action<T> drawRow)
	{
		ImGui.Spacing();

		if (items.Count == 0)
		{
			ImGui.TextWrapped(emptyMessage);
			return;
		}

		var (pageItems, filteredCount, totalPages) =
			PagedList.Apply(filterCache, items, nameFilter, nameSelector, ref page, PageSize);

		PagedList.DrawScrollableList(
			idSuffix, filteredCount, pageItems, "No entries match this filter.", drawRow,
			virtualizeUniformRows: true);

		PagedList.DrawFilterAndPagerFooter(ref nameFilter, ref page, totalPages, idSuffix);
	}

	private static void DrawPause(LodestonePause? pause, string requests)
	{
		if (pause != null)
		{
			ImGui.TextColored(ImGuiColors.WarningForeground, pause.Describe(requests));
		}
	}

	private static void DrawProfileRow(ProfileQueueRow row)
	{
		ImGui.TextUnformatted($"{row.Name} @ {row.WorldName}");
		ImGui.TextColored(ImGuiColors.DalamudGrey3, $"{row.IdLabel} {row.Id}");
	}

	private static void DrawRosterRow(RosterFetch fetch)
	{
		ImGui.TextUnformatted(fetch.Name);
		ImGui.TextColored(
			ImGuiColors.DalamudGrey3, $"{fetch.Kind.DisplayName()} ID: {fetch.GroupId}");
	}

	private static void DrawAvatarRow(AvatarRequest request)
	{
		ImGui.TextUnformatted($"{request.Name} @ {request.WorldName}");
		ImGui.TextColored(ImGuiColors.DalamudGrey3, $"Avatar ID {request.AvatarHash}");
	}

	private sealed record ProfileQueueRow(string Name, string WorldName, string IdLabel, ulong Id);
}
