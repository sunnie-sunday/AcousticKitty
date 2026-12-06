// SPDX-License-Identifier: GPL-3.0-or-later
// SPDX-FileCopyrightText: 2026 https://echo-unvaulted.net
// SPDX-FileType: SOURCE
// SPDX-FileContributor: Contributions by /xivg/

using System;
using AcousticKitty.Common;
using Dalamud.Plugin.Services;

namespace AcousticKitty.Character;

public static class CharacterTransferRecorder
{
	public static void Record(
		CharacterDirectory characterDirectory,
		IDataManager dataManager,
		ulong contentId,
		string oldName,
		uint oldHomeWorldId,
		DateTime oldLastSeenUtc,
		string newName,
		uint newHomeWorldId,
		ulong? lodestoneId)
	{
		var previousWorldName = GameDataResolver.ResolveWorldName(dataManager, oldHomeWorldId);
		characterDirectory.RecordNameHistory(contentId, oldName, previousWorldName, oldLastSeenUtc);

		if (lodestoneId == null)
		{
			return;
		}

		characterDirectory.SetLookupResult(
			contentId, lodestoneId, NearbyLookupState.Pending, null, dueAtUtc: DateTime.UtcNow);
	}
}
