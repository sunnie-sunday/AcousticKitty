// SPDX-License-Identifier: GPL-3.0-or-later
// SPDX-FileCopyrightText: 2026 https://echo-unvaulted.net
// SPDX-FileType: SOURCE
// SPDX-FileContributor: Contributions by /xivg/

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using AcousticKitty.Common;
using AcousticKitty.Migrations;
using Dalamud.Plugin.Services;
using SQLite;

namespace AcousticKitty.Character;

public sealed partial class CharacterDirectory : IDisposable
{
	private const int MaxConsecutiveLookupFailures = 5;
	private const int BulkQueryBatchSize = 500;

	internal static readonly TimeSpan ReuseHoldDuration = TimeSpan.FromHours(72);
	internal static readonly TimeSpan RecheckCooldown = TimeSpan.FromDays(7);

	private static readonly string QueueIndexFilter =
		$"LookupState = {(int)NearbyLookupState.Pending}";

	private static readonly string HiddenIndexFilter =
		$"LookupState = {(int)NearbyLookupState.NotFound}";

	private static readonly string ActiveFilter =
		$"LookupState NOT IN ({(int)NearbyLookupState.Transferred}, " +
		$"{(int)NearbyLookupState.Deleted}, {(int)NearbyLookupState.ConflictHold})";

	private static readonly string PendingQuery =
		"SELECT * FROM KnownCharacters INDEXED BY KnownCharacters_Queue " +
		$"WHERE {CharacterDirectory.QueueIndexFilter} ";

	private readonly SQLiteConnection connection;
	private readonly StoreLock storeLock = new();
	private readonly IPluginLog log;
	private readonly NameHistoryStore nameHistory;

	#region Public API

	public CharacterDirectory(string pluginConfigDirectory, IPluginLog log)
	{
		this.log = log;
		Directory.CreateDirectory(pluginConfigDirectory);
		var databasePath = Path.Combine(pluginConfigDirectory, "character-cache.db3");

		this.connection =
			MigrationRunner.OpenStore(
				databasePath, MigrationRunner.CharacterCacheMigrations, log, out var migrated);
		try
		{
			this.connection.CreateTable<KnownCharacterRow>();
			CharacterDirectory.CreateQueryIndexes(this.connection);
			this.nameHistory = new NameHistoryStore(this.connection, this.storeLock);
			this.Pages = new DirectoryPages(this.connection, this.storeLock);
			DatabaseMaintenance.Start(this.connection, this.storeLock, 8, migrated, log);
		}
		catch
		{
			this.connection.Dispose();
			throw;
		}
	}

	public KnownCharacter? TryGetByContentId(ulong contentId) =>
		this.Read<KnownCharacter?>(
			() =>
			{
				var row = this.connection.Find<KnownCharacterRow>((long)contentId);
				return row == null ? null : ToKnownCharacter(row);
			},
			null);

	public KnownCharacter? TryGetByNameWorld(string name, uint homeWorldId) =>
		this.Read(
			() => this.QueryFirst(
				"SELECT * FROM KnownCharacters WHERE Name = ? AND HomeWorldId = ? " +
				$"AND LookupState NOT IN ({(int)NearbyLookupState.Transferred}, " +
				$"{(int)NearbyLookupState.Deleted}) LIMIT 1",
				name, (long)homeWorldId),
			null);

	public KnownCharacter? TryGetActiveHolder(
		string name, uint homeWorldId, ulong exceptContentId) =>
		this.Read(() => this.FindActiveHolder(name, homeWorldId, exceptContentId), null);

	public void PromoteMatureConflictHolds(DateTime nowUtc) =>
		this.Write(() => this.connection.Execute(
			"UPDATE KnownCharacters SET LookupState = ?, DueAt = NULL " +
			"WHERE LookupState = ? AND DueAt IS NOT NULL AND DueAt <= ?",
			(int)NearbyLookupState.Pending, (int)NearbyLookupState.ConflictHold,
			UtcTimestamp.ToStored(nowUtc)));

	public bool IsLodestoneIdHeldByOther(ulong lodestoneId, ulong contentId) =>
		this.Read(() => this.FindOtherHolders(lodestoneId, contentId, limit: 1).Count > 0, true);

	public event Action<IReadOnlyList<ulong>>? LodestoneIdsAssigned;

	/// <summary>
	/// Links a <paramref name="lodestoneId"/> to the character row of <paramref name="contentId"/>
	/// and sets its <paramref name="state"/>. Goes to <see cref="NearbyLookupState.ConflictHold"/>
	/// for 72h (<see cref="ReuseHoldDuration"/>) without an ID when another row already holds it.
	/// </summary>
	/// <param name="releaseOthers">
	/// Used for pinned stalkers from <see cref="AcousticKitty.Echo.ReportImport.ResolvePin"/>,
	/// takes the Lodestone ID from other character rows, sending them back to Pending.
	/// </param>
	/// <returns>
	/// <c>false</c> when the row was put on hold, or when another Lodestone ID was typed.
	/// </returns>
	public bool ClaimLodestoneId(
		ulong contentId,
		ulong lodestoneId,
		NearbyLookupState state,
		bool releaseOthers,
		DateTime nowUtc,
		DateTime? dueAtUtc = null,
		bool clearOverride = true,
		KnownCharacter? lookedUp = null)
	{
		var claimed = false;
		this.WriteAssigning(assigned => this.connection.RunInTransaction(() =>
		{
			if (this.IsOverrideChanged(lookedUp))
			{
				return;
			}

			var others = this.FindOtherHolders(lodestoneId, contentId, limit: -1);
			if (others.Count > 0 && !releaseOthers)
			{
				this.SetLookupResultRow(
					assigned, contentId, null, NearbyLookupState.ConflictHold, null, true,
					nowUtc + CharacterDirectory.ReuseHoldDuration);
				return;
			}

			this.ReleaseHolders(assigned, others, nowUtc);
			this.SetLookupResultRow(
				assigned, contentId, lodestoneId, state, null, clearOverride, dueAtUtc);
			claimed = true;
		}));
		return claimed;
	}

	public void ReleaseLodestoneId(ulong lodestoneId, ulong exceptContentId, DateTime nowUtc) =>
		this.WriteAssigning(assigned => this.connection.RunInTransaction(() =>
			this.ReleaseHolders(
				assigned, this.FindOtherHolders(lodestoneId, exceptContentId, limit: -1),
				nowUtc)));

	public DirectoryPages Pages { get; }

	public string DatabasePath => this.connection.DatabasePath;

	public IReadOnlySet<ulong> GetHeldLodestoneIds(IReadOnlyCollection<ulong> lodestoneIds) =>
		this.Read<IReadOnlySet<ulong>>(
			() => lodestoneIds.Count == 0
				? new HashSet<ulong>()
				: this.connection
					.QueryScalars<long>(
						"SELECT LodestoneId FROM KnownCharacters WHERE LodestoneId IN " +
						$"({SqlText.Placeholders(lodestoneIds.Count)})",
						lodestoneIds.Select(id => (object)(long)id).ToArray())
					.Select(id => (ulong)id)
					.ToHashSet(),
			new HashSet<ulong>());

	public int CountWithLodestoneId() =>
		this.Read(
			() => this.connection.ExecuteScalar<int>(
				"SELECT COUNT(*) FROM KnownCharacters WHERE LodestoneId IS NOT NULL"),
			0);

	public KnownCharacter? TryGetByLodestoneId(ulong lodestoneId) =>
		this.Read(
			() => this.QueryFirst(
				"SELECT * FROM KnownCharacters WHERE LodestoneId = ? LIMIT 1", (long)lodestoneId),
			null);

	public void UpdateNameWorld(ulong contentId, string newName, uint newHomeWorldId) =>
		this.Write(() =>
		{
			var row = this.connection.Find<KnownCharacterRow>((long)contentId);
			if (row == null)
			{
				return;
			}

			if (row.HomeWorldId != newHomeWorldId)
			{
				row.FreeCompanyTag = null;
			}

			row.Name = newName;
			row.HomeWorldId = newHomeWorldId;
			this.connection.Update(row);
		});

	public void UpsertSnapshots(
		IReadOnlyList<(PlayerLocalData Data, DateTime LastSeenUtc, bool FreeCompanyTagShown)>
			snapshots)
	{
		if (snapshots.Count == 0)
		{
			return;
		}

		this.Write(() => this.connection.RunInTransaction(() =>
		{
			foreach (var snapshot in snapshots)
			{
				this.UpsertSnapshotRow(
					snapshot.Data, snapshot.LastSeenUtc, snapshot.FreeCompanyTagShown);
			}
		}));
	}

	public void RecordDepartures(
		IReadOnlyList<(ulong ContentId, DateTime LastSeenUtc)> departures)
	{
		if (departures.Count == 0)
		{
			return;
		}

		this.Write(() => this.connection.RunInTransaction(() =>
		{
			foreach (var (contentId, lastSeenUtc) in departures)
			{
				var seenAt = UtcTimestamp.ToStored(lastSeenUtc);
				this.connection.Execute(
					"UPDATE KnownCharacters SET LastSeenAt = ? " +
					"WHERE ContentId = ? AND LastSeenAt < ?",
					seenAt, (long)contentId, seenAt);
			}
		}));
	}

	public void SetLookupResult(
		ulong contentId, ulong? lodestoneId, NearbyLookupState state, string? errorMessage,
		bool clearOverride = true, DateTime? dueAtUtc = null, KnownCharacter? lookedUp = null) =>
		this.WriteAssigning(assigned =>
		{
			if (!this.IsOverrideChanged(lookedUp))
			{
				this.SetLookupResultRow(
					assigned, contentId, lodestoneId, state, errorMessage, clearOverride, dueAtUtc);
			}
		});

	public void QueueOverride(ulong contentId, ulong lodestoneId, DateTime dueAtUtc) =>
		this.Write(() =>
		{
			var row = this.connection.Find<KnownCharacterRow>((long)contentId);
			if (row == null)
			{
				return;
			}

			row.LookupState = (int)NearbyLookupState.Pending;
			row.LookupErrorMessage = null;
			row.DueAt = UtcTimestamp.ToStored(dueAtUtc);
			row.OverrideLodestoneId = (long)lodestoneId;
			this.connection.Update(row);
		});

	public void QueueRefetch(ulong contentId) =>
		this.Write(() =>
		{
			var row = this.connection.Find<KnownCharacterRow>((long)contentId);
			if (row is not { LookupState: (int)NearbyLookupState.Found, LodestoneId: not null })
			{
				return;
			}

			row.LookupState = (int)NearbyLookupState.Pending;
			row.DueAt = null;
			this.connection.Update(row);
		});

	public IReadOnlyList<KnownCharacter> GetPending(int limit) =>
		this.Read<IReadOnlyList<KnownCharacter>>(
			() =>
			{
				var prioritized = this.connection.Query<KnownCharacterRow>(
					CharacterDirectory.PendingQuery +
					"AND DueAt IS NOT NULL ORDER BY DueAt, FirstSeenAt LIMIT ?",
					limit);

				var remainingLimit = limit - prioritized.Count;
				if (remainingLimit <= 0)
				{
					return prioritized.Select(ToKnownCharacter).ToArray();
				}

				var remainder = this.connection.Query<KnownCharacterRow>(
					CharacterDirectory.PendingQuery +
					"AND DueAt IS NULL ORDER BY FirstSeenAt LIMIT ?",
					remainingLimit);

				return prioritized.Concat(remainder).Select(ToKnownCharacter).ToArray();
			},
			Array.Empty<KnownCharacter>());

	public bool HasHiddenWithFreeCompanyTag(
		string freeCompanyTag, uint homeWorldId, ulong excludedContentId) =>
		this.Read(
			() => this.connection.QueryScalars<long>(
				"SELECT ContentId FROM KnownCharacters INDEXED BY KnownCharacters_HiddenTag " +
				$"WHERE {CharacterDirectory.HiddenIndexFilter} " +
				"AND FreeCompanyTag = ? AND HomeWorldId = ? AND ContentId != ? LIMIT 1",
				freeCompanyTag, (long)homeWorldId, (long)excludedContentId).Count > 0,
			false);

	public IReadOnlyList<KnownCharacter> GetAllWithFreeCompanyTag() =>
		this.Read<IReadOnlyList<KnownCharacter>>(
			() => this.connection
				.Query<KnownCharacterRow>(
					"SELECT * FROM KnownCharacters WHERE FreeCompanyTag <> '' " +
					$"AND LookupState <> {(int)NearbyLookupState.Transferred}")
				.Select(ToKnownCharacter)
				.ToArray(),
			Array.Empty<KnownCharacter>());

	public void RecordNameHistory(ulong contentId, string name, string homeWorldName, DateTime seenUntilUtc) =>
		this.nameHistory.RecordNameHistory(contentId, name, homeWorldName, seenUntilUtc);

	public void RecordPastName(
		ulong contentId, string name, string homeWorldName, DateTime seenUntilUtc) =>
		this.nameHistory.RecordPastName(contentId, name, homeWorldName, seenUntilUtc);

	public IReadOnlyList<(ulong LodestoneId, string HomeWorldName)> GetNamedHistoryWorlds() =>
		this.nameHistory.GetNamedWorldsByLodestoneId(null);

	public IReadOnlyList<(ulong LodestoneId, string HomeWorldName)> GetNamedHistoryWorlds(
		IReadOnlyCollection<ulong> lodestoneIds) =>
		lodestoneIds
			.Select(id => (long)id)
			.Distinct()
			.Chunk(BulkQueryBatchSize)
			.SelectMany(chunk => this.nameHistory.GetNamedWorldsByLodestoneId(chunk))
			.ToArray();

	public IReadOnlyDictionary<ulong, IReadOnlyList<NameHistoryEntry>> GetNameHistories(
		IEnumerable<ulong> contentIds) =>
		contentIds
			.Select(id => (long)id)
			.Distinct()
			.Chunk(BulkQueryBatchSize)
			.SelectMany(chunk => this.nameHistory.GetNameHistories(chunk))
			.GroupBy(row => row.ContentId, row => row.Entry)
			.ToDictionary(
				group => group.Key, group => (IReadOnlyList<NameHistoryEntry>)group.ToArray());

	public void Dispose() => this.storeLock.Close(this.connection.Dispose);

	#endregion

	#region Private Implementation

	private T Read<T>(Func<T> body, T whenClosed) => this.storeLock.Read(body, whenClosed);

	private void Write(Action body) => this.storeLock.Write(body);

	private void WriteAssigning(Action<List<ulong>> body)
	{
		var assigned = new List<ulong>();
		this.Write(() => body(assigned));
		if (assigned.Count > 0)
		{
			this.LodestoneIdsAssigned?.Invoke(assigned);
		}
	}

	private KnownCharacter? QueryFirst(string sql, params object[] args) =>
		this.connection
			.Query<KnownCharacterRow>(sql, args)
			.Select(ToKnownCharacter)
			.FirstOrDefault();

	private KnownCharacter? FindActiveHolder(
		string name, uint homeWorldId, ulong exceptContentId) =>
		this.QueryFirst(
			"SELECT * FROM KnownCharacters WHERE Name = ? AND HomeWorldId = ? AND ContentId != ? " +
			$"AND {CharacterDirectory.ActiveFilter} LIMIT 1",
			name, (long)homeWorldId, (long)exceptContentId);

	private IReadOnlyList<ulong> FindOtherHolders(ulong lodestoneId, ulong contentId, int limit) =>
		this.connection
			.QueryScalars<long>(
				"SELECT ContentId FROM KnownCharacters WHERE LodestoneId = ? AND ContentId != ? " +
				"LIMIT ?",
				(long)lodestoneId, (long)contentId, limit)
			.Select(id => (ulong)id)
			.ToArray();

	private void ReleaseHolders(
		List<ulong> assigned, IReadOnlyList<ulong> holders, DateTime nowUtc)
	{
		foreach (var holder in holders)
		{
			this.SetLookupResultRow(
				assigned, holder, null, NearbyLookupState.Pending, null, false, nowUtc);
		}
	}

	private bool IsOverrideChanged(KnownCharacter? lookedUp) =>
		lookedUp != null &&
		this.connection.Find<KnownCharacterRow>((long)lookedUp.Data.ContentId) is { } row &&
		row.OverrideLodestoneId != (long?)lookedUp.OverrideLodestoneId;

	private void SetLookupResultRow(
		List<ulong> assigned, ulong contentId, ulong? lodestoneId, NearbyLookupState state,
		string? errorMessage, bool clearOverride, DateTime? dueAtUtc)
	{
		var row = this.connection.Find<KnownCharacterRow>((long)contentId);
		if (row == null)
		{
			return;
		}

		var isRetriableFailure = state == NearbyLookupState.Pending && errorMessage != null;
		row.ConsecutiveFailureCount = isRetriableFailure ? row.ConsecutiveFailureCount + 1 : 0;

		if (lodestoneId is { } newId && row.LodestoneId != (long)newId)
		{
			assigned.Add(newId);
		}

		row.LodestoneId = lodestoneId.HasValue ? (long)lodestoneId.Value : null;
		var newState = isRetriableFailure &&
			row.ConsecutiveFailureCount >= MaxConsecutiveLookupFailures
				? NearbyLookupState.Error
				: state;
		row.LookupState = (int)newState;
		row.LookupErrorMessage = errorMessage;
		if (dueAtUtc.HasValue)
		{
			row.DueAt = UtcTimestamp.ToStored(dueAtUtc.Value);
		}
		else if (newState is NearbyLookupState.NotFound or NearbyLookupState.AccessRestricted
			or NearbyLookupState.Deleted or NearbyLookupState.Error)
		{
			row.DueAt =
				UtcTimestamp.ToStored(DateTime.UtcNow + CharacterDirectory.RecheckCooldown);
		}
		else if (newState is NearbyLookupState.Found or NearbyLookupState.Transferred)
		{
			row.DueAt = null;
		}

		if (clearOverride)
		{
			row.OverrideLodestoneId = null;
		}

		this.connection.Update(row);
	}

	private void UpsertSnapshotRow(
		PlayerLocalData data, DateTime lastSeenUtc, bool freeCompanyTagShown)
	{
		var existing = this.connection.Find<KnownCharacterRow>((long)data.ContentId);
		var seenAt = UtcTimestamp.ToStored(lastSeenUtc);
		if (existing != null && seenAt < existing.LastSeenAt)
		{
			if (seenAt < existing.FirstSeenAt)
			{
				existing.FirstSeenAt = seenAt;
				this.connection.Update(existing);
			}

			return;
		}

		var isBackFromTransfer = existing is { LookupState: (int)NearbyLookupState.Transferred } &&
			(!string.Equals(existing.Name, data.Name, StringComparison.OrdinalIgnoreCase) ||
				existing.HomeWorldId != data.HomeWorldId ||
				this.FindActiveHolder(data.Name, data.HomeWorldId, data.ContentId) == null);
		var keepsStoredTag = existing != null && existing.HomeWorldId == data.HomeWorldId &&
			data.FreeCompanyTag == null && !freeCompanyTagShown;
		var row = existing ?? new KnownCharacterRow
		{
			ContentId = (long)data.ContentId,
			LookupState = (int)NearbyLookupState.Pending,
			FirstSeenAt = seenAt,
		};

		row.Name = data.Name;
		row.HomeWorldId = data.HomeWorldId;
		row.CurrentWorldId = data.CurrentWorldId;
		row.JobId = data.JobId;
		row.Level = data.Level;
		if (!keepsStoredTag)
		{
			row.FreeCompanyTag = data.FreeCompanyTag;
		}

		row.TitleId = data.TitleId;
		row.TerritoryId = data.TerritoryId;
		row.Customize = CustomizeEncoding.ToStored(data.Customize);
		row.LastSeenAt = seenAt;
		row.FirstSeenAt = Math.Min(row.FirstSeenAt, seenAt);

		if (isBackFromTransfer ||
			(existing != null && CharacterDirectory.IsRecheckDue(existing, lastSeenUtc)))
		{
			row.LookupState = (int)NearbyLookupState.Pending;
			row.DueAt = null;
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

	private static void CreateQueryIndexes(SQLiteConnection connection)
	{
		connection.Execute(
			"CREATE INDEX IF NOT EXISTS KnownCharacters_Queue " +
			"ON KnownCharacters (DueAt, FirstSeenAt) " +
			$"WHERE {CharacterDirectory.QueueIndexFilter}");
		connection.Execute(
			"CREATE INDEX IF NOT EXISTS KnownCharacters_HiddenTag " +
			"ON KnownCharacters (FreeCompanyTag, HomeWorldId) " +
			$"WHERE {CharacterDirectory.HiddenIndexFilter}");
		connection.Execute(
			"CREATE INDEX IF NOT EXISTS KnownCharacters_LastName " +
			"ON KnownCharacters (substr(Name, instr(Name, ' ') + 1) COLLATE NOCASE)");
	}

	private static bool IsRecheckDue(KnownCharacterRow row, DateTime seenUtc) =>
		(row.LookupState is (int)NearbyLookupState.NotFound
			or (int)NearbyLookupState.AccessRestricted or (int)NearbyLookupState.Deleted
			or (int)NearbyLookupState.Error) &&
		(row.DueAt == null || row.DueAt <= UtcTimestamp.ToStored(seenUtc));

	internal static KnownCharacter ToKnownCharacter(KnownCharacterRow row) => new(
		new PlayerLocalData(
			row.Name,
			(uint)row.HomeWorldId,
			(ulong)row.ContentId,
			(uint)row.JobId,
			row.Level,
			row.FreeCompanyTag,
			(uint)row.TitleId,
			(uint)row.TerritoryId,
			(uint)row.CurrentWorldId,
			CustomizeEncoding.FromStored(row.Customize)),
		UtcTimestamp.FromStored(row.LastSeenAt),
		row.LodestoneId.HasValue ? (ulong)row.LodestoneId.Value : null,
		(NearbyLookupState)row.LookupState,
		row.LookupErrorMessage,
		row.DueAt is { } dueAt ? UtcTimestamp.FromStored(dueAt) : null,
		row.OverrideLodestoneId.HasValue ? (ulong)row.OverrideLodestoneId.Value : null);

	#endregion

	#region Row Types

	[Table("KnownCharacters")]
	internal sealed class KnownCharacterRow
	{
		[PrimaryKey]
		public long ContentId { get; set; }

		[Collation("NOCASE")]
		[Indexed("KnownCharacters_Name_HomeWorldId", 1)]
		public string Name { get; set; } = string.Empty;

		[Indexed("KnownCharacters_Name_HomeWorldId", 2)]
		public long HomeWorldId { get; set; }
		public long CurrentWorldId { get; set; }
		public long JobId { get; set; }
		public int Level { get; set; }
		public string? FreeCompanyTag { get; set; }
		public long TitleId { get; set; }
		public long TerritoryId { get; set; }
		public byte[]? Customize { get; set; }

		[Indexed("KnownCharacters_LookupState_LastSeenAt", 2)]
		public long LastSeenAt { get; set; }
		public long FirstSeenAt { get; set; }

		[Indexed]
		public long? LodestoneId { get; set; }

		[Indexed("KnownCharacters_LookupState_LastSeenAt", 1)]
		public int LookupState { get; set; } = (int)NearbyLookupState.Pending;
		public string? LookupErrorMessage { get; set; }
		public long? DueAt { get; set; }
		public long? OverrideLodestoneId { get; set; }
		public int ConsecutiveFailureCount { get; set; }
	}

	#endregion
}

public sealed record DirectoryTier(
	IReadOnlyList<NearbyLookupState> States,
	bool HasLodestoneId,
	IReadOnlyCollection<ulong> ExcludedContentIds,
	IReadOnlyCollection<ulong> ExcludedLodestoneIds);

public sealed class DirectoryPages(SQLiteConnection connection, StoreLock storeLock)
{
	private const string NewestFirst = " ORDER BY LastSeenAt DESC, ContentId DESC";

	public int CountTier(DirectoryTier tier) =>
		this.Read(
			() =>
			{
				var (condition, args) = DirectoryPages.TierCondition(tier, filter: null);
				return connection.ExecuteScalar<int>(
					"SELECT COUNT(*) FROM KnownCharacters " +
					$"WHERE LookupState IN ({DirectoryPages.StateList(tier)}){condition}",
					args);
			},
			0);

	public int CountNameMatches(string filter) =>
		this.Read(
			() => NameFilter.CountCapped(connection, "KnownCharacters", filter), 0);

	public int CountMatches(DirectoryTier tier, string filter) =>
		this.Read(
			() =>
			{
				var (sql, args) = DirectoryPages.CollectQuery(tier, filter, "COUNT(*)");
				return connection.ExecuteScalar<int>(sql, args);
			},
			0);

	public IReadOnlyList<KnownCharacter> GetPage(
		DirectoryTier tier, string? filter, bool collect, int offset, int limit) =>
		this.Read<IReadOnlyList<KnownCharacter>>(
			() =>
			{
				var (sql, args) = filter != null && collect
					? DirectoryPages.CollectQuery(tier, filter, "*")
					: DirectoryPages.WalkQuery(tier, filter);
				return connection
					.Query<CharacterDirectory.KnownCharacterRow>(
						sql + NewestFirst + " LIMIT ? OFFSET ?", [.. args, limit, offset])
					.Select(CharacterDirectory.ToKnownCharacter)
					.ToArray();
			},
			Array.Empty<KnownCharacter>());

	private static (string Sql, object[] Args) WalkQuery(DirectoryTier tier, string? filter)
	{
		var (condition, args) = DirectoryPages.TierCondition(tier, filter);
		var arms = tier.States.Select(state =>
			"SELECT * FROM KnownCharacters INDEXED BY KnownCharacters_LookupState_LastSeenAt " +
			$"WHERE LookupState = {(int)state}{condition}");
		return (string.Join(" UNION ALL ", arms), tier.States.SelectMany(_ => args).ToArray());
	}

	private static (string Sql, object[] Args) CollectQuery(
		DirectoryTier tier, string filter, string columns)
	{
		var (condition, args) = DirectoryPages.TierCondition(tier, filter: null);
		return (
			// Terms manually disqualified for use with indexes by a unary + operator
			// https://sqlite.org/optoverview.html#disqualifying_where_clause_terms_using_unary_
			$"SELECT {columns} FROM KnownCharacters WHERE ContentId IN " +
			$"({NameFilter.Candidates("KnownCharacters", "ContentId")}) " +
			$"AND +LookupState IN ({DirectoryPages.StateList(tier)}){condition}",
			[.. NameFilter.RangeArgs(filter), .. NameFilter.RangeArgs(filter), .. args]);
	}

	private static (string Sql, object[] Args) TierCondition(DirectoryTier tier, string? filter)
	{
		var sql = filter != null ? " AND " + NameFilter.EitherRange("") : string.Empty;
		var args = new List<object>(filter != null ? NameFilter.EitherArgs(filter) : []);
		sql += tier.HasLodestoneId ? " AND LodestoneId IS NOT NULL" : " AND LodestoneId IS NULL";

		if (tier.ExcludedContentIds.Count > 0)
		{
			sql += " AND ContentId NOT IN " +
				$"({SqlText.Placeholders(tier.ExcludedContentIds.Count)})";
			args.AddRange(tier.ExcludedContentIds.Select(id => (object)(long)id));
		}

		if (tier.ExcludedLodestoneIds.Count > 0)
		{
			sql += " AND (LodestoneId IS NULL OR LodestoneId NOT IN " +
				$"({SqlText.Placeholders(tier.ExcludedLodestoneIds.Count)}))";
			args.AddRange(tier.ExcludedLodestoneIds.Select(id => (object)(long)id));
		}

		return (sql, args.ToArray());
	}

	private static string StateList(DirectoryTier tier) =>
		string.Join(", ", tier.States.Select(state => (int)state));

	private T Read<T>(Func<T> body, T whenClosed) => storeLock.Read(body, whenClosed);
}
