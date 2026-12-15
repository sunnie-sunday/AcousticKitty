// SPDX-License-Identifier: GPL-3.0-or-later
// SPDX-FileCopyrightText: 2026 https://echo-unvaulted.net
// SPDX-FileType: SOURCE
// SPDX-FileContributor: Contributions by /xivg/

using System;
using System.Collections.Generic;
using System.Linq;
using AcousticKitty.Character;
using AcousticKitty.Common;
using AcousticKitty.Lodestone;
using Dalamud.Plugin.Services;

namespace AcousticKitty.Echo;

public sealed class ReportImport(
	EchoList echoList,
	CharacterDirectory characterDirectory,
	LodestoneCache lodestoneCache,
	RosterQueue rosterQueue,
	IDataManager dataManager,
	IPluginLog log)
{
	public void ApplyOnce(Configuration configuration)
	{
		if (echoList.ReportVersion is not { } version ||
			echoList.ReportCommittedAtUtc is not { } committedAtUtc ||
			echoList.All.Count == 0 || configuration.ReportAppliedFor == version)
		{
			return;
		}

		try
		{
			foreach (var pin in echoList.All)
			{
				this.RenameIfSeenBefore(pin, committedAtUtc);
				this.ResolvePin(pin);
				this.ImportHistory(pin, committedAtUtc);
			}

			configuration.ReportAppliedFor = version;
			configuration.Save();
			log.Information(
				$"Applied report {version} to {echoList.All.Count} pinned character(s).");
		}
		catch (Exception ex)
		{
			log.Error(ex, $"Failed to apply report {version}; retrying on the next launch.");
		}
	}

	public void ResolvePin(PinnedCharacter pin)
	{
		if (echoList.ReportCommittedAtUtc is not { } committedAtUtc)
		{
			return;
		}

		var row = characterDirectory.TryGetByContentId(pin.ContentId);
		if (row == null)
		{
			characterDirectory.ReleaseLodestoneId(pin.LodestoneId, pin.ContentId, DateTime.UtcNow);
		}
		else if (!ReportImport.KeepsTransferred(row, pin))
		{
			characterDirectory.ClaimLodestoneId(
				pin.ContentId, pin.LodestoneId, ReportImport.StateOf(pin), releaseOthers: true,
				DateTime.UtcNow);
		}

		lodestoneCache.SaveResolvedId(
			pin.LodestoneId, pin.Name, pin.HomeWorldId, committedAtUtc, pin.AvatarUrlHash,
			pin.FreeCompanyId, pin.FreeCompanyName, freeCompanyKnown: true);

		if (row != null)
		{
			this.RecordFreeCompanyTag(row, pin);
		}
	}

	private void RenameIfSeenBefore(PinnedCharacter pin, DateTime committedAtUtc)
	{
		if (characterDirectory.TryGetByContentId(pin.ContentId) is not { } row ||
			row.LastSeenUtc >= committedAtUtc || ReportImport.SameNameWorld(row, pin))
		{
			return;
		}

		CharacterTransferRecorder.Record(
			characterDirectory, dataManager,
			pin.ContentId, row.Data.Name, row.Data.HomeWorldId, row.LastSeenUtc,
			pin.Name, pin.HomeWorldId, pin.LodestoneId);
		characterDirectory.UpdateNameWorld(pin.ContentId, pin.Name, pin.HomeWorldId);
	}

	private void ImportHistory(PinnedCharacter pin, DateTime committedAtUtc)
	{
		var history = characterDirectory.GetNameHistories([pin.ContentId])
			.GetValueOrDefault(pin.ContentId) ?? Array.Empty<NameHistoryEntry>();
		var listedWorlds = history
			.Select(entry => entry.HomeWorldName)
			.Append(this.WorldName(pin.HomeWorldId))
			.ToHashSet(StringComparer.OrdinalIgnoreCase);
		foreach (var worldName in pin.TransferWorldIds.Select(this.WorldName))
		{
			if (listedWorlds.Add(worldName))
			{
				characterDirectory.RecordNameHistory(
					pin.ContentId, string.Empty, worldName, committedAtUtc);
			}
		}

		var listedNames = history
			.Select(entry => $"{entry.Name}@{entry.HomeWorldName}")
			.Append($"{pin.Name}@{this.WorldName(pin.HomeWorldId)}")
			.ToHashSet(StringComparer.OrdinalIgnoreCase);
		foreach (var pastName in pin.PastNames)
		{
			var worldName = this.WorldName(pastName.HomeWorldId);
			if (listedNames.Add($"{pastName.Name}@{worldName}"))
			{
				characterDirectory.RecordNameHistory(
					pin.ContentId, pastName.Name, worldName, committedAtUtc);
			}
		}
	}

	private string WorldName(uint homeWorldId) =>
		GameDataResolver.ResolveWorldName(dataManager, homeWorldId);

	private void RecordFreeCompanyTag(KnownCharacter row, PinnedCharacter pin)
	{
		if (row.Data.HomeWorldId == pin.HomeWorldId &&
			FreeCompanyTagSighting.From(row, pin.FreeCompanyId, dataManager) is { } sighting &&
			lodestoneCache.FreeCompanies.RecordTags([sighting])[0])
		{
			rosterQueue.ForceResolveForHiddenWithTag(row, pin.FreeCompanyId, pin.FreeCompanyName);
		}
	}

	private static bool KeepsTransferred(KnownCharacter row, PinnedCharacter pin) =>
		row.LookupState == NearbyLookupState.Transferred && !ReportImport.SameNameWorld(row, pin);

	private static bool SameNameWorld(KnownCharacter row, PinnedCharacter pin) =>
		string.Equals(row.Data.Name, pin.Name, StringComparison.OrdinalIgnoreCase) &&
		row.Data.HomeWorldId == pin.HomeWorldId;

	private static NearbyLookupState StateOf(PinnedCharacter pin) => pin.LodestoneStatus switch
	{
		PinStatus.Private => NearbyLookupState.AccessRestricted,
		PinStatus.Deleted => NearbyLookupState.Deleted,
		_ => NearbyLookupState.Found,
	};
}
