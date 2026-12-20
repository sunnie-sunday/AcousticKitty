// SPDX-License-Identifier: GPL-3.0-or-later
// SPDX-FileCopyrightText: 2026 https://echo-unvaulted.net
// SPDX-FileType: SOURCE
// SPDX-FileContributor: Contributions by /xivg/

using System;
using System.Collections.Generic;
using System.Linq;
using AcousticKitty.Character;
using Dalamud.Game;
using Dalamud.Plugin.Services;
using Lumina.Excel.Sheets;

namespace AcousticKitty.Common;

public static class GameDataResolver
{
	private static readonly Dictionary<uint, string> WorldIdToNameCache = new();
	private static readonly object WorldIdToNameGate = new();

	public static string ResolveWorldName(IDataManager dataManager, uint worldId)
	{
		lock (WorldIdToNameGate)
		{
			if (WorldIdToNameCache.TryGetValue(worldId, out var cached))
			{
				return cached;
			}

			var name =
				dataManager.GetExcelSheet<World>(ClientLanguage.English).GetRowOrDefault(worldId)?.Name
					.ToString()
				?? $"World #{worldId}";
			WorldIdToNameCache[worldId] = name;
			return name;
		}
	}

	private static readonly Dictionary<uint, string> DataCenterIdToNameCache = new();
	private static readonly object DataCenterIdToNameGate = new();

	private static readonly Dictionary<uint, string> WorldIdToDataCenterNameCache = new();
	private static readonly object WorldIdToDataCenterNameGate = new();

	public static string ResolveDataCenterName(IDataManager dataManager, uint worldId)
	{
		lock (WorldIdToDataCenterNameGate)
		{
			if (WorldIdToDataCenterNameCache.TryGetValue(worldId, out var cached))
			{
				return cached;
			}

			var world = dataManager.GetExcelSheet<World>(ClientLanguage.English).GetRowOrDefault(worldId);
			var name = world is { } row
				? ResolveDataCenterNameById(dataManager, LogicalDataCenterId(row))
				: $"World #{worldId}";
			WorldIdToDataCenterNameCache[worldId] = name;
			return name;
		}
	}

	private static uint LogicalDataCenterId(World world) =>
		// Unknown0 holds the logical datacenters instead of DataCenter since FFXIV 7.58
		// https://na.finalfantasyxiv.com/lodestone/topics/detail/50458eeb98ca9466c69b85074f5326be0b3f3a94
		world.Unknown0 != 0 ? world.Unknown0 : world.DataCenter.RowId;

	public static string ResolveDataCenterNameById(IDataManager dataManager, uint dataCenterId)
	{
		lock (DataCenterIdToNameGate)
		{
			if (DataCenterIdToNameCache.TryGetValue(dataCenterId, out var cached))
			{
				return cached;
			}

			var name = dataManager.GetExcelSheet<WorldDCGroupType>(ClientLanguage.English)
				.GetRowOrDefault(dataCenterId)?.Name.ToString()
				?? $"Data Center #{dataCenterId}";
			DataCenterIdToNameCache[dataCenterId] = name;
			return name;
		}
	}

	private static Dictionary<string, uint>? worldNameToIdCache;
	private static readonly object WorldNameToIdGate = new();

	public static uint? TryResolveWorldId(IDataManager dataManager, string worldName)
	{
		lock (WorldNameToIdGate)
		{
			worldNameToIdCache ??= dataManager.GetExcelSheet<World>(ClientLanguage.English)
				.Where(world => !string.IsNullOrEmpty(world.Name.ToString()))
				.GroupBy(world => world.Name.ToString())
				.ToDictionary(group => group.Key, group => group.First().RowId);

			return worldNameToIdCache.TryGetValue(worldName, out var id) ? id : null;
		}
	}

	private static Dictionary<string, uint>? dataCenterNameToIdCache;
	private static readonly object DataCenterNameToIdGate = new();

	public static uint? TryResolveDataCenterId(IDataManager dataManager, string dataCenterName)
	{
		lock (DataCenterNameToIdGate)
		{
			dataCenterNameToIdCache ??= dataManager.GetExcelSheet<WorldDCGroupType>(ClientLanguage.English)
				.Where(dataCenter => !string.IsNullOrEmpty(dataCenter.Name.ToString()))
				.GroupBy(dataCenter => dataCenter.Name.ToString())
				.ToDictionary(group => group.Key, group => group.First().RowId);

			return dataCenterNameToIdCache.TryGetValue(dataCenterName, out var id) ? id : null;
		}
	}

	private static Dictionary<string, uint>? regionNameToIdCache;
	private static readonly object RegionNameToIdGate = new();

	public static uint? TryResolveRegionId(IDataManager dataManager, string regionName)
	{
		lock (RegionNameToIdGate)
		{
			regionNameToIdCache ??= dataManager.GetExcelSheet<WorldRegionGroup>(ClientLanguage.English)
				.Where(region => !string.IsNullOrEmpty(region.Name.ToString()))
				.GroupBy(region => region.Name.ToString())
				.ToDictionary(group => group.Key, group => group.First().RowId);

			return regionNameToIdCache.TryGetValue(regionName, out var id) ? id : null;
		}
	}

	private static readonly Dictionary<uint, string> RegionIdToNameCache = new();
	private static readonly object RegionIdToNameGate = new();

	public static string ResolveRegionName(IDataManager dataManager, uint regionId)
	{
		lock (RegionIdToNameGate)
		{
			if (RegionIdToNameCache.TryGetValue(regionId, out var cached))
			{
				return cached;
			}

			var name = dataManager.GetExcelSheet<WorldRegionGroup>(ClientLanguage.English)
				.GetRowOrDefault(regionId)?.Name.ToString()
				?? $"Region #{regionId}";
			RegionIdToNameCache[regionId] = name;
			return name;
		}
	}

	private static readonly Dictionary<uint, string> JobIdToAbbreviationCache = new();
	private static readonly object JobIdToAbbreviationGate = new();

	public static string ResolveJobAbbreviation(IDataManager dataManager, uint jobId)
	{
		lock (JobIdToAbbreviationGate)
		{
			if (JobIdToAbbreviationCache.TryGetValue(jobId, out var cached))
			{
				return cached;
			}

			var abbreviation = dataManager.GetExcelSheet<ClassJob>(ClientLanguage.English)
				.GetRowOrDefault(jobId)?.Abbreviation.ToString()
				?? $"Job #{jobId}";
			JobIdToAbbreviationCache[jobId] = abbreviation;
			return abbreviation;
		}
	}

	public static string? ResolveTitleName(IDataManager dataManager, uint titleId, string gender)
	{
		if (titleId == 0)
		{
			return null;
		}

		var row = dataManager.GetExcelSheet<Title>(ClientLanguage.English).GetRowOrDefault(titleId);
		if (row == null)
		{
			return null;
		}

		var text = gender == "F" ? row.Value.Feminine : row.Value.Masculine;
		return text.ToString();
	}

	private static HashSet<uint>? dutyTerritoryIdsCache;
	private static readonly object DutyTerritoryIdsGate = new();

	public static bool IsDutyTerritory(IDataManager dataManager, uint territoryId)
	{
		lock (DutyTerritoryIdsGate)
		{
			dutyTerritoryIdsCache ??= dataManager
				.GetExcelSheet<ContentFinderCondition>(ClientLanguage.English)
				.Where(duty => duty.RowId != 0 && duty.TerritoryType.RowId != 0)
				.Select(duty => duty.TerritoryType.RowId)
				.ToHashSet();

			return dutyTerritoryIdsCache.Contains(territoryId);
		}
	}

	public static bool IsFreeCompanyTagShown(IDataManager dataManager, PlayerLocalData sighting) =>
		sighting.CurrentWorldId == sighting.HomeWorldId &&
		!GameDataResolver.IsDutyTerritory(dataManager, sighting.TerritoryId);

	private const uint PrivateHousingIntendedUse = 14;

	public static string ResolveTerritoryName(IDataManager dataManager, uint territoryId)
	{
		var territory =
			dataManager.GetExcelSheet<TerritoryType>(ClientLanguage.English).GetRowOrDefault(territoryId);
		var placeName = territory?.PlaceName.ValueNullable?.Name.ToString();
		if (!string.IsNullOrEmpty(placeName))
		{
			return placeName;
		}

		if (territory is { } row && row.TerritoryIntendedUse.RowId == PrivateHousingIntendedUse &&
			ResolvePrivateHouseSize(row.Name.ToString()) is { } houseSize)
		{
			return houseSize;
		}

		return $"Territory #{territoryId}";
	}

	/// <summary>
	/// When the interior design of a house is different from the ward it's on. Probably the first
	/// attempt at instanced housing since FFXIV 7.1 and expected to have changes for FFXIV 8.1.
	/// </summary>
	private static string? ResolvePrivateHouseSize(string interiorCode)
	{
		var marker = interiorCode.IndexOf('i');
		if (marker < 0 || marker + 1 >= interiorCode.Length)
		{
			return null;
		}

		return interiorCode[marker + 1] switch
		{
			'1' => "Private Cottage",
			'2' => "Private House",
			'3' => "Private Mansion",
			_ => null,
		};
	}

	/// <summary>
	/// There are 85 worlds since Shadow closed on 2024-08-27. Cloud worlds are excluded.
	/// </summary>
	public static IReadOnlyList<string> GetAllPublicWorldNames(IDataManager dataManager)
	{
		var cloudDataCenters = dataManager.GetExcelSheet<WorldDCGroupType>(ClientLanguage.English)
			.Where(dataCenter => dataCenter.IsCloud)
			.Select(dataCenter => dataCenter.RowId)
			.ToHashSet();

		return dataManager.GetExcelSheet<World>(ClientLanguage.English)
			.Where(world => world.IsPublic && !string.IsNullOrEmpty(world.Name.ToString()) &&
				!cloudDataCenters.Contains(LogicalDataCenterId(world)))
			.Select(world => world.Name.ToString())
			.ToArray();
	}

	public static IReadOnlyList<string> GetAllDataCenterNames(IDataManager dataManager) =>
		GameDataResolver.PublicDataCenters(dataManager)
			.Select(dataCenter => dataCenter.Name.ToString())
			.OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
			.ToArray();

	public static IReadOnlyList<string> GetAllRegionNames(IDataManager dataManager) =>
		GameDataResolver.PublicDataCenters(dataManager)
			.Select(dataCenter => dataCenter.Region.RowId)
			.Distinct()
			.Select(regionId => GameDataResolver.ResolveRegionName(dataManager, regionId))
			.OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
			.ToArray();

	private static IEnumerable<WorldDCGroupType> PublicDataCenters(IDataManager dataManager)
	{
		var dataCentersWithPublicWorlds = dataManager.GetExcelSheet<World>(ClientLanguage.English)
			.Where(world => world.IsPublic)
			.Select(LogicalDataCenterId)
			.ToHashSet();

		return dataManager.GetExcelSheet<WorldDCGroupType>(ClientLanguage.English)
			.Where(dataCenter =>
				!dataCenter.IsCloud && dataCentersWithPublicWorlds.Contains(dataCenter.RowId));
	}
}
