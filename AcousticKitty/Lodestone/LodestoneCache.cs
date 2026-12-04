// SPDX-License-Identifier: GPL-3.0-or-later
// SPDX-FileCopyrightText: 2026 https://echo-unvaulted.net
// SPDX-FileType: SOURCE
// SPDX-FileContributor: Contributions by /xivg/

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using AcousticKitty.Common;
using Dalamud.Plugin.Services;
using SQLite;

namespace AcousticKitty.Lodestone;

public sealed partial class LodestoneCache : IDisposable
{
	private const int BulkQueryBatchSize = 500;

	private static readonly string SelectEntries =
		"SELECT r.LodestoneId, r.Name, r.HomeWorldId, r.ResolvedAt, r.ProfileFetchedAt, " +
		"r.AvatarUrlHash, r.FcN, f.Name AS FreeCompanyName, " +
		"f.LastRosterFetchedAt AS RosterFetchedAt, f.DisbandedAt " +
		"FROM ResolvedCharacters r LEFT JOIN FreeCompanies f ON f.FreeCompanyId = " +
		FreeCompanyIds.SqlBuild("r.HomeWorldId", "r.FcN") + " ";

	private readonly SQLiteConnection connection;
	private readonly object gate = new();
	private readonly IPluginLog log;
	private bool disposed;

	#region Public API

	public LodestoneCache(string pluginConfigDirectory, IPluginLog log)
	{
		this.log = log;
		Directory.CreateDirectory(pluginConfigDirectory);
		var databasePath = Path.Combine(pluginConfigDirectory, "lodestone-cache.db3");

		this.connection =
			Migrations.OpenStore(databasePath, Migrations.LodestoneCacheSteps, log);
		this.connection.CreateTable<ResolvedCharacterRow>();
		this.connection.CreateTable<LodestoneNameRow>();
		this.connection.CreateTable<PinnedProfileRow>();
		this.connection.Execute(
			"CREATE INDEX IF NOT EXISTS ResolvedCharacters_LastName " +
			"ON ResolvedCharacters (substr(Name, instr(Name, ' ') + 1) COLLATE NOCASE)");
		this.FreeCompanies = new FreeCompanyStore(this.connection, this.gate, () => this.disposed);
		DatabaseVacuum.RunInBackground(this.connection, this.gate, () => this.disposed);
	}

	public FreeCompanyStore FreeCompanies { get; }

	public ulong? TryGetResolvedId(string key) => this.TryGetResolved(key)?.LodestoneId;

	public string? TryGetResolvedAvatarUrlHash(string key) =>
		this.TryGetResolved(key)?.AvatarUrlHash;

	public ResolvedCharacterEntry? TryGetResolved(string key) =>
		this.Read(() => this.FindByKey(key), null);

	public void SaveResolvedId(
		string key,
		ulong lodestoneId,
		string name,
		uint homeWorldId,
		DateTime resolvedAtUtc,
		string? avatarUrlHash = null,
		ulong? freeCompanyId = null,
		string? freeCompanyName = null,
		bool freeCompanyKnown = false) =>
		this.Write(() => this.connection.RunInTransaction(() => this.Upsert(
			lodestoneId, name, homeWorldId, resolvedAtUtc, avatarUrlHash, freeCompanyId,
			freeCompanyName, freeCompanyKnown, profileFetchedAtUtc: null)));

	public void SaveResolvedIds(
		IReadOnlyList<(
			string Key, ulong LodestoneId, string Name, uint HomeWorldId, DateTime ResolvedAtUtc,
			string? AvatarUrlHash, ulong? FreeCompanyId, string? FreeCompanyName)> updates,
		bool freeCompanyKnown)
	{
		if (updates.Count == 0)
		{
			return;
		}

		this.Write(() => this.connection.RunInTransaction(() =>
		{
			foreach (var update in updates)
			{
				this.Upsert(
					update.LodestoneId, update.Name, update.HomeWorldId, update.ResolvedAtUtc,
					update.AvatarUrlHash, update.FreeCompanyId, update.FreeCompanyName,
					freeCompanyKnown, profileFetchedAtUtc: null);
			}
		}));
	}

	public void SaveCachedProfile(string key, LodestoneProfile profile, DateTime fetchedAtUtc) =>
		this.Write(() => this.connection.RunInTransaction(() => this.Upsert(
			profile.LodestoneId, profile.Name, profile.HomeWorldId, fetchedAtUtc,
			profile.AvatarUrlHash, profile.FreeCompanyId, profile.FreeCompanyName,
			freeCompanyKnown: !profile.IsPartiallyPrivate, profileFetchedAtUtc: fetchedAtUtc)));

	public (LodestoneProfile Profile, DateTime FetchedAtUtc)? TryGetCachedProfile(string key) =>
		this.TryGetResolved(key) is { ProfileFetchedAtUtc: { } fetchedAtUtc } entry
			? (LodestoneCache.ToProfile(entry, isPrivate: false), fetchedAtUtc)
			: null;

	public (LodestoneProfile? Profile, DateTime? FetchedAtUtc) ResolveProfileOrPartial(
		string key, bool isPrivate) =>
		this.TryGetResolved(key) is { } entry
			? (LodestoneCache.ToProfile(entry, isPrivate), entry.ProfileFetchedAtUtc)
			: (null, null);

	public IReadOnlyList<CachedProfileEntry> GetAllCachedProfiles() =>
		this.GetAllResolved()
			.Where(entry => entry.ProfileFetchedAtUtc != null)
			.Select(LodestoneCache.ToCachedProfileEntry)
			.ToArray();

	public IReadOnlyList<ResolvedCharacterEntry> GetAllResolved() =>
		this.Read<IReadOnlyList<ResolvedCharacterEntry>>(
			() => this.connection.Query<EntryRow>(LodestoneCache.SelectEntries)
				.Select(LodestoneCache.ToEntry)
				.GroupBy(entry => entry.Key)
				.Select(group => group
					.OrderByDescending(entry => entry.ResolvedAtUtc)
					.ThenByDescending(entry => entry.LodestoneId)
					.First())
				.ToArray(),
			Array.Empty<ResolvedCharacterEntry>());

	public IReadOnlyList<CachedProfileEntry> GetCachedProfilesForKeys(IEnumerable<string> keys) =>
		this.GetResolvedForKeys(keys)
			.Where(entry => entry.ProfileFetchedAtUtc != null)
			.Select(LodestoneCache.ToCachedProfileEntry)
			.ToArray();

	public IReadOnlyList<ResolvedCharacterEntry> GetResolvedForKeys(IEnumerable<string> keys)
	{
		var result = new List<ResolvedCharacterEntry>();
		var distinctKeys = keys.Distinct(StringComparer.OrdinalIgnoreCase);
		foreach (var chunk in distinctKeys.Chunk(BulkQueryBatchSize))
		{
			lock (this.gate)
			{
				if (this.disposed)
				{
					return result;
				}

				result.AddRange(chunk.Select(this.FindByKey).OfType<ResolvedCharacterEntry>());
			}
		}

		return result;
	}

	public IReadOnlyList<ResolvedCharacterEntry> GetResolvedForLodestoneIds(
		IEnumerable<ulong> lodestoneIds)
	{
		var result = new List<ResolvedCharacterEntry>();
		foreach (var chunk in lodestoneIds.Distinct().Chunk(BulkQueryBatchSize))
		{
			var placeholders = string.Join(", ", chunk.Select(_ => "?"));
			var ids = chunk.Select(id => (object)(long)id).ToArray();
			lock (this.gate)
			{
				if (this.disposed)
				{
					return result;
				}

				result.AddRange(this.connection
					.Query<EntryRow>(
						LodestoneCache.SelectEntries + $"WHERE r.LodestoneId IN ({placeholders})",
						ids)
					.Select(LodestoneCache.ToEntry));
			}
		}

		return result;
	}

	public void DeleteCharacter(ulong lodestoneId) =>
		this.Write(() => this.connection.RunInTransaction(() =>
		{
			this.connection.Execute(
				"DELETE FROM LodestoneNames WHERE LodestoneId = ?", (long)lodestoneId);
			this.connection.Execute(
				"DELETE FROM ResolvedCharacters WHERE LodestoneId = ?", (long)lodestoneId);
		}));

	public void SavePinnedProfileSnapshot(ulong lodestoneId, string cacheKey, bool isPrivate)
	{
		var entry = this.GetResolvedForLodestoneIds([lodestoneId]).FirstOrDefault();
		if (entry != null)
		{
			this.SavePinnedProfileSnapshot(
				lodestoneId, LodestoneCache.ToProfile(entry, isPrivate), entry.ProfileFetchedAtUtc);
		}
	}

	public void SavePinnedProfileSnapshot(
		ulong lodestoneId, LodestoneProfile profile, DateTime? fetchedAtUtc)
	{
		if (profile.LodestoneId != lodestoneId)
		{
			return;
		}

		this.Write(() => this.connection.InsertOrReplace(new PinnedProfileRow
		{
			Key = lodestoneId.ToString(CultureInfo.InvariantCulture),
			ProfileJson = JsonSerializer.Serialize(profile),
			FetchedAtUtc = fetchedAtUtc.HasValue ? UtcTimestamp.Format(fetchedAtUtc.Value) : null,
		}));
	}

	public PinnedProfileSnapshot? TryGetPinnedProfileSnapshot(ulong lodestoneId) =>
		this.Read<PinnedProfileSnapshot?>(
			() =>
			{
				var row = this.connection.Find<PinnedProfileRow>(
					lodestoneId.ToString(CultureInfo.InvariantCulture));
				var profile = row == null
					? null
					: JsonSerializer.Deserialize<LodestoneProfile>(row.ProfileJson);
				if (row == null || profile == null)
				{
					return null;
				}

				var fetchedAtUtc = string.IsNullOrEmpty(row.FetchedAtUtc)
					? (DateTime?)null
					: UtcTimestamp.Parse(row.FetchedAtUtc);
				return new PinnedProfileSnapshot(profile, fetchedAtUtc);
			},
			null);

	public void Dispose()
	{
		lock (this.gate)
		{
			this.disposed = true;
			this.connection.Dispose();
		}
	}

	#endregion

	#region Private Implementation

	private T Read<T>(Func<T> body, T whenDisposed)
	{
		lock (this.gate)
		{
			return this.disposed ? whenDisposed : body();
		}
	}

	private void Write(Action body)
	{
		lock (this.gate)
		{
			if (this.disposed)
			{
				return;
			}

			body();
		}
	}

	private ResolvedCharacterEntry? FindByKey(string key) =>
		CharacterKey.TryParse(key, out var name, out var homeWorldId)
			? this.connection
				.Query<EntryRow>(
					LodestoneCache.SelectEntries +
					"WHERE r.Name = ? AND r.HomeWorldId = ? " +
					"ORDER BY r.ResolvedAt DESC, r.LodestoneId DESC LIMIT 1",
					name, (long)homeWorldId)
				.Select(LodestoneCache.ToEntry)
				.FirstOrDefault()
			: null;

	private void Upsert(
		ulong lodestoneId,
		string name,
		uint homeWorldId,
		DateTime writtenAtUtc,
		string? avatarUrlHash,
		ulong? freeCompanyId,
		string? freeCompanyName,
		bool freeCompanyKnown,
		DateTime? profileFetchedAtUtc)
	{
		this.FreeCompanies.SaveFreeCompany(freeCompanyId, freeCompanyName);

		var writtenAt = UtcTimestamp.ToStored(writtenAtUtc);
		var existing = this.connection.Find<ResolvedCharacterRow>((long)lodestoneId);
		if (existing != null && existing.ResolvedAt > writtenAt)
		{
			return;
		}

		var row = existing ?? new ResolvedCharacterRow { LodestoneId = (long)lodestoneId };
		var worldChanged = existing != null && existing.HomeWorldId != homeWorldId;
		var renamed = existing != null &&
			!string.Equals(existing.Name, name, StringComparison.OrdinalIgnoreCase);
		if (existing != null && (worldChanged || renamed))
		{
			this.connection.Execute(
				"INSERT INTO LodestoneNames (LodestoneId, Name, HomeWorldId, SeenUntil) " +
				"VALUES (?, ?, ?, ?) ON CONFLICT (LodestoneId, Name, HomeWorldId) " +
				"DO UPDATE SET SeenUntil = max(SeenUntil, excluded.SeenUntil)",
				existing.LodestoneId, existing.Name, existing.HomeWorldId, existing.ResolvedAt);
		}

		var keepsFreeCompany = row.FcN is { } storedN && !worldChanged &&
			this.FreeCompanies.CountsMember(
				FreeCompanyIds.Build((uint)row.HomeWorldId, (ulong)storedN), row.ResolvedAt);
		if (freeCompanyId is { } incomingId && this.TrySplitFreeCompany(
			incomingId, homeWorldId, lodestoneId, out var incomingN))
		{
			row.FcN = incomingN;
		}
		else if ((freeCompanyKnown && freeCompanyId == null) || !keepsFreeCompany)
		{
			row.FcN = null;
		}

		var hash = AvatarHashes.ToStored(avatarUrlHash);
		if (hash != null || worldChanged)
		{
			row.AvatarUrlHash = hash;
		}

		row.Name = name;
		row.HomeWorldId = homeWorldId;
		row.ResolvedAt = writtenAt;
		if (profileFetchedAtUtc is { } fetchedAtUtc)
		{
			row.ProfileFetchedAt = UtcTimestamp.ToStored(fetchedAtUtc);
		}

		if (existing == null)
		{
			this.connection.Insert(row);
		}
		else
		{
			this.connection.Update(row);
		}
	}

	private bool TrySplitFreeCompany(
		ulong freeCompanyId, uint homeWorldId, ulong lodestoneId, out long n)
	{
		if (FreeCompanyIds.HomeWorldId(freeCompanyId) != homeWorldId)
		{
			n = 0;
			return false;
		}

		if (FreeCompanyIds.TrySplit(freeCompanyId, homeWorldId, out n))
		{
			return true;
		}

		this.log.Warning(
			$"Lodestone cache: FC {freeCompanyId} of {lodestoneId} doesn't rebuild from its " +
			"world and number; not stored.");
		return false;
	}

	private static ResolvedCharacterEntry ToEntry(EntryRow row)
	{
		var homeWorldId = (uint)row.HomeWorldId;
		var freeCompanyId = row.FcN is { } n &&
			FreeCompanyStore.CountsMember(row.ResolvedAt, row.RosterFetchedAt, row.DisbandedAt)
				? FreeCompanyIds.Build(homeWorldId, (ulong)n)
				: (ulong?)null;
		return new ResolvedCharacterEntry(
			CharacterKey.Build(row.Name, homeWorldId), row.Name, homeWorldId,
			(ulong)row.LodestoneId, UtcTimestamp.FromStored(row.ResolvedAt),
			AvatarHashes.FromStored(row.AvatarUrlHash), freeCompanyId,
			freeCompanyId != null ? row.FreeCompanyName : null,
			row.ProfileFetchedAt is { } fetchedAt ? UtcTimestamp.FromStored(fetchedAt) : null);
	}

	private static LodestoneProfile ToProfile(ResolvedCharacterEntry entry, bool isPrivate) =>
		LodestoneProfile.BuildPartial(
			entry.LodestoneId, entry.Name, entry.HomeWorldId, entry.AvatarUrlHash,
			entry.FreeCompanyId, entry.FreeCompanyName, isPrivate);

	private static CachedProfileEntry ToCachedProfileEntry(ResolvedCharacterEntry entry)
	{
		var profile = LodestoneCache.ToProfile(entry, isPrivate: false);
		return new CachedProfileEntry(
			entry.Key, new Lazy<LodestoneProfile>(() => profile), entry.ProfileFetchedAtUtc!.Value);
	}

	#endregion

	#region Row Types

	[Table("ResolvedCharacters")]
	private sealed class ResolvedCharacterRow
	{
		private const string NameIndex = "ResolvedCharacters_Name_HomeWorldId";

		[PrimaryKey]
		public long LodestoneId { get; set; }

		[Collation("NOCASE")]
		[Indexed(NameIndex, 1)]
		public string Name { get; set; } = string.Empty;

		[Indexed(NameIndex, 2)]
		public long HomeWorldId { get; set; }

		[Indexed]
		public long ResolvedAt { get; set; }

		public long? ProfileFetchedAt { get; set; }

		public byte[]? AvatarUrlHash { get; set; }

		public long? FcN { get; set; }
	}

	[Table("LodestoneNames")]
	private sealed class LodestoneNameRow
	{
		private const string PairIndex = "LodestoneNames_LodestoneId_Name_HomeWorldId";

		[PrimaryKey]
		[AutoIncrement]
		public long Id { get; set; }

		[Unique(Name = PairIndex, Order = 1)]
		public long LodestoneId { get; set; }

		[Collation("NOCASE")]
		[Unique(Name = PairIndex, Order = 2)]
		public string Name { get; set; } = string.Empty;

		[Unique(Name = PairIndex, Order = 3)]
		public long HomeWorldId { get; set; }

		public long SeenUntil { get; set; }
	}

	[Table("PinnedProfiles")]
	private sealed class PinnedProfileRow
	{
		[PrimaryKey]
		public string Key { get; set; } = string.Empty;

		public string ProfileJson { get; set; } = string.Empty;

		public string? FetchedAtUtc { get; set; }
	}

	private sealed class EntryRow
	{
		public long LodestoneId { get; set; }
		public string Name { get; set; } = string.Empty;
		public long HomeWorldId { get; set; }
		public long ResolvedAt { get; set; }
		public long? ProfileFetchedAt { get; set; }
		public byte[]? AvatarUrlHash { get; set; }
		public long? FcN { get; set; }
		public string? FreeCompanyName { get; set; }
		public long? RosterFetchedAt { get; set; }
		public long? DisbandedAt { get; set; }
	}

	#endregion
}
