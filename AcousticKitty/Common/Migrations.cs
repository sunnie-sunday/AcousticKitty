// SPDX-License-Identifier: GPL-3.0-or-later
// SPDX-FileCopyrightText: 2026 https://echo-unvaulted.net
// SPDX-FileType: SOURCE
// SPDX-FileContributor: Contributions by /xivg/

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using AcousticKitty.Character;
using AcousticKitty.Lodestone;
using Dalamud.Plugin.Services;
using SQLite;

namespace AcousticKitty.Common;

internal sealed record StoreMigrationStep(
	string Description, Func<SQLiteConnection, string?> Apply);

internal static class Migrations
{
	private const string LegacyEchoStoreFileName = "verification-queue.db3";

	public static readonly StoreMigrationStep[] CharacterCacheSteps =
	[
		new("compact rows and FirstSeenAt", connection =>
		{
			Migrations.CompactCharacterCache(connection);
			return null;
		}),
	];

	public static readonly StoreMigrationStep[] LodestoneCacheSteps =
	[
		new("free company tables", connection =>
		{
			Migrations.CreateFreeCompanyTables(connection);
			return null;
		}),
		new("characters by Lodestone ID", Migrations.KeyResolvedCharactersById),
	];

	private static readonly string[] SqliteSidecarSuffixes = ["", "-wal", "-shm", "-journal"];

	#region Store files

	public static SQLiteConnection OpenStore(
		string databasePath, IReadOnlyList<StoreMigrationStep> steps, IPluginLog log)
	{
		var connection = new SQLiteConnection(databasePath);
		try
		{
			Migrations.MigrateStore(connection, Path.GetFileName(databasePath), steps, log);
			return connection;
		}
		catch
		{
			connection.Dispose();
			throw;
		}
	}

	private static void MigrateStore(
		SQLiteConnection connection, string fileName, IReadOnlyList<StoreMigrationStep> steps,
		IPluginLog log)
	{
		var latestVersion = steps.Count;
		var version = connection.ExecuteScalar<int>("PRAGMA user_version");
		if (version > latestVersion)
		{
			var message =
				$"{fileName} is at version {version}, newer than this build's {latestVersion}.";
			log.Error(message);
			throw new InvalidOperationException(message);
		}

		if (version == latestVersion)
		{
			return;
		}

		if (version == 0 && connection.ExecuteScalar<int>(
			"SELECT COUNT(*) FROM sqlite_master WHERE type = 'table'") == 0)
		{
			Migrations.SetStoreVersion(connection, latestVersion);
			return;
		}

		for (var targetVersion = version + 1; targetVersion <= latestVersion; targetVersion++)
		{
			var step = steps[targetVersion - 1];
			var stepVersion = targetVersion;
			var stopwatch = Stopwatch.StartNew();
			string? detail = null;
			try
			{
				connection.RunInTransaction(() =>
				{
					detail = step.Apply(connection);
					Migrations.SetStoreVersion(connection, stepVersion);
				});
			}
			catch (Exception ex)
			{
				log.Error(ex,
					$"{fileName}: migration to version {stepVersion} ({step.Description}) failed " +
					$"and was rolled back. The file stays at version {stepVersion - 1}.");
				throw;
			}

			log.Information(
				$"{fileName}: migrated to version {stepVersion} ({step.Description}) " +
				$"in {stopwatch.ElapsedMilliseconds} ms" + (detail == null ? "." : $": {detail}."));
		}
	}

	private static void SetStoreVersion(SQLiteConnection connection, int version) =>
		connection.Execute(
			"PRAGMA user_version = " + version.ToString(CultureInfo.InvariantCulture));

	private static bool RebuildTable(
		SQLiteConnection connection, string table, string createSql, Action<string> copyRows)
	{
		if (connection.GetTableInfo(table).Count == 0)
		{
			return false;
		}

		var oldTable = table + "_Old";
		connection.Execute($"ALTER TABLE \"{table}\" RENAME TO \"{oldTable}\"");
		var indexes = connection.QueryScalars<string>(
			"SELECT name FROM sqlite_master " +
			"WHERE type = 'index' AND tbl_name = ? AND sql IS NOT NULL",
			oldTable);
		foreach (var index in indexes)
		{
			connection.Execute($"DROP INDEX \"{index}\"");
		}

		connection.Execute(createSql);
		copyRows(oldTable);
		connection.Execute($"DROP TABLE \"{oldTable}\"");
		return true;
	}

	private static string UnixMillisecondsFromText(string column) =>
		$"CAST(round(unixepoch({column}, 'subsec') * 1000) AS INTEGER)";

	#endregion

	#region character-cache.db3

	private static void CompactCharacterCache(SQLiteConnection connection)
	{
		var hasHistory = Migrations.RebuildTable(
			connection,
			"NameHistory",
			"CREATE TABLE \"NameHistory\" (" +
			"\"Id\" integer primary key autoincrement not null, \"ContentId\" integer, " +
			"\"Name\" varchar, \"HomeWorldName\" varchar, \"SeenUntil\" integer)",
			oldTable => connection.Execute(
				"INSERT INTO NameHistory (Id, ContentId, Name, HomeWorldName, SeenUntil) " +
				"SELECT Id, ContentId, Name, HomeWorldName, " +
				$"{Migrations.UnixMillisecondsFromText("SeenUntilUtc")} FROM {oldTable}"));

		Migrations.RebuildTable(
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
			oldTable => Migrations.CopyKnownCharacters(connection, oldTable, hasHistory));
	}

	private static void CopyKnownCharacters(
		SQLiteConnection connection, string oldTable, bool hasHistory)
	{
		var lastSeenAt = Migrations.UnixMillisecondsFromText("LastSeenUtc");
		connection.Execute(
			"INSERT INTO KnownCharacters (ContentId, Name, HomeWorldId, CurrentWorldId, JobId, " +
			"Level, FreeCompanyTag, TitleId, TerritoryId, LastSeenAt, FirstSeenAt, LodestoneId, " +
			"LookupState, LookupErrorMessage, DueAt, OverrideLodestoneId, " +
			"ConsecutiveFailureCount) " +
			"SELECT ContentId, Name, HomeWorldId, CurrentWorldId, JobId, Level, FreeCompanyTag, " +
			$"TitleId, TerritoryId, {lastSeenAt}, {lastSeenAt}, LodestoneId, LookupState, " +
			$"LookupErrorMessage, {Migrations.UnixMillisecondsFromText("PriorityAtUtc")}, " +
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

	private sealed class LegacyCustomizeRow
	{
		public long ContentId { get; set; }
		public string? Customize { get; set; }
		public string? Gender { get; set; }
	}

	#endregion

	#region lodestone-cache.db3

	private static void CreateFreeCompanyTables(SQLiteConnection connection)
	{
		connection.Execute(
			"CREATE TABLE \"FreeCompanies\" (" +
			"\"FreeCompanyId\" integer primary key not null, \"Name\" varchar)");
		connection.Execute(
			"CREATE TABLE \"FreeCompanyTags\" (" +
			"\"Id\" integer primary key autoincrement not null, \"Tag\" varchar, " +
			"\"WorldId\" integer, \"FreeCompanyId\" integer, \"LastSeenAt\" integer)");

		var newest = new Dictionary<long, (DateTime SeenUtc, string Name)>();
		void Offer(long freeCompanyId, string? name, string? seenUtcText)
		{
			var seenUtc = DateTimeOffset.TryParse(
				seenUtcText, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind,
				out var parsed)
				? parsed.UtcDateTime
				: DateTime.MinValue;
			if (!string.IsNullOrEmpty(name) &&
				(!newest.TryGetValue(freeCompanyId, out var current) || current.SeenUtc <= seenUtc))
			{
				newest[freeCompanyId] = (seenUtc, name);
			}
		}

		var resolvedColumns = connection.GetTableInfo("ResolvedCharacters")
			.Select(column => column.Name).ToHashSet();
		if (resolvedColumns.IsSupersetOf(["FreeCompanyId", "FreeCompanyName", "ResolvedAtUtc"]))
		{
			foreach (var row in connection.Query<LegacyResolvedFreeCompany>(
				"SELECT FreeCompanyId, FreeCompanyName, ResolvedAtUtc FROM ResolvedCharacters " +
				"WHERE FreeCompanyId IS NOT NULL"))
			{
				Offer(row.FreeCompanyId, row.FreeCompanyName, row.ResolvedAtUtc);
			}
		}

		if (connection.GetTableInfo("CachedProfiles").Count > 0)
		{
			foreach (var row in connection.Query<LegacyCachedProfile>(
				"SELECT ProfileJson, FetchedAtUtc FROM CachedProfiles"))
			{
				if (Migrations.ReadProfileFreeCompany(row.ProfileJson) is { } freeCompany)
				{
					Offer((long)freeCompany.Id, freeCompany.Name, row.FetchedAtUtc);
				}
			}
		}

		foreach (var (freeCompanyId, (_, name)) in newest)
		{
			connection.Execute(
				"INSERT INTO FreeCompanies (FreeCompanyId, Name) VALUES (?, ?)",
				freeCompanyId, name);
		}
	}

	private static (ulong Id, string? Name)? ReadProfileFreeCompany(string? profileJson)
	{
		try
		{
			using var document = JsonDocument.Parse(profileJson ?? "null");
			return document.RootElement.ValueKind == JsonValueKind.Object &&
				document.RootElement.TryGetProperty("FreeCompanyId", out var id) &&
				id.ValueKind == JsonValueKind.Number && id.TryGetUInt64(out var freeCompanyId)
					? (freeCompanyId,
						document.RootElement.TryGetProperty("FreeCompanyName", out var name) &&
						name.ValueKind == JsonValueKind.String
							? name.GetString()
							: null)
					: null;
		}
		catch (JsonException)
		{
			return null;
		}
	}

	private static string KeyResolvedCharactersById(SQLiteConnection connection)
	{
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

		var counts = new CharacterMergeCounts();
		var hasProfiles = connection.GetTableInfo("CachedProfiles").Count > 0;
		if (!Migrations.RebuildTable(
			connection, "ResolvedCharacters", createCharacters,
			oldTable => Migrations.MergeCharacters(connection, oldTable, hasProfiles, counts)))
		{
			connection.Execute(createCharacters);
		}

		if (hasProfiles)
		{
			connection.Execute("DROP TABLE CachedProfiles");
		}

		return counts.ToString();
	}

	private static void MergeCharacters(
		SQLiteConnection connection, string oldTable, bool hasProfiles, CharacterMergeCounts counts)
	{
		var columns = connection.GetTableInfo(oldTable).Select(column => column.Name).ToHashSet();
		var freeCompanyId = columns.Contains("FreeCompanyId") ? "FreeCompanyId" : "NULL";
		var sql =
			"SELECT 0 AS IsProfile, LodestoneId, Name, HomeWorldId, " +
			$"{Migrations.UnixMillisecondsFromText("ResolvedAtUtc")} AS WrittenAt, " +
			"AvatarUrlHash, " +
			$"{freeCompanyId} AS FreeCompanyId, NULL AS ProfileJson FROM {oldTable}";
		if (hasProfiles)
		{
			counts.Skipped = connection.ExecuteScalar<int>(
				"SELECT COUNT(*) FROM CachedProfiles WHERE NOT json_valid(ProfileJson)");
			sql +=
				" UNION ALL SELECT 1, json_extract(ProfileJson, '$.LodestoneId'), " +
				"json_extract(ProfileJson, '$.Name'), " +
				"json_extract(ProfileJson, '$.HomeWorldId'), " +
				$"{Migrations.UnixMillisecondsFromText("FetchedAtUtc")}, " +
				"json_extract(ProfileJson, '$.AvatarUrlHash'), NULL, ProfileJson " +
				"FROM CachedProfiles WHERE json_valid(ProfileJson)";
		}

		var group = new List<LegacyCharacterSource>();
		foreach (var source in connection.DeferredQuery<LegacyCharacterSource>(
			sql + " ORDER BY LodestoneId"))
		{
			if (source.LodestoneId == null || string.IsNullOrEmpty(source.Name) ||
				source.HomeWorldId == null)
			{
				counts.Skipped++;
				continue;
			}

			if (group.Count > 0 && group[0].LodestoneId != source.LodestoneId)
			{
				Migrations.MergeCharacter(connection, group, counts);
				group.Clear();
			}

			group.Add(source);
		}

		if (group.Count > 0)
		{
			Migrations.MergeCharacter(connection, group, counts);
		}
	}

	private static void MergeCharacter(
		SQLiteConnection connection, List<LegacyCharacterSource> group, CharacterMergeCounts counts)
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

		long? freeCompanyN = null;
		foreach (var source in ordered)
		{
			ulong? freeCompanyId;
			if (source.IsProfile == 1)
			{
				if (Migrations.ReadProfilePrivacy(source.ProfileJson))
				{
					continue;
				}

				freeCompanyId = Migrations.ReadProfileFreeCompany(source.ProfileJson)?.Id;
			}
			else
			{
				freeCompanyId = source.FreeCompanyId is { } stored ? (ulong)stored : null;
			}

			if (source.HomeWorldId == homeWorldId && freeCompanyId is { } id &&
				FreeCompanyIds.TrySplit(id, (uint)homeWorldId, out var n))
			{
				freeCompanyN = n;
			}

			break;
		}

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
			counts.Names++;
		}

		counts.Characters++;
		counts.Rows += group.Count - profiles.Length;
		counts.Profiles += profiles.Length;
		counts.UnreadableTimes += group.Count(source => source.WrittenAt == null);
	}

	private static bool ReadProfilePrivacy(string? profileJson)
	{
		try
		{
			using var document = JsonDocument.Parse(profileJson ?? "null");
			return document.RootElement.ValueKind == JsonValueKind.Object &&
				document.RootElement.TryGetProperty("IsPartiallyPrivate", out var isPrivate) &&
				isPrivate.ValueKind == JsonValueKind.True;
		}
		catch (JsonException)
		{
			return false;
		}
	}

	private sealed class CharacterMergeCounts
	{
		public int Characters { get; set; }
		public int Rows { get; set; }
		public int Profiles { get; set; }
		public int Names { get; set; }
		public int UnreadableTimes { get; set; }
		public int Skipped { get; set; }

		public override string ToString() =>
			$"{this.Characters} character(s) from {this.Rows} row(s) and {this.Profiles} " +
			$"profile(s), {this.Names} old name(s)" +
			(this.UnreadableTimes > 0 ? $", {this.UnreadableTimes} unreadable timestamp(s)" : "") +
			(this.Skipped > 0 ? $", {this.Skipped} unreadable source(s) skipped" : "");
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
		public string? ProfileJson { get; set; }
	}

	private sealed class LegacyResolvedFreeCompany
	{
		public long FreeCompanyId { get; set; }
		public string? FreeCompanyName { get; set; }
		public string? ResolvedAtUtc { get; set; }
	}

	private sealed class LegacyCachedProfile
	{
		public string? ProfileJson { get; set; }
		public string? FetchedAtUtc { get; set; }
	}

	#endregion

	#region Configuration

	public static void RunConfiguration(
		Configuration configuration, string pluginConfigDirectory,
		CharacterDirectory characterDirectory, LodestoneCache lodestoneCache,
		IDataManager dataManager, IPluginLog log)
	{
		(int Version, string Description, Func<string?> Apply)[] steps =
		[
			(3, "remove the legacy Echo store",
				() => Migrations.DeleteLegacyEchoStore(pluginConfigDirectory, log)),
			(4, "free company tags",
				() => Migrations.SeedFreeCompanyTags(
					characterDirectory, lodestoneCache, dataManager)),
		];

		foreach (var step in steps.Where(step => step.Version > configuration.Version))
		{
			var stopwatch = Stopwatch.StartNew();
			string? detail;
			try
			{
				detail = step.Apply();
			}
			catch (Exception ex)
			{
				log.Error(ex,
					$"Configuration: migration to version {step.Version} ({step.Description}) " +
					$"failed. The configuration stays at version {configuration.Version}.");
				throw;
			}

			configuration.Version = step.Version;
			configuration.Save();
			log.Information(
				$"Configuration: migrated to version {step.Version} ({step.Description}) in " +
				$"{stopwatch.ElapsedMilliseconds} ms" +
				(detail == null ? "." : $": {detail}."));
		}
	}

	private static string DeleteLegacyEchoStore(string pluginConfigDirectory, IPluginLog log)
	{
		var deleted = 0;
		foreach (var suffix in SqliteSidecarSuffixes)
		{
			var path = Path.Combine(pluginConfigDirectory, LegacyEchoStoreFileName + suffix);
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
				log.Warning($"Configuration: couldn't delete '{path}': {ex.Message}");
			}
		}

		return $"{deleted} {LegacyEchoStoreFileName} file(s) deleted";
	}

	private static string SeedFreeCompanyTags(
		CharacterDirectory characterDirectory, LodestoneCache lodestoneCache,
		IDataManager dataManager)
	{
		var tagged = characterDirectory.GetAllWithFreeCompanyTag();
		var resolvedById = lodestoneCache
			.GetResolvedForLodestoneIds(tagged.Select(known => known.LodestoneId).OfType<ulong>())
			.ToDictionary(entry => entry.LodestoneId);

		var sightings = new List<FreeCompanyTagSighting>();
		foreach (var known in tagged)
		{
			if (known.LodestoneId is { } lodestoneId &&
				resolvedById.TryGetValue(lodestoneId, out var resolved) &&
				FreeCompanyTagSighting.From(
					known, resolved.FreeCompanyId, dataManager) is { } sighting)
			{
				sightings.Add(sighting);
			}
		}

		var learned = lodestoneCache.FreeCompanies.RecordTags(sightings).Count(isNew => isNew);
		return $"{learned} tag(s) learned from {tagged.Count} tagged character(s)";
	}

	#endregion
}
