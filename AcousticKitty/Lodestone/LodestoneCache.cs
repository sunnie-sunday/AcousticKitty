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
using System.Threading;
using System.Threading.Tasks;
using AcousticKitty.Common;
using AcousticKitty.Migrations;
using Dalamud.Plugin.Services;
using SQLite;

namespace AcousticKitty.Lodestone;

public sealed partial class LodestoneCache : IDisposable
{
	private const int BulkQueryBatchSize = 500;

	internal const string EntryColumns =
		"r.LodestoneId, r.Name, r.HomeWorldId, r.ResolvedAt, r.AvatarUrlHash, r.FcN, " +
		"f.Name AS FreeCompanyName, f.LastRosterFetchedAt AS RosterFetchedAt, f.DisbandedAt";

	private static readonly string SelectEntries =
		$"SELECT {EntryColumns} {LodestoneCache.EntriesFrom(string.Empty)}";

	private readonly SQLiteConnection connection;
	private readonly StoreLock storeLock = new();
	private readonly IPluginLog log;
	private long? resolvedCount;

	#region Public API

	public LodestoneCache(string pluginConfigDirectory, IPluginLog log)
	{
		this.log = log;
		Directory.CreateDirectory(pluginConfigDirectory);
		var databasePath = Path.Combine(pluginConfigDirectory, "lodestone-cache.db3");

		this.connection =
			MigrationRunner.OpenStore(
				databasePath, MigrationRunner.LodestoneCacheMigrations, log, out var migrated);
		try
		{
			this.connection.CreateTable<ResolvedCharacterRow>();
			this.connection.Execute(
				"CREATE TABLE IF NOT EXISTS \"LodestoneNames\" (" +
				"\"LodestoneId\" integer not null, \"Name\" varchar collate NOCASE not null, " +
				"\"HomeWorldId\" integer not null, \"SeenUntil\" integer not null, " +
				"primary key (\"LodestoneId\", \"Name\", \"HomeWorldId\")) WITHOUT ROWID");
			this.connection.CreateTable<PinnedProfileRow>();
			this.connection.Execute(
				"CREATE INDEX IF NOT EXISTS ResolvedCharacters_LastName " +
				"ON ResolvedCharacters (substr(Name, instr(Name, ' ') + 1) COLLATE NOCASE)");
			this.FreeCompanies = new FreeCompanyStore(this.connection, this.storeLock);
			this.AvatarWorlds = new AvatarWorldStore(this.connection, this.storeLock);
			DatabaseMaintenance.Start(this.connection, this.storeLock, 32, migrated, log);
		}
		catch
		{
			this.connection.Dispose();
			throw;
		}

		this.Unseen = new UnseenPages(this.connection, this.storeLock);
		this.CountResolvedInBackground();
	}

	public FreeCompanyStore FreeCompanies { get; }
	public AvatarWorldStore AvatarWorlds { get; }

	public event Action<IReadOnlyList<ulong>>? CharactersAdded;

	public UnseenPages Unseen { get; }

	public long? ResolvedCount => this.Read(() => this.resolvedCount, null);

	public ResolvedCharacterEntry? TryGetById(ulong lodestoneId) =>
		this.GetResolvedForLodestoneIds([lodestoneId]).FirstOrDefault();

	public IReadOnlyList<ulong> FindIdsByName(string name, uint homeWorldId) =>
		this.Read<IReadOnlyList<ulong>>(
			() => this.connection
				.QueryScalars<long>(
					"SELECT LodestoneId FROM ResolvedCharacters " +
					"WHERE Name = ? AND HomeWorldId = ? ORDER BY ResolvedAt DESC, LodestoneId DESC",
					name, (long)homeWorldId)
				.Select(id => (ulong)id)
				.ToArray(),
			Array.Empty<ulong>());

	public IReadOnlySet<ulong> GetProfileFetchedSince(
		IEnumerable<ulong> lodestoneIds, DateTime sinceUtc) =>
		lodestoneIds.Distinct().Chunk(BulkQueryBatchSize)
			.SelectMany(chunk => this.Read(
				() => this.connection
					.QueryScalars<long>(
						"SELECT LodestoneId FROM ResolvedCharacters WHERE ProfileFetchedAt >= ? " +
						$"AND LodestoneId IN ({SqlText.Placeholders(chunk.Length)})",
						chunk.Select(id => (object)(long)id)
							.Prepend(UtcTimestamp.ToStored(sinceUtc))
							.ToArray())
					.Select(id => (ulong)id)
					.ToArray(),
				Array.Empty<ulong>()))
			.ToHashSet();

	public IReadOnlyList<ResolvedCharacterEntry> FindByNames(
		IEnumerable<(string Name, uint HomeWorldId)> names) =>
		names.Distinct().Chunk(BulkQueryBatchSize)
			.SelectMany(chunk => this.Read(
				() => this.connection
					.Query<EntryRow>(
						LodestoneCache.SelectEntries + "WHERE (r.Name, r.HomeWorldId) IN " +
						$"(VALUES {string.Join(", ", chunk.Select(_ => "(?, ?)"))})",
						chunk.SelectMany(pair => new object[] { pair.Name, (long)pair.HomeWorldId })
							.ToArray())
					.Select(LodestoneCache.ToEntry)
					.ToArray(),
				Array.Empty<ResolvedCharacterEntry>()))
			.ToArray();

	public void SaveResolvedId(
		ulong lodestoneId,
		string name,
		uint homeWorldId,
		DateTime resolvedAtUtc,
		string? avatarUrlHash,
		ulong? freeCompanyId,
		string? freeCompanyName,
		bool freeCompanyKnown) =>
		this.WriteResolved(effects => this.Upsert(
			effects, lodestoneId, name, homeWorldId, resolvedAtUtc, avatarUrlHash,
			freeCompanyId, freeCompanyName, freeCompanyKnown, profileFetchedAtUtc: null));

	public void SaveResolvedIds(IReadOnlyList<MemberListEntry> entries, DateTime resolvedAtUtc,
		bool freeCompanyKnown)
	{
		if (entries.Count == 0)
		{
			return;
		}

		this.WriteResolved(effects =>
		{
			foreach (var entry in entries)
			{
				this.Upsert(
					effects, entry.CharacterId, entry.Name, entry.HomeWorldId, resolvedAtUtc,
					entry.AvatarUrlHash, entry.FreeCompanyId, entry.FreeCompanyName,
					freeCompanyKnown, profileFetchedAtUtc: null);
			}
		});
	}

	public void SaveCachedProfile(LodestoneProfile profile, DateTime fetchedAtUtc) =>
		this.WriteResolved(effects => this.Upsert(
			effects, profile.LodestoneId, profile.Name, profile.HomeWorldId, fetchedAtUtc,
			profile.AvatarUrlHash, profile.FreeCompanyId, profile.FreeCompanyName,
			freeCompanyKnown: profile.IsFreeCompanyKnown, profileFetchedAtUtc: fetchedAtUtc));

	public IReadOnlyList<ResolvedCharacterEntry> GetResolvedForLodestoneIds(
		IEnumerable<ulong> lodestoneIds) =>
		lodestoneIds.Distinct().Chunk(BulkQueryBatchSize)
			.SelectMany(chunk => this.Read(
				() => this.connection
					.Query<EntryRow>(
						LodestoneCache.SelectEntries + "WHERE r.LodestoneId IN " +
						$"({SqlText.Placeholders(chunk.Length)})",
						chunk.Select(id => (object)(long)id).ToArray())
					.Select(LodestoneCache.ToEntry)
					.ToArray(),
				Array.Empty<ResolvedCharacterEntry>()))
			.ToArray();

	public void DeleteCharacter(ulong lodestoneId) =>
		this.Write(() => this.connection.RunInTransaction(() =>
		{
			this.connection.Execute(
				"DELETE FROM LodestoneNames WHERE LodestoneId = ?", (long)lodestoneId);
			this.AvatarWorlds.Delete(lodestoneId);
			this.resolvedCount -= this.connection.Execute(
				"DELETE FROM ResolvedCharacters WHERE LodestoneId = ?", (long)lodestoneId);
		}));

	public void SavePinnedProfileSnapshot(ulong lodestoneId, bool isPrivate)
	{
		if (this.TryGetById(lodestoneId) is { } entry)
		{
			this.SavePinnedProfileSnapshot(
				lodestoneId, entry.ToProfile(isPrivate), entry.ResolvedAtUtc);
		}
	}

	private void SavePinnedProfileSnapshot(
		ulong lodestoneId, LodestoneProfile profile, DateTime? parsedAtUtc)
	{
		if (profile.LodestoneId != lodestoneId)
		{
			return;
		}

		this.Write(() => this.connection.InsertOrReplace(new PinnedProfileRow
		{
			Key = lodestoneId.ToString(CultureInfo.InvariantCulture),
			ProfileJson = JsonSerializer.Serialize(profile),
			FetchedAtUtc = parsedAtUtc.HasValue ? UtcTimestamp.Format(parsedAtUtc.Value) : null,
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

	public IReadOnlyList<OldLodestoneName> GetOldNames(IReadOnlyCollection<ulong> lodestoneIds) =>
		this.Read<IReadOnlyList<OldLodestoneName>>(
			() => lodestoneIds.Count == 0
				? Array.Empty<OldLodestoneName>()
				: this.connection
					.Query<OldNameRow>(
						"SELECT LodestoneId, Name, HomeWorldId, SeenUntil FROM LodestoneNames " +
						"WHERE LodestoneId IN " +
						$"({SqlText.Placeholders(lodestoneIds.Count)}) " +
						"ORDER BY SeenUntil DESC",
						lodestoneIds.Select(id => (object)(long)id).ToArray())
					.Select(row => new OldLodestoneName(
						(ulong)row.LodestoneId, row.Name, (uint)row.HomeWorldId,
						UtcTimestamp.FromStored(row.SeenUntil)))
					.ToArray(),
			Array.Empty<OldLodestoneName>());

	public void Dispose() => this.storeLock.Close(this.connection.Dispose);

	#endregion

	#region Private Implementation

	private T Read<T>(Func<T> body, T whenClosed) => this.storeLock.Read(body, whenClosed);

	private void Write(Action body) => this.storeLock.Write(body);

	private void WriteResolved(Action<UpsertEffects> upserts)
	{
		var effects = new UpsertEffects();
		this.Write(() => this.connection.RunInTransaction(() => upserts(effects)));
		if (effects.ProbeQueued)
		{
			this.AvatarWorlds.NotifyProbeQueued();
		}

		if (effects.Created.Count > 0)
		{
			this.CharactersAdded?.Invoke(effects.Created);
		}
	}

	private void CountResolvedInBackground() =>
		_ = Task.Run(() =>
		{
			try
			{
				this.Write(() => this.resolvedCount =
					this.connection.ExecuteScalar<long>("SELECT COUNT(*) FROM ResolvedCharacters"));
			}
			catch (Exception ex)
			{
				this.log.Error(ex, "Lodestone cache: counting the resolved characters failed.");
			}
		});

	private void Upsert(
		UpsertEffects effects,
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

		if (AvatarHashes.ToStored(avatarUrlHash) is { } hash)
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
			this.resolvedCount++;
			effects.Created.Add(lodestoneId);
		}
		else
		{
			this.connection.Update(row);
		}

		if (worldChanged && row.AvatarUrlHash != null &&
			this.AvatarWorlds.QueueProbe(lodestoneId, DateTime.UtcNow))
		{
			effects.ProbeQueued = true;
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

	internal static string EntriesFrom(string indexedBy) =>
		$"FROM ResolvedCharacters AS r {indexedBy}LEFT JOIN FreeCompanies f ON f.FreeCompanyId = " +
		FreeCompanyIds.SqlBuild("r.HomeWorldId", "r.FcN") + " ";

	internal static ResolvedCharacterEntry ToEntry(EntryRow row)
	{
		var homeWorldId = (uint)row.HomeWorldId;
		var freeCompanyId = row.FcN is { } n &&
			FreeCompanyStore.CountsMember(row.ResolvedAt, row.RosterFetchedAt, row.DisbandedAt)
				? FreeCompanyIds.Build(homeWorldId, (ulong)n)
				: (ulong?)null;
		return new ResolvedCharacterEntry(
			row.Name, homeWorldId,
			(ulong)row.LodestoneId, UtcTimestamp.FromStored(row.ResolvedAt),
			AvatarHashes.FromStored(row.AvatarUrlHash), freeCompanyId,
			freeCompanyId != null ? row.FreeCompanyName : null);
	}

	#endregion

	#region Row Types

	private sealed class UpsertEffects
	{
		public bool ProbeQueued { get; set; }

		public List<ulong> Created { get; } = new();
	}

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

	[Table("PinnedProfiles")]
	private sealed class PinnedProfileRow
	{
		[PrimaryKey]
		public string Key { get; set; } = string.Empty;

		public string ProfileJson { get; set; } = string.Empty;

		public string? FetchedAtUtc { get; set; }
	}

	private sealed class OldNameRow
	{
		public long LodestoneId { get; set; }
		public string Name { get; set; } = string.Empty;
		public long HomeWorldId { get; set; }
		public long SeenUntil { get; set; }
	}

	internal sealed class EntryRow
	{
		public long LodestoneId { get; set; }
		public string Name { get; set; } = string.Empty;
		public long HomeWorldId { get; set; }
		public long ResolvedAt { get; set; }
		public byte[]? AvatarUrlHash { get; set; }
		public long? FcN { get; set; }
		public string? FreeCompanyName { get; set; }
		public long? RosterFetchedAt { get; set; }
		public long? DisbandedAt { get; set; }
	}

	#endregion
}

public sealed record UnseenQuery(
	string DirectoryPath,
	IReadOnlyCollection<ulong> ExcludedLodestoneIds,
	string? OwnName,
	uint OwnHomeWorldId);

public sealed class UnseenPages(SQLiteConnection connection, StoreLock storeLock)
{
	private const int LockedRetries = 3;

	private const string NewestFirst = " ORDER BY r.ResolvedAt DESC, r.LodestoneId DESC";

	private const string NotInDirectory =
		" AND NOT EXISTS (SELECT 1 FROM d.KnownCharacters k WHERE k.LodestoneId = r.LodestoneId)" +
		" AND NOT EXISTS (SELECT 1 FROM d.KnownCharacters k WHERE k.Name = r.Name " +
		"AND k.HomeWorldId = r.HomeWorldId AND +k.LodestoneId IS NULL)";

	private string? attachedDirectoryPath;

	public int CountNameMatches(string filter) =>
		this.Read(
			() => NameFilter.CountCapped(connection, "ResolvedCharacters", filter), 0);

	public int CountMatches(UnseenQuery query, string filter) =>
		this.ReadAttached(
			query,
			() =>
			{
				var (sql, args) = UnseenPages.Collect(query, filter, "COUNT(*)");
				return connection.ExecuteScalar<int>(sql, args);
			},
			0);

	public IReadOnlyList<ResolvedCharacterEntry> GetPage(
		UnseenQuery query, string? filter, bool collect, int offset, int limit) =>
		this.ReadAttached<IReadOnlyList<ResolvedCharacterEntry>>(
			query,
			() =>
			{
				var (sql, args) = filter != null && collect
					? UnseenPages.Collect(query, filter, LodestoneCache.EntryColumns)
					: UnseenPages.Walk(query, filter);
				return connection
					.Query<LodestoneCache.EntryRow>(
						sql + NewestFirst + " LIMIT ? OFFSET ?", [.. args, limit, offset])
					.Select(LodestoneCache.ToEntry)
					.ToArray();
			},
			Array.Empty<ResolvedCharacterEntry>());

	private T ReadAttached<T>(UnseenQuery query, Func<T> body, T whenDisposed)
	{
		for (var attempt = 1; ; attempt++)
		{
			try
			{
				return this.Read(
					() =>
					{
						this.AttachDirectory(query.DirectoryPath);
						var result = whenDisposed;
						connection.RunInTransaction(() =>
						{
							connection.ExecuteScalar<int>("SELECT COUNT(*) FROM d.sqlite_master");
							result = body();
						});
						return result;
					},
					whenDisposed);
			}
			catch (SQLiteException ex) when (attempt < LockedRetries &&
				ex.Result is SQLite3.Result.Busy or SQLite3.Result.Locked)
			{
				Thread.Sleep(250);
			}
		}
	}

	private void AttachDirectory(string directoryPath)
	{
		if (this.attachedDirectoryPath == directoryPath)
		{
			return;
		}

		if (this.attachedDirectoryPath != null)
		{
			connection.Execute("DETACH DATABASE d");
		}

		connection.Execute("ATTACH DATABASE ? AS d", directoryPath);
		this.attachedDirectoryPath = directoryPath;
	}

	private static (string Sql, object[] Args) Walk(UnseenQuery query, string? filter)
	{
		var (condition, args) = UnseenPages.Condition(query);
		var from = $"SELECT {LodestoneCache.EntryColumns} " +
			LodestoneCache.EntriesFrom("INDEXED BY ResolvedCharacters_ResolvedAt ");
		return filter == null
			? ($"{from}WHERE 1{condition}", args)
			: (
				$"{from}WHERE {NameFilter.EitherRange("r.")}{condition}",
				[.. NameFilter.EitherArgs(filter), .. args]);
	}

	private static (string Sql, object[] Args) Collect(
		UnseenQuery query, string filter, string columns)
	{
		var (condition, args) = UnseenPages.Condition(query);
		var from = columns == "COUNT(*)"
			? "FROM ResolvedCharacters AS r "
			: LodestoneCache.EntriesFrom(string.Empty);
		return (
			$"SELECT {columns} {from}WHERE r.LodestoneId IN " +
			$"({NameFilter.Candidates("ResolvedCharacters", "LodestoneId")}){condition}",
			[.. NameFilter.RangeArgs(filter), .. NameFilter.RangeArgs(filter), .. args]);
	}

	private static (string Sql, object[] Args) Condition(UnseenQuery query)
	{
		var sql = NotInDirectory;
		var args = new List<object>();
		if (query.ExcludedLodestoneIds.Count > 0)
		{
			sql += " AND r.LodestoneId NOT IN " +
				$"({SqlText.Placeholders(query.ExcludedLodestoneIds.Count)})";
			args.AddRange(query.ExcludedLodestoneIds.Select(id => (object)(long)id));
		}

		if (query.OwnName != null)
		{
			sql += " AND NOT (r.Name = ? AND r.HomeWorldId = ?)";
			args.Add(query.OwnName);
			args.Add((long)query.OwnHomeWorldId);
		}

		return (sql, args.ToArray());
	}

	private T Read<T>(Func<T> body, T whenClosed) => storeLock.Read(body, whenClosed);
}
