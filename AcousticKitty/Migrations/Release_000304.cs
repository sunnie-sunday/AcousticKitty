// SPDX-License-Identifier: GPL-3.0-or-later
// SPDX-FileCopyrightText: 2026 https://echo-unvaulted.net
// SPDX-FileType: SOURCE
// SPDX-FileContributor: Contributions by /xivg/

using System;
using AcousticKitty.Lodestone;

namespace AcousticKitty.Migrations;

internal static class Release_000304
{
	public static string Configuration(ConfigurationTarget target) =>
		$"{Release_000304.QueueAvatarWorldProbes(target)}; {Release_000304.UseAutoQueues(target)}";

	private static string QueueAvatarWorldProbes(ConfigurationTarget target)
	{
		var pastWorlds = AvatarWorldStore.ResolvePastWorlds(
			target.CharacterDirectory.GetNamedHistoryWorlds(), target.DataManager);
		var queued = target.LodestoneCache.AvatarWorlds
			.QueueKnownTransfers(pastWorlds, DateTime.UtcNow);
		return $"{queued} character(s) with a known transfer queued for the avatar world probe";
	}

	private static string UseAutoQueues(ConfigurationTarget target)
	{
		var configuration = target.Configuration;
		var wasManual = configuration.NearbySearchMode == QueueMode.Manual;
		configuration.NearbySearchMode = QueueMode.Auto;
		configuration.RosterQueueMode = QueueMode.Auto;
		return wasManual
			? "the profile queue switched from Manual to Auto"
			: "the profile queue already in Auto";
	}
}
