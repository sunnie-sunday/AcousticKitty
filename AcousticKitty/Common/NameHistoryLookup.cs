// SPDX-License-Identifier: GPL-3.0-or-later
// SPDX-FileCopyrightText: 2026 https://echo-unvaulted.net
// SPDX-FileType: SOURCE
// SPDX-FileContributor: Contributions by /xivg/

using System;
using System.Collections.Generic;
using System.Linq;
using AcousticKitty.Character;
using AcousticKitty.Lodestone;
using Dalamud.Plugin.Services;

namespace AcousticKitty.Common;

internal sealed class NameHistoryLookup
{
	private readonly IDataManager dataManager;
	private readonly IReadOnlyDictionary<ulong, IReadOnlyList<NameHistoryEntry>> inGame;
	private readonly ILookup<ulong, OldLodestoneName> oldNames;
	private readonly ILookup<ulong, AvatarWorld> avatarWorlds;

	private NameHistoryLookup(
		IDataManager dataManager,
		IReadOnlyDictionary<ulong, IReadOnlyList<NameHistoryEntry>> inGame,
		ILookup<ulong, OldLodestoneName> oldNames,
		ILookup<ulong, AvatarWorld> avatarWorlds)
	{
		this.dataManager = dataManager;
		this.inGame = inGame;
		this.oldNames = oldNames;
		this.avatarWorlds = avatarWorlds;
	}

	public static NameHistoryLookup Load(
		CharacterDirectory characterDirectory,
		LodestoneCache lodestoneCache,
		IDataManager dataManager,
		IEnumerable<ulong> contentIds,
		IEnumerable<ulong> lodestoneIds)
	{
		var ids = lodestoneIds.Distinct().ToArray();
		return new(
			dataManager,
			characterDirectory.GetNameHistories(contentIds),
			lodestoneCache.GetOldNames(ids).ToLookup(name => name.LodestoneId),
			lodestoneCache.AvatarWorlds.GetWorlds(ids).ToLookup(world => world.LodestoneId));
	}

	public IReadOnlyList<NameHistoryEntry>? For(
		KnownCharacter? character, ulong? lodestoneId, LodestoneProfile? profile,
		ulong? contentId = null)
	{
		var historyContentId = character?.Data.ContentId ?? contentId;
		var entries = (historyContentId is { } key ? this.inGame.GetValueOrDefault(key) : null)
			?? Array.Empty<NameHistoryEntry>();
		var shown = new List<(string Name, string World)>();
		if (character != null)
		{
			shown.Add((character.Data.Name, this.WorldName(character.Data.HomeWorldId)));
		}

		if (profile != null)
		{
			shown.Add((profile.Name, this.WorldName(profile.HomeWorldId)));
		}

		var lodestone =
			(lodestoneId is { } id ? this.oldNames[id] : Enumerable.Empty<OldLodestoneName>())
			.Select(name => new NameHistoryEntry(
				name.Name, this.WorldName(name.HomeWorldId), name.SeenUntilUtc))
			.Where(name =>
				!shown.Any(pair => NameHistoryLookup.SameName(pair.Name, pair.World, name)) &&
				!entries.Any(entry =>
					NameHistoryLookup.SameName(entry.Name, entry.HomeWorldName, name)))
			.ToArray();
		var listedWorlds = shown.Select(pair => pair.World)
			.Concat(entries.Select(entry => entry.HomeWorldName))
			.Concat(lodestone.Select(entry => entry.HomeWorldName))
			.ToHashSet(StringComparer.OrdinalIgnoreCase);
		var probed = (lodestoneId is { } probedId
				? this.avatarWorlds[probedId]
				: Enumerable.Empty<AvatarWorld>())
			.Select(world => new NameHistoryEntry(
				string.Empty, this.WorldName(world.HomeWorldId), world.FoundAtUtc))
			.Where(entry => !listedWorlds.Contains(entry.HomeWorldName))
			.ToArray();
		return entries.Count + lodestone.Length + probed.Length == 0
			? null
			: entries.Concat(lodestone).Concat(probed)
				.OrderByDescending(entry => entry.SeenUntilUtc)
				.ToArray();
	}

	private static bool SameName(string name, string world, NameHistoryEntry entry) =>
		string.Equals(name, entry.Name, StringComparison.OrdinalIgnoreCase) &&
		string.Equals(world, entry.HomeWorldName, StringComparison.OrdinalIgnoreCase);

	private string WorldName(uint homeWorldId) =>
		GameDataResolver.ResolveWorldName(this.dataManager, homeWorldId);
}
