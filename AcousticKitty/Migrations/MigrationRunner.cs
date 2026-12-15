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
using AcousticKitty.Character;
using AcousticKitty.Lodestone;
using Dalamud.Plugin.Services;
using SQLite;

namespace AcousticKitty.Migrations;

internal sealed record Migration<TTarget>(
	string Release, string Description, Func<TTarget, string?> Apply)
{
	public int Version { get; } = MigrationRunner.Encode(Release);
}

internal sealed record ConfigurationTarget(
	Configuration Configuration, string PluginConfigDirectory,
	CharacterDirectory CharacterDirectory, LodestoneCache LodestoneCache,
	IDataManager DataManager, IPluginLog Log);

internal static class MigrationRunner
{
	public static readonly Migration<SQLiteConnection>[] CharacterCacheMigrations =
	[
		new("0.3.3", "compact rows and FirstSeenAt", Release_000303.CharacterCache),
	];

	public static readonly Migration<SQLiteConnection>[] LodestoneCacheMigrations =
	[
		new("0.3.3", "free companies and characters by Lodestone ID",
			Release_000303.LodestoneCache),
		new("0.3.4", "pinned profile snapshots dropped", Release_000304.LodestoneCache),
	];

	private static readonly Migration<ConfigurationTarget>[] ConfigurationMigrations =
	[
		new("0.3.3", "legacy Echo store and free company tags", Release_000303.Configuration),
		new(
			"0.3.4", "avatar world probes for known transfers, queues in Auto",
			Release_000304.Configuration),
	];

	public static SQLiteConnection OpenStore(
		string databasePath, IReadOnlyList<Migration<SQLiteConnection>> migrations,
		IPluginLog log, out bool migrated)
	{
		migrated = false;
		var connection = new SQLiteConnection(databasePath);
		try
		{
			var version = connection.ExecuteScalar<int>("PRAGMA user_version");
			if (version == 0 && connection.ExecuteScalar<int>(
				"SELECT COUNT(*) FROM sqlite_master WHERE type = 'table'") == 0)
			{
				MigrationRunner.SetStoreVersion(connection, MigrationRunner.Latest(migrations));
				return connection;
			}

			migrated = MigrationRunner.Run(
				Path.GetFileName(databasePath), version, migrations, log, migration =>
				{
					string? detail = null;
					connection.RunInTransaction(() =>
					{
						detail = migration.Apply(connection);
						MigrationRunner.SetStoreVersion(connection, migration.Version);
					});
					return detail;
				});
			return connection;
		}
		catch
		{
			connection.Dispose();
			throw;
		}
	}

	public static void RunConfiguration(
		Configuration configuration, string pluginConfigDirectory,
		CharacterDirectory characterDirectory, LodestoneCache lodestoneCache,
		IDataManager dataManager, IPluginLog log)
	{
		var target = new ConfigurationTarget(
			configuration, pluginConfigDirectory, characterDirectory, lodestoneCache, dataManager,
			log);
		MigrationRunner.Run(
			"Configuration", configuration.Version, MigrationRunner.ConfigurationMigrations, log,
			migration =>
			{
				var detail = migration.Apply(target);
				configuration.Version = migration.Version;
				configuration.Save();
				return detail;
			});
	}

	public static int Encode(string release)
	{
		var parts = release.Split('.');
		if (parts.Length != 3 || !parts.All(part =>
			int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var value) &&
			value < 100))
		{
			throw new InvalidOperationException(
				$"Migration release '{release}' isn't major.minor.patch with parts below 100.");
		}

		return parts.Aggregate(0, (version, part) =>
			(version * 100) + int.Parse(part, CultureInfo.InvariantCulture));
	}

	public static string Decode(int version) =>
		$"{version / 10000}.{version / 100 % 100}.{version % 100}";

	public static bool RebuildTable(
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

	public static string UnixMillisecondsFromText(string column) =>
		$"CAST(round(unixepoch({column}, 'subsec') * 1000) AS INTEGER)";

	private static bool Run<TTarget>(
		string name, int version, IReadOnlyList<Migration<TTarget>> migrations, IPluginLog log,
		Func<Migration<TTarget>, string?> apply)
	{
		var latest = MigrationRunner.Latest(migrations);
		if (version > latest)
		{
			var message = $"{name} is at {MigrationRunner.Decode(version)}, newer than this " +
				$"build's {MigrationRunner.Decode(latest)}.";
			log.Error(message);
			throw new InvalidOperationException(message);
		}

		var migrated = false;
		foreach (var migration in migrations.Where(migration => migration.Version > version))
		{
			var stopwatch = Stopwatch.StartNew();
			string? detail;
			try
			{
				detail = apply(migration);
			}
			catch (Exception ex)
			{
				log.Error(ex,
					$"{name}: migration to {migration.Release} ({migration.Description}) failed. " +
					$"It stays at {MigrationRunner.Decode(version)}.");
				throw;
			}

			version = migration.Version;
			migrated = true;
			log.Information(
				$"{name}: migrated to {migration.Release} ({migration.Description}) in " +
				$"{stopwatch.ElapsedMilliseconds} ms" + (detail == null ? "." : $": {detail}."));
		}

		return migrated;
	}

	private static int Latest<TTarget>(IReadOnlyList<Migration<TTarget>> migrations) =>
		migrations.Zip(migrations.Skip(1)).Any(pair => pair.Second.Version <= pair.First.Version)
			? throw new InvalidOperationException("Migration releases must be in increasing order.")
			: migrations.Count == 0 ? 0 : migrations[^1].Version;

	private static void SetStoreVersion(SQLiteConnection connection, int version) =>
		connection.Execute(
			"PRAGMA user_version = " + version.ToString(CultureInfo.InvariantCulture));
}
