// SPDX-License-Identifier: GPL-3.0-or-later
// SPDX-FileCopyrightText: 2026 https://echo-unvaulted.net
// SPDX-FileType: SOURCE
// SPDX-FileContributor: Contributions by /xivg/

using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using Dalamud.Plugin.Services;
using SQLite;

namespace AcousticKitty.Common;

internal static class DatabaseMaintenance
{
	private const int VacuumFreePercent = 10;
	// PRAGMA optimize(MASK): https://www.sqlite.org/pragma.html#pragma_optimize
	private const int OptimizeAllTables = 0x10000;
	private const int OptimizeLimitAnalysis = 0x10;
	private const int OptimizeAnalyze = 0x2;

	public static void Start(
		SQLiteConnection connection, StoreLock storeLock, int cacheSizeMiB, bool migrated,
		IPluginLog log)
	{
		// Cache size was compared to PlayerTrack: https://github.com/kalilistic/PlayerTrack
		connection.Execute($"PRAGMA cache_size = {-cacheSizeMiB * 1024}");
		var name = Path.GetFileName(connection.DatabasePath);
		_ = Task.Run(() =>
		{
			DatabaseMaintenance.Locked(
				storeLock, log, $"{name}: vacuum failed.",
				() => DatabaseMaintenance.Vacuum(connection, name, migrated, log));
			DatabaseMaintenance.Locked(
				storeLock, log, $"{name}: optimize failed.",
				() => connection.Execute(
					"PRAGMA main.optimize=" +
					$"{OptimizeAllTables | OptimizeLimitAnalysis | OptimizeAnalyze}"));
		});
	}

	private static void Vacuum(
		SQLiteConnection connection, string name, bool migrated, IPluginLog log)
	{
		var free = connection.ExecuteScalar<long>("PRAGMA freelist_count");
		var pages = connection.ExecuteScalar<long>("PRAGMA page_count");
		if (!migrated && free * 100 < pages * VacuumFreePercent)
		{
			log.Verbose($"{name}: {free} of {pages} pages free, no vacuum.");
			return;
		}

		var reason = migrated ? "after a migration" : $"with {free} of {pages} pages free";
		var stopwatch = Stopwatch.StartNew();
		connection.Execute("VACUUM");
		var after = connection.ExecuteScalar<long>("PRAGMA page_count");
		log.Information(
			$"{name}: vacuumed {reason} in {stopwatch.ElapsedMilliseconds} ms, now {after} pages.");
	}

	private static void Locked(StoreLock storeLock, IPluginLog log, string failure, Action body)
	{
		try
		{
			storeLock.Write(body);
		}
		catch (Exception ex)
		{
			log.Warning(ex, failure);
		}
	}
}
