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
	public static bool RecordIfMoved(
		CharacterDirectory characterDirectory,
		IDataManager dataManager,
		KnownCharacter? old,
		string newName,
		uint newHomeWorldId)
	{
		if (old == null ||
			CharacterKey.SameNameWorld(
				old.Data.Name, old.Data.HomeWorldId, newName, newHomeWorldId))
		{
			return false;
		}

		CharacterTransferRecorder.Record(characterDirectory, dataManager, old, old.LodestoneId);
		return true;
	}

	public static void Record(
		CharacterDirectory characterDirectory,
		IDataManager dataManager,
		KnownCharacter old,
		ulong? lodestoneId)
	{
		characterDirectory.RecordPastName(
			old.Data.ContentId, old.Data.Name,
			GameDataResolver.ResolveWorldName(dataManager, old.Data.HomeWorldId), old.LastSeenUtc);

		if (lodestoneId == null)
		{
			return;
		}

		characterDirectory.SetLookupResult(
			old.Data.ContentId, lodestoneId, NearbyLookupState.Pending, null,
			dueAtUtc: DateTime.UtcNow);
	}
}
