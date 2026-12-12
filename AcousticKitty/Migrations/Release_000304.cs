// SPDX-License-Identifier: GPL-3.0-or-later
// SPDX-FileCopyrightText: 2026 https://echo-unvaulted.net
// SPDX-FileType: SOURCE
// SPDX-FileContributor: Contributions by /xivg/

using System;
using System.Linq;
using AcousticKitty.Common;

namespace AcousticKitty.Migrations;

internal static class Release_000304
{
	public static string Configuration(ConfigurationTarget target) =>
		Release_000304.QueueAvatarWorldProbes(target);

	private static string QueueAvatarWorldProbes(ConfigurationTarget target)
	{
		var pastWorlds = target.CharacterDirectory.GetNamedHistoryWorlds()
			.Select(entry => (entry.LodestoneId,
				HomeWorldId: GameDataResolver.TryResolveWorldId(
					target.DataManager, entry.HomeWorldName)))
			.Where(entry => entry.HomeWorldId != null)
			.Select(entry => (entry.LodestoneId, entry.HomeWorldId!.Value))
			.Distinct()
			.ToArray();
		var queued = target.LodestoneCache.AvatarWorlds
			.QueueKnownTransfers(pastWorlds, DateTime.UtcNow);
		return $"{queued} character(s) with a known transfer queued for the avatar world probe";
	}
}
