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
using AcousticKitty.Lodestone;
using SQLite;

namespace AcousticKitty.Migrations;

internal static class Release_000303
{
	private const string LegacyEchoStoreFileName = "verification-queue.db3";

	private static readonly string[] SqliteSidecarSuffixes = ["", "-wal", "-shm", "-journal"];

	#region character-cache.db3

	public static string? CharacterCache(SQLiteConnection connection)
	{
		var hasHistory = MigrationRunner.RebuildTable(
			connection,
			"NameHistory",
			"CREATE TABLE \"NameHistory\" (" +
			"\"Id\" integer primary key autoincrement not null, \"ContentId\" integer, " +
			"\"Name\" varchar, \"HomeWorldName\" varchar, \"SeenUntil\" integer)",
			oldTable => connection.Execute(
				"INSERT INTO NameHistory (Id, ContentId, Name, HomeWorldName, SeenUntil) " +
				"SELECT Id, ContentId, Name, HomeWorldName, " +
				$"{MigrationRunner.UnixMillisecondsFromText("SeenUntilUtc")} FROM {oldTable}"));

		MigrationRunner.RebuildTable(
			connection,
			"KnownCharacters",
			"CREATE TABLE \"KnownCharacters\" (" +
			"\"ContentId\" integer primary key not null, \"Name\" varchar collate NOCASE, " +
			"\"HomeWorldId\" integer, \"CurrentWorldId\" integer, \"JobId\" integer, " +
			"\"Level\" integer, \"FreeCompanyTag\" varchar, \"TitleId\" integer, " +
			"\"TerritoryId\" integer, \"Customize\" blob, \"LastSeenAt\" integer, " +
			"\"FirstSeenAt\" integer, \"LodestoneId\" integer, \"LookupState\" integer, " +
			"\"LookupErrorMessage\" varchar, \"DueAt\" integer, \"OverrideLodestoneId\" integer, " +
			"\"ConsecutiveFailureCount\" integer)",
			oldTable => Release_000303.CopyKnownCharacters(connection, oldTable, hasHistory));
		return null;
	}

	private static void CopyKnownCharacters(
		SQLiteConnection connection, string oldTable, bool hasHistory)
	{
		var lastSeenAt = MigrationRunner.UnixMillisecondsFromText("LastSeenUtc");
		connection.Execute(
			"INSERT INTO KnownCharacters (ContentId, Name, HomeWorldId, CurrentWorldId, JobId, " +
			"Level, FreeCompanyTag, TitleId, TerritoryId, LastSeenAt, FirstSeenAt, LodestoneId, " +
			"LookupState, LookupErrorMessage, DueAt, OverrideLodestoneId, " +
			"ConsecutiveFailureCount) " +
			"SELECT ContentId, Name, HomeWorldId, CurrentWorldId, JobId, Level, FreeCompanyTag, " +
			$"TitleId, TerritoryId, {lastSeenAt}, {lastSeenAt}, LodestoneId, LookupState, " +
			$"LookupErrorMessage, {MigrationRunner.UnixMillisecondsFromText("PriorityAtUtc")}, " +
			$"OverrideLodestoneId, ConsecutiveFailureCount FROM {oldTable}");

		var oldColumns =
			connection.GetTableInfo(oldTable).Select(column => column.Name).ToHashSet();
		var customize = oldColumns.Contains("Customize") ? "Customize" : "NULL";
		var gender = oldColumns.Contains("Gender") ? "Gender" : "NULL";
		var legacyRows = connection.Query<LegacyCustomizeRow>(
			$"SELECT ContentId, {customize} AS Customize, {gender} AS Gender FROM {oldTable} " +
			$"WHERE {customize} IS NOT NULL OR {gender} IS NOT NULL");
		foreach (var legacy in legacyRows)
		{
			if ((CustomizeEncoding.ToStored(legacy.Customize) ??
				CustomizeEncoding.BlankWithGender(legacy.Gender)) is { } bytes)
			{
				connection.Execute(
					"UPDATE KnownCharacters SET Customize = ? WHERE ContentId = ?",
					bytes, legacy.ContentId);
			}
		}

		if (hasHistory)
		{
			connection.Execute(
				"UPDATE KnownCharacters SET FirstSeenAt = history.SeenUntil " +
				"FROM (SELECT ContentId, MIN(SeenUntil) AS SeenUntil FROM NameHistory " +
				"GROUP BY ContentId) AS history " +
				"WHERE history.ContentId = KnownCharacters.ContentId " +
				"AND history.SeenUntil < KnownCharacters.FirstSeenAt");
		}
	}

	#endregion

	#region lodestone-cache.db3

	public static string LodestoneCache(SQLiteConnection connection)
	{
		connection.Execute(
			"CREATE TABLE \"FreeCompanies\" (" +
			"\"FreeCompanyId\" integer primary key not null, \"Name\" varchar)");
		connection.Execute(
			"CREATE TABLE \"FreeCompanyTags\" (" +
			"\"Id\" integer primary key autoincrement not null, \"Tag\" varchar, " +
			"\"WorldId\" integer, \"FreeCompanyId\" integer, \"LastSeenAt\" integer)");
		connection.Execute(
			"CREATE TABLE \"LodestoneNames\" (" +
			"\"LodestoneId\" integer not null, \"Name\" varchar collate NOCASE not null, " +
			"\"HomeWorldId\" integer not null, \"SeenUntil\" integer not null, " +
			"primary key (\"LodestoneId\", \"Name\", \"HomeWorldId\")) WITHOUT ROWID");
		const string createCharacters =
			"CREATE TABLE \"ResolvedCharacters\" (" +
			"\"LodestoneId\" integer primary key not null, \"Name\" varchar collate NOCASE, " +
			"\"HomeWorldId\" integer, \"ResolvedAt\" integer, \"ProfileFetchedAt\" integer, " +
			"\"AvatarUrlHash\" blob, \"FcN\" integer)";

		var freeCompanyNames = new Dictionary<long, (long SeenAt, string Name)>();
		var hasProfiles = connection.GetTableInfo("CachedProfiles").Count > 0;
		if (!MigrationRunner.RebuildTable(
			connection, "ResolvedCharacters", createCharacters,
			oldTable => Release_000303.MergeCharacters(
				connection, oldTable, hasProfiles, freeCompanyNames)))
		{
			connection.Execute(createCharacters);
		}

		if (hasProfiles)
		{
			connection.Execute("DROP TABLE CachedProfiles");
		}

		foreach (var (freeCompanyId, (_, name)) in freeCompanyNames)
		{
			connection.Execute(
				"INSERT INTO FreeCompanies (FreeCompanyId, Name) VALUES (?, ?)",
				freeCompanyId, name);
		}

		var characters = connection.ExecuteScalar<int>("SELECT COUNT(*) FROM ResolvedCharacters");
		var names = connection.ExecuteScalar<int>("SELECT COUNT(*) FROM LodestoneNames");
		return $"{characters} character(s), {names} old name(s), " +
			$"{freeCompanyNames.Count} free compan(ies)";
	}

	private static void MergeCharacters(
		SQLiteConnection connection, string oldTable, bool hasProfiles,
		Dictionary<long, (long SeenAt, string Name)> freeCompanyNames)
	{
		var columns = connection.GetTableInfo(oldTable).Select(column => column.Name).ToHashSet();
		string Column(string name) => columns.Contains(name) ? name : "NULL";
		var sql =
			"SELECT 0 AS IsProfile, LodestoneId, Name, HomeWorldId, " +
			$"{MigrationRunner.UnixMillisecondsFromText("ResolvedAtUtc")} AS WrittenAt, " +
			$"AvatarUrlHash, {Column("FreeCompanyId")} AS FreeCompanyId, " +
			$"{Column("FreeCompanyName")} AS FreeCompanyName, NULL AS ProfileJson FROM {oldTable}";
		if (hasProfiles)
		{
			sql +=
				" UNION ALL SELECT 1, json_extract(ProfileJson, '$.LodestoneId'), " +
				"json_extract(ProfileJson, '$.Name'), " +
				"json_extract(ProfileJson, '$.HomeWorldId'), " +
				$"{MigrationRunner.UnixMillisecondsFromText("FetchedAtUtc")}, " +
				"json_extract(ProfileJson, '$.AvatarUrlHash'), NULL, NULL, ProfileJson " +
				"FROM CachedProfiles WHERE json_valid(ProfileJson)";
		}

		var group = new List<LegacyCharacterSource>();
		foreach (var source in connection.DeferredQuery<LegacyCharacterSource>(
			sql + " ORDER BY LodestoneId"))
		{
			if (source.IsProfile == 1)
			{
				Release_000303.ReadProfile(source);
			}

			var seenAt = source.WrittenAt ?? long.MinValue;
			if (source.FreeCompanyId is { } freeCompanyId &&
				!string.IsNullOrEmpty(source.FreeCompanyName) &&
				(!freeCompanyNames.TryGetValue(freeCompanyId, out var known) ||
					known.SeenAt <= seenAt))
			{
				freeCompanyNames[freeCompanyId] = (seenAt, source.FreeCompanyName);
			}

			if (source.LodestoneId == null || string.IsNullOrEmpty(source.Name) ||
				source.HomeWorldId == null)
			{
				continue;
			}

			if (group.Count > 0 && group[0].LodestoneId != source.LodestoneId)
			{
				Release_000303.MergeCharacter(connection, group);
				group.Clear();
			}

			group.Add(source);
		}

		if (group.Count > 0)
		{
			Release_000303.MergeCharacter(connection, group);
		}
	}

	private static void MergeCharacter(
		SQLiteConnection connection, List<LegacyCharacterSource> group)
	{
		var ordered = group
			.OrderByDescending(source => source.WrittenAt ?? long.MinValue)
			.ThenByDescending(source => source.IsProfile)
			.ToArray();
		var winner = ordered[0];
		var homeWorldId = winner.HomeWorldId!.Value;
		var avatarUrlHash = ordered
			.Where(source => source.HomeWorldId == homeWorldId)
			.Select(source => AvatarHashes.ToStored(source.AvatarUrlHash))
			.FirstOrDefault(hash => hash != null);
		var freeCompanySource = ordered.FirstOrDefault(source => !source.IsPrivate);
		long? freeCompanyN =
			freeCompanySource is { FreeCompanyId: { } freeCompanyId } &&
			freeCompanySource.HomeWorldId == homeWorldId &&
			FreeCompanyIds.TrySplit((ulong)freeCompanyId, (uint)homeWorldId, out var n)
				? n
				: null;

		var profiles = group.Where(source => source.IsProfile == 1).ToArray();
		connection.Execute(
			"INSERT INTO ResolvedCharacters (LodestoneId, Name, HomeWorldId, ResolvedAt, " +
			"ProfileFetchedAt, AvatarUrlHash, FcN) VALUES (?, ?, ?, ?, ?, ?, ?)",
			winner.LodestoneId, winner.Name, homeWorldId, winner.WrittenAt ?? 0,
			profiles.Length > 0 ? profiles.Max(source => source.WrittenAt) : null,
			avatarUrlHash, freeCompanyN);

		foreach (var pair in group
			.Where(source => source.HomeWorldId != homeWorldId ||
				!string.Equals(source.Name, winner.Name, StringComparison.OrdinalIgnoreCase))
			.GroupBy(source => (source.Name!.ToUpperInvariant(), source.HomeWorldId)))
		{
			var newest = pair.MaxBy(source => source.WrittenAt ?? long.MinValue)!;
			connection.Execute(
				"INSERT INTO LodestoneNames (LodestoneId, Name, HomeWorldId, SeenUntil) " +
				"VALUES (?, ?, ?, ?)",
				winner.LodestoneId, newest.Name, newest.HomeWorldId, newest.WrittenAt ?? 0);
		}
	}

	private static void ReadProfile(LegacyCharacterSource source)
	{
		try
		{
			using var document = JsonDocument.Parse(source.ProfileJson ?? "null");
			var root = document.RootElement;
			if (root.ValueKind != JsonValueKind.Object)
			{
				return;
			}

			source.IsPrivate = root.TryGetProperty("IsPartiallyPrivate", out var isPrivate) &&
				isPrivate.ValueKind == JsonValueKind.True;
			if (root.TryGetProperty("FreeCompanyId", out var id) &&
				id.ValueKind == JsonValueKind.Number && id.TryGetUInt64(out var freeCompanyId))
			{
				source.FreeCompanyId = (long)freeCompanyId;
				source.FreeCompanyName =
					root.TryGetProperty("FreeCompanyName", out var name) &&
					name.ValueKind == JsonValueKind.String
						? name.GetString()
						: null;
			}
		}
		catch (JsonException)
		{
		}
	}

	#endregion

	#region Configuration

	public static string Configuration(ConfigurationTarget target) =>
		$"{Release_000303.DeleteLegacyEchoStore(target)}, " +
		Release_000303.SeedFreeCompanyTags(target);

	private static string DeleteLegacyEchoStore(ConfigurationTarget target)
	{
		var deleted = 0;
		foreach (var suffix in SqliteSidecarSuffixes)
		{
			var path = Path.Combine(target.PluginConfigDirectory, LegacyEchoStoreFileName + suffix);
			try
			{
				if (File.Exists(path))
				{
					File.Delete(path);
					deleted++;
				}
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
			{
				target.Log.Warning($"Configuration: couldn't delete '{path}': {ex.Message}");
			}
		}

		return $"{deleted} {LegacyEchoStoreFileName} file(s) deleted";
	}

	private static string SeedFreeCompanyTags(ConfigurationTarget target)
	{
		var tagged = target.CharacterDirectory.GetAllWithFreeCompanyTag();
		var resolvedById = target.LodestoneCache
			.GetResolvedForLodestoneIds(tagged.Select(known => known.LodestoneId).OfType<ulong>())
			.ToDictionary(entry => entry.LodestoneId);

		var sightings = new List<FreeCompanyTagSighting>();
		foreach (var known in tagged)
		{
			if (known.LodestoneId is { } lodestoneId &&
				resolvedById.TryGetValue(lodestoneId, out var resolved) &&
				FreeCompanyTagSighting.From(
					known, resolved.FreeCompanyId, target.DataManager) is { } sighting)
			{
				sightings.Add(sighting);
			}
		}

		var learned =
			target.LodestoneCache.FreeCompanies.RecordTags(sightings).Count(isNew => isNew);
		return $"{learned} tag(s) learned from {tagged.Count} tagged character(s)";
	}

	#endregion

	private sealed class LegacyCustomizeRow
	{
		public long ContentId { get; set; }
		public string? Customize { get; set; }
		public string? Gender { get; set; }
	}

	private sealed class LegacyCharacterSource
	{
		public int IsProfile { get; set; }
		public long? LodestoneId { get; set; }
		public string? Name { get; set; }
		public long? HomeWorldId { get; set; }
		public long? WrittenAt { get; set; }
		public string? AvatarUrlHash { get; set; }
		public long? FreeCompanyId { get; set; }
		public string? FreeCompanyName { get; set; }
		public string? ProfileJson { get; set; }
		public bool IsPrivate { get; set; }
	}
}
