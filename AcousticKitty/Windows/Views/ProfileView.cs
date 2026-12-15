// SPDX-License-Identifier: GPL-3.0-or-later
// SPDX-FileCopyrightText: 2026 https://echo-unvaulted.net
// SPDX-FileType: SOURCE
// SPDX-FileContributor: Contributions by /xivg/

using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using AcousticKitty.Character;
using AcousticKitty.Common;
using AcousticKitty.Lodestone;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Textures.TextureWraps;

namespace AcousticKitty.Windows.Views;

internal static class ProfileView
{
	public static AvatarRequest? ResolveAvatar(
		LodestoneProfile? profile, string fallbackName, string? fallbackAvatarUrlHash,
		string worldName) =>
		profile?.AvatarUrlHash is { } hash
			? AvatarRequest.For(
				profile.Name, hash,
				GameDataResolver.ResolveWorldName(Plugin.DataManager, profile.HomeWorldId))
			: AvatarRequest.For(fallbackName, fallbackAvatarUrlHash, worldName);

	public static void DrawAvatar(Plugin plugin, AvatarRequest? avatar, float size)
	{
		IDalamudTextureWrap? texture = null;
		if (avatar != null)
		{
			var textureTask =
				plugin.AvatarTextureCache.GetOrFetchAsync(avatar, CancellationToken.None);
			if (textureTask.IsCompletedSuccessfully)
			{
				texture = textureTask.Result;
			}
		}

		if (texture != null)
		{
			ImGui.Image(texture.Handle, new Vector2(size, size));
		}
		else
		{
			ImGui.Dummy(new Vector2(size, size));
		}
	}

	public static void DrawLayeredIcon(Plugin plugin, IReadOnlyList<string> iconUrls, float size)
	{
		var origin = ImGui.GetCursorScreenPos();
		var drewAny = false;
		foreach (var url in iconUrls)
		{
			var textureTask = plugin.AvatarTextureCache.GetOrFetchAsync(url, CancellationToken.None);
			if (textureTask.IsCompletedSuccessfully && textureTask.Result is { } texture)
			{
				ImGui.SetCursorScreenPos(origin);
				ImGui.Image(texture.Handle, new Vector2(size, size));
				drewAny = true;
			}
		}

		if (drewAny)
		{
			ImGui.SetCursorScreenPos(new Vector2(origin.X, origin.Y + size));
		}
		else
		{
			ImGui.Dummy(new Vector2(size, size));
		}
	}

	public static string FormatNameLine(string name, string? title) =>
		title != null ? $"{name}  <{title}>" : name;

	public static string FormatPrimaryLine(
		string name, string? title, string world, string? dataCenter)
	{
		var worldLine = dataCenter != null ? $"{world} [{dataCenter}]" : world;
		return $"{ProfileView.FormatNameLine(name, title)}\n{worldLine}";
	}

	public static string FormatPrimaryLine(LodestoneProfile profile)
	{
		var dataManager = Plugin.DataManager;
		var world = GameDataResolver.ResolveWorldName(dataManager, profile.HomeWorldId);
		var dataCenter = GameDataResolver.ResolveDataCenterName(dataManager, profile.HomeWorldId);
		return ProfileView.FormatPrimaryLine(profile.Name, null, world, dataCenter);
	}

	public static string FormatPrimaryLine(
		PlayerLocalData? data, LodestoneProfile? profile,
		string fallbackName, string fallbackWorld, string? fallbackDataCenter)
	{
		if (data != null)
		{
			var dataManager = Plugin.DataManager;
			var title = GameDataResolver.ResolveTitleName(dataManager, data.TitleId, data.Gender);
			var world = GameDataResolver.ResolveWorldName(dataManager, data.HomeWorldId);
			var dataCenter = GameDataResolver.ResolveDataCenterName(dataManager, data.HomeWorldId);
			return ProfileView.FormatPrimaryLine(data.Name, title, world, dataCenter);
		}

		return profile != null
			? ProfileView.FormatPrimaryLine(profile)
			: ProfileView.FormatPrimaryLine(fallbackName, null, fallbackWorld, fallbackDataCenter);
	}

	public static void DrawField(string label, string value, bool isDrift = false)
	{
		ImGui.TextColored(ImGuiColors.DalamudGrey3, $"{label}:");
		ImGui.SameLine();
		if (isDrift)
		{
			ImGui.TextColored(ImGuiColors.WarningForeground, value);
		}
		else
		{
			ImGui.TextUnformatted(value);
		}
	}

	public static bool NameDrifted(PlayerLocalData data, LodestoneProfile profile) =>
		!string.Equals(data.Name, profile.Name, StringComparison.OrdinalIgnoreCase);

	public static bool HomeWorldDrifted(PlayerLocalData data, LodestoneProfile profile) =>
		data.HomeWorldId != profile.HomeWorldId;

	public static void DrawCollapsedBody(
		LodestoneProfile profile, PlayerLocalData? compareData = null,
		IReadOnlyList<NameHistoryEntry>? nameHistory = null, DateTime? parsedAtUtc = null,
		DateTime? privateAsOfUtc = null)
	{
		ProfileView.DrawIdentityFields(profile, compareData, parsedAtUtc);
		if (compareData == null)
		{
			ProfileView.DrawAlsoKnownAs(nameHistory);
		}

		ProfileView.DrawTransfers(profile, nameHistory);
		ProfileView.DrawCoreFields(profile);

		if (profile.IsPartiallyPrivate)
		{
			ImGui.TextColored(
				ImGuiColors.ErrorForeground,
				privateAsOfUtc is { } asOfUtc
					? $"This character's profile was private as of {DisplayFormat.Date(asOfUtc)}."
					: "This character's profile is private.");
		}
	}

	public static void DrawAlsoKnownAs(IReadOnlyList<NameHistoryEntry>? nameHistory)
	{
		if (nameHistory == null)
		{
			return;
		}

		var otherNames = nameHistory
			.Where(entry => !string.IsNullOrEmpty(entry.Name))
			.Select(entry => $"{entry.Name}@{entry.HomeWorldName}")
			.ToArray();
		if (otherNames.Length > 0)
		{
			ProfileView.DrawField("Also known as", string.Join(", ", otherNames));
		}
	}

	private static void DrawTransfers(
		LodestoneProfile profile, IReadOnlyList<NameHistoryEntry>? nameHistory)
	{
		if (nameHistory == null)
		{
			return;
		}

		var currentWorld = GameDataResolver.ResolveWorldName(Plugin.DataManager, profile.HomeWorldId);
		var worlds = nameHistory
			.Select(entry => entry.HomeWorldName)
			.Append(currentWorld)
			.Distinct(StringComparer.OrdinalIgnoreCase)
			.OrderBy(world => world, StringComparer.OrdinalIgnoreCase)
			.ToArray();

		if (worlds.Length > 1)
		{
			ProfileView.DrawField("Transfers", string.Join(", ", worlds));
		}
	}

	private static void DrawIdentityFields(
		LodestoneProfile profile, PlayerLocalData? compareData, DateTime? parsedAtUtc = null)
	{
		var world = GameDataResolver.ResolveWorldName(Plugin.DataManager, profile.HomeWorldId);
		ProfileView.DrawField("Lodestone ID", profile.LodestoneId.ToString());
		ProfileView.DrawField(
			"Name", profile.Name, compareData != null && ProfileView.NameDrifted(compareData, profile));
		ProfileView.DrawField(
			"Home World", world,
			compareData != null && ProfileView.HomeWorldDrifted(compareData, profile));

		if (parsedAtUtc is { } timestamp)
		{
			ProfileView.DrawField("Time parsed", DisplayFormat.Timestamp(timestamp));
		}
	}

	public static string? FormatJobLine(PlayerLocalData? data) =>
		data != null
			? $"{GameDataResolver.ResolveJobAbbreviation(Plugin.DataManager, data.JobId)} " +
				$"(Lv. {data.Level})"
			: null;

	private static void DrawCoreFields(LodestoneProfile profile)
	{
		if (profile.FreeCompanyName != null)
		{
			ProfileView.DrawField("Free Company", profile.FreeCompanyName);
			ProfileView.DrawField("Free Company ID", profile.FreeCompanyId?.ToString() ?? "unknown");
		}
	}
}
