// SPDX-License-Identifier: GPL-3.0-or-later
// SPDX-FileCopyrightText: 2026 https://echo-unvaulted.net
// SPDX-FileType: SOURCE
// SPDX-FileContributor: Contributions by /xivg/

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using AcousticKitty.Common;
using Json.Schema;

namespace AcousticKitty.Character;

// pcs.json format from Sunnie Scan: https://github.com/sunnie-sunday/SunnieScan
internal static class PcsFile
{
	public sealed record ImportedCharacter(PlayerLocalData Data, DateTime TimeSeenUtc);

	private static JsonSchema? cachedSchema;

	public static IReadOnlyList<ImportedCharacter> Load(string path)
	{
		Stream stream;
		try
		{
			stream = File.OpenRead(path);
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			throw new PcsFileException($"Could not read \"{path}\": {ex.Message}");
		}

		using (stream)
		using (var document = ParseJson(stream))
		{
			ValidateAgainstSchema(document);

			List<RawRow>? rows;
			try
			{
				rows = document.RootElement.Deserialize<List<RawRow>>();
			}
			catch (JsonException ex)
			{
				throw new PcsFileException($"Could not read the characters: {ex.Message}");
			}

			if (rows == null)
			{
				throw new PcsFileException("The file did not contain a JSON array of characters.");
			}

			var loadedUtc = DateTime.UtcNow;
			return rows.Select(row => ToImportedCharacter(row, loadedUtc)).ToArray();
		}
	}

	private static JsonDocument ParseJson(Stream stream)
	{
		try
		{
			return JsonDocument.Parse(stream);
		}
		catch (JsonException ex)
		{
			throw new PcsFileException($"Not valid JSON: {ex.Message}");
		}
	}

	private static void ValidateAgainstSchema(JsonDocument document)
	{
		var results = GetSchema().Evaluate(
			document.RootElement,
			new EvaluationOptions { OutputFormat = OutputFormat.List, RequireFormatValidation = true });
		if (!results.IsValid)
		{
			throw new PcsFileException(BuildErrorMessage(results));
		}
	}

	private static string BuildErrorMessage(EvaluationResults results)
	{
		var messages = new List<string>();
		CollectErrors(results, messages);
		return messages.Count == 0
			? "The file does not match pcs.schema.json."
			: string.Join(" ", messages.Distinct().Take(5));
	}

	private static void CollectErrors(EvaluationResults results, List<string> messages)
	{
		if (results.Errors != null)
		{
			messages.AddRange(results.Errors.Values);
		}

		foreach (var detail in results.Details ?? [])
		{
			CollectErrors(detail, messages);
		}
	}

	private static JsonSchema GetSchema() => cachedSchema ??= LoadSchemaFromDisk();

	private static JsonSchema LoadSchemaFromDisk()
	{
		var schemaPath = Path.Combine(
			Plugin.PluginInterface.AssemblyLocation.DirectoryName!, "pcs.schema.json");
		return JsonSchema.FromText(File.ReadAllText(schemaPath));
	}

	private static ImportedCharacter ToImportedCharacter(RawRow row, DateTime loadedUtc)
	{
		var customize = string.IsNullOrEmpty(row.Customize) ? null : row.Customize;
		if (customize != null && !CustomizeEncoding.IsValid(customize))
		{
			throw new PcsFileException(
				$"{row.Name} ({row.ContentId}) has a Customize that isn't valid base64 appearance data.");
		}

		var timeSeenUtc = row.TimeSeenUtc.UtcDateTime;
		return new ImportedCharacter(
			new PlayerLocalData(
				row.Name,
				row.HomeWorldId,
				row.ContentId,
				row.JobId,
				row.Level,
				string.IsNullOrEmpty(row.FCTag) ? null : row.FCTag,
				row.TitleId,
				row.TerritoryId,
				row.CurrentWorldId,
				customize),
			timeSeenUtc > loadedUtc ? loadedUtc : timeSeenUtc);
	}

	private sealed record RawRow(
		ulong ContentId,
		string Name,
		uint HomeWorldId,
		uint CurrentWorldId,
		uint TerritoryId,
		uint JobId,
		int Level,
		string FCTag,
		string? Customize,
		DateTimeOffset TimeSeenUtc,
		uint TitleId);
}

internal sealed class PcsFileException(string message) : Exception(message);

public sealed partial class CharacterDirectory
{
	public void PrioritizeForLookup(IReadOnlyList<ulong> contentIds, DateTime dueAtUtc)
	{
		if (contentIds.Count == 0)
		{
			return;
		}

		this.Write(() => this.connection.RunInTransaction(() =>
		{
			foreach (var contentId in contentIds)
			{
				var row = this.connection.Find<KnownCharacterRow>((long)contentId);
				if (row?.LookupState is not ((int)NearbyLookupState.Pending
					or (int)NearbyLookupState.NotFound
					or (int)NearbyLookupState.AccessRestricted
					or (int)NearbyLookupState.Error))
				{
					continue;
				}

				row.LookupState = (int)NearbyLookupState.Pending;
				row.DueAt = UtcTimestamp.ToStored(dueAtUtc);
				this.connection.Update(row);
			}
		}));
	}

	public void LowerFirstSeen(IReadOnlyList<(ulong ContentId, DateTime SeenUtc)> sightings)
	{
		if (sightings.Count == 0)
		{
			return;
		}

		this.Write(() => this.connection.RunInTransaction(() =>
		{
			foreach (var group in sightings.GroupBy(sighting => sighting.ContentId))
			{
				var row = this.connection.Find<KnownCharacterRow>((long)group.Key);
				var firstSeenAt = UtcTimestamp.ToStored(group.Min(sighting => sighting.SeenUtc));
				if (row != null && firstSeenAt < row.FirstSeenAt)
				{
					row.FirstSeenAt = firstSeenAt;
					this.connection.Update(row);
				}
			}
		}));
	}
}

public sealed partial class NearbyCharactersService
{
	internal IReadOnlyList<NearbyMemberViewModel> ImportSnapshots(
		IReadOnlyList<PcsFile.ImportedCharacter> imported)
	{
		if (imported.Count == 0)
		{
			return this.currentlyNearby;
		}

		var importUtc = DateTime.UtcNow;
		var newer = imported
			.GroupBy(item => item.Data.ContentId)
			.Select(group => group.MaxBy(item => item.TimeSeenUtc)!)
			.Where(item => this.characterDirectory.TryGetByContentId(item.Data.ContentId) is not
				{ } known || known.LastSeenUtc < item.TimeSeenUtc)
			.ToHashSet();
		var rows = newer.Select(item =>
		{
			this.RecordRenameIfChanged(item.Data);
			return (item.Data, item.TimeSeenUtc,
				GameDataResolver.IsFreeCompanyTagShown(this.dataManager, item.Data));
		}).ToArray();

		this.characterDirectory.UpsertSnapshots(rows);

		foreach (var item in newer)
		{
			this.HandleNameReuseIfDetected(item.Data, item.TimeSeenUtc);
		}

		var older = imported.Where(item => !newer.Contains(item)).ToArray();
		this.characterDirectory.LowerFirstSeen(
			older.Select(item => (item.Data.ContentId, item.TimeSeenUtc)).ToArray());
		foreach (var item in older)
		{
			this.RecordPastName(item);
		}

		this.characterDirectory.PromoteMatureConflictHolds(importUtc);

		var contentIds = imported.Select(item => item.Data.ContentId).ToArray();
		this.characterDirectory.PrioritizeForLookup(contentIds, importUtc);

		var importedKnown = contentIds
			.Distinct()
			.Select(contentId => this.characterDirectory.TryGetByContentId(contentId))
			.OfType<KnownCharacter>()
			.ToArray();
		var history = NameHistoryLookup.Load(
			this.characterDirectory, this.lodestoneCache, this.dataManager,
			importedKnown.Select(known => known.Data.ContentId),
			importedKnown.Select(known => known.LodestoneId).OfType<ulong>());
		var importedViewModels = new List<NearbyMemberViewModel>(importedKnown.Length);
		foreach (var known in importedKnown)
		{
			importedViewModels.Add(this.BuildViewModel(known, history));
		}

		this.lastQueueRebuildUtc = DateTime.MinValue;
		this.RebuildQueueSnapshot();

		if (this.configuration.NearbySearchMode == QueueMode.Auto)
		{
			this.RunSearchOnce();
		}

		var importedIds = new HashSet<ulong>(contentIds);
		return this.currentlyNearby
			.Where(vm => !importedIds.Contains(vm.KnownCharacter.Data.ContentId))
			.Concat(importedViewModels)
			.ToArray();
	}

	private void RecordPastName(PcsFile.ImportedCharacter item)
	{
		if (this.characterDirectory.TryGetByContentId(item.Data.ContentId) is not { } known ||
			(known.Data.Name == item.Data.Name && known.Data.HomeWorldId == item.Data.HomeWorldId))
		{
			return;
		}

		this.characterDirectory.RecordPastName(
			item.Data.ContentId, item.Data.Name,
			GameDataResolver.ResolveWorldName(this.dataManager, item.Data.HomeWorldId),
			item.TimeSeenUtc);
	}
}
