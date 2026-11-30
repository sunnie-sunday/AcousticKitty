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
using Dalamud.Plugin.Services;
using SQLite;

namespace AcousticKitty.Common;

internal sealed record StoreMigrationStep(string Description, Action<SQLiteConnection> Apply);

internal static class Migrations
{
	public const int ConfigurationVersion = 3;

	private const string LegacyEchoStoreFileName = "verification-queue.db3";

	public static readonly StoreMigrationStep[] CharacterCacheSteps =
	[
		new("compact rows and FirstSeenAt", Migrations.CompactCharacterCache),
	];

	public static readonly StoreMigrationStep[] LodestoneCacheSteps = [];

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
			try
			{
				connection.RunInTransaction(() =>
				{
					step.Apply(connection);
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
				$"in {stopwatch.ElapsedMilliseconds} ms.");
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

	#region Configuration

	public static void RunConfiguration(
		Configuration configuration, string pluginConfigDirectory, IPluginLog log)
	{
		if (configuration.Version >= Migrations.ConfigurationVersion)
		{
			return;
		}

		if (configuration.Version < 3)
		{
			Migrations.DeleteLegacyEchoStore(pluginConfigDirectory, log);
		}

		configuration.Version = Migrations.ConfigurationVersion;
		configuration.Save();
	}

	private static void DeleteLegacyEchoStore(string pluginConfigDirectory, IPluginLog log)
	{
		log.Information($"Migration v3: deleting the legacy {LegacyEchoStoreFileName}.");
		foreach (var suffix in SqliteSidecarSuffixes)
		{
			var path = Path.Combine(pluginConfigDirectory, LegacyEchoStoreFileName + suffix);
			try
			{
				File.Delete(path);
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
			{
				log.Warning($"Migration v3: couldn't delete '{path}': {ex.Message}");
			}
		}
	}

	#endregion
}
