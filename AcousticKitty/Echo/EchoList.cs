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
using Dalamud.Plugin.Services;
using SQLite;

namespace AcousticKitty.Echo;

public sealed class EchoList
{
	public const string FileName = "stalkers.db3";

	private readonly IReadOnlyDictionary<ulong, PinnedCharacter> byContentId;
	private readonly IReadOnlyDictionary<ulong, PinnedCharacter> byLodestoneId;

	public EchoList(string assemblyDirectory, IDataManager dataManager, IPluginLog log)
	{
		var (pins, report) =
			EchoList.Load(Path.Combine(assemblyDirectory, FileName), dataManager, log);
		this.All = pins;
		this.ReportVersion = report?.Version;
		this.ReportCommittedAtUtc =
			report != null ? UtcTimestamp.FromStored(report.CommittedAt) : null;
		this.byContentId = pins
			.GroupBy(pin => pin.ContentId)
			.ToDictionary(group => group.Key, group => group.First());
		this.byLodestoneId = pins
			.GroupBy(pin => pin.LodestoneId)
			.ToDictionary(group => group.Key, group => group.First());
		log.Information(
			$"Loaded {pins.Count} pinned character(s) from {FileName}, " +
			$"report {this.ReportVersion ?? "unknown"}.");
	}

	public IReadOnlyList<PinnedCharacter> All { get; }

	public string? ReportVersion { get; }

	public DateTime? ReportCommittedAtUtc { get; }

	public bool IsPinned(ulong contentId, ulong? lodestoneId) =>
		this.byContentId.ContainsKey(contentId) ||
		(lodestoneId is { } id && this.byLodestoneId.ContainsKey(id));

	public bool IsPinnedLodestoneId(ulong lodestoneId) =>
		this.byLodestoneId.ContainsKey(lodestoneId);

	public PinnedCharacter? TryGetByContentId(ulong contentId) =>
		this.byContentId.GetValueOrDefault(contentId);

	public DateTime? ParsedAtUtc(ulong lodestoneId, DateTime resolvedAtUtc) =>
		resolvedAtUtc == this.ReportCommittedAtUtc && this.byLodestoneId.ContainsKey(lodestoneId)
			? null
			: resolvedAtUtc;

	private static (IReadOnlyList<PinnedCharacter> Pins, ReportRow? Report) Load(
		string databasePath, IDataManager dataManager, IPluginLog log)
	{
		if (!File.Exists(databasePath))
		{
			log.Warning($"{FileName} is missing next to the plugin; no character is pinned.");
			return (Array.Empty<PinnedCharacter>(), null);
		}

		List<PinRow> rows;
		ReportRow? report;
		try
		{
			var connectionString =
				new SQLiteConnectionString(databasePath, SQLiteOpenFlags.ReadOnly, true);
			using var connection = new SQLiteConnection(connectionString);
			rows = connection.Query<PinRow>("SELECT * FROM Pins");
			report = connection.Query<ReportRow>("SELECT * FROM Report").SingleOrDefault();
		}
		catch (Exception ex)
		{
			log.Error(ex, $"Failed to read {FileName}; no character is pinned.");
			return (Array.Empty<PinnedCharacter>(), null);
		}

		if (report == null)
		{
			log.Error($"{FileName} has no report version; no character is pinned.");
			return (Array.Empty<PinnedCharacter>(), null);
		}

		var pins = new List<PinnedCharacter>(rows.Count);
		foreach (var row in rows)
		{
			if (GameDataResolver.TryResolveWorldId(dataManager, row.HomeWorld) is not { } worldId)
			{
				log.Warning($"{FileName}: skipping {row.Name}, unknown world '{row.HomeWorld}'.");
				continue;
			}

			pins.Add(new PinnedCharacter(
				(ulong)row.ContentId,
				(ulong)row.LodestoneId,
				CharacterKey.Build(row.Name, worldId),
				row.Name,
				worldId,
				row.AvatarUrlHash,
				row.FreeCompanyId is { } freeCompanyId ? (ulong)freeCompanyId : null,
				row.FreeCompanyName,
				row.LodestoneStatus,
				EchoList.ResolveTransfers(row, dataManager, log),
				EchoList.ResolvePastNames(row, dataManager, log)));
		}

		return (pins, report);
	}

	private static IReadOnlyList<uint> ResolveTransfers(
		PinRow row, IDataManager dataManager, IPluginLog log)
	{
		var worldIds = new List<uint>();
		foreach (var worldName in EchoList.ReadList(row, row.Transfers, "transfers", log))
		{
			if (GameDataResolver.TryResolveWorldId(dataManager, worldName) is { } worldId)
			{
				worldIds.Add(worldId);
			}
			else
			{
				log.Warning(
					$"{FileName}: skipping {row.Name}'s transfer to unknown world '{worldName}'.");
			}
		}

		return worldIds;
	}

	private static IReadOnlyList<PinnedPastName> ResolvePastNames(
		PinRow row, IDataManager dataManager, IPluginLog log)
	{
		var pastNames = new List<PinnedPastName>();
		foreach (var entry in EchoList.ReadList(row, row.Aka, "aka", log))
		{
			var separator = entry.LastIndexOf('@');
			if (separator <= 0)
			{
				continue;
			}

			var worldName = entry[(separator + 1)..];
			if (GameDataResolver.TryResolveWorldId(dataManager, worldName) is { } worldId)
			{
				pastNames.Add(new PinnedPastName(entry[..separator], worldId));
			}
			else
			{
				log.Warning(
					$"{FileName}: skipping {row.Name}'s past name '{entry}', " +
					$"unknown world '{worldName}'.");
			}
		}

		return pastNames;
	}

	private static string[] ReadList(PinRow row, string? json, string field, IPluginLog log)
	{
		if (json == null)
		{
			return [];
		}

		try
		{
			return (JsonSerializer.Deserialize<string[]>(json) ?? [])
				.Where(item => !string.IsNullOrWhiteSpace(item))
				.ToArray();
		}
		catch (JsonException)
		{
			log.Warning($"{FileName}: skipping {row.Name}'s {field}, not a list of names.");
			return [];
		}
	}
}
