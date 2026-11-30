// SPDX-License-Identifier: GPL-3.0-or-later
// SPDX-FileCopyrightText: 2026 https://echo-unvaulted.net
// SPDX-FileType: SOURCE
// SPDX-FileContributor: Contributions by /xivg/

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using AcousticKitty.Character;
using Dalamud.Plugin.Services;
using SQLite;

namespace AcousticKitty.Common;

internal sealed record StoreMigrationStep(string Description, Action<SQLiteConnection> Apply);

internal static class Migrations
{
	public const int ConfigurationVersion = 3;

	private const string LegacyEchoStoreFileName = "verification-queue.db3";

	private static readonly string[] SqliteSidecarSuffixes = ["", "-wal", "-shm", "-journal"];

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

	public static void RunConfiguration(
		Configuration configuration,
		string pluginConfigDirectory,
		CharacterDirectory characterDirectory,
		IPluginLog log)
	{
		if (configuration.Version >= Migrations.ConfigurationVersion)
		{
			return;
		}

		if (configuration.Version < 3)
		{
			Migrations.DeleteLegacyEchoStore(pluginConfigDirectory, log);
			var migrated = characterDirectory.MigrateLegacyGenderToCustomize();
			log.Information($"Migration v3: moved Gender into a blank Customize for {migrated} row(s).");
		}

		configuration.Version = Migrations.ConfigurationVersion;
		configuration.Save();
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
}
