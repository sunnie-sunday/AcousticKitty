// SPDX-License-Identifier: GPL-3.0-or-later
// SPDX-FileCopyrightText: 2026 https://echo-unvaulted.net
// SPDX-FileType: SOURCE
// SPDX-FileContributor: Contributions by /xivg/

using System;
using System.Collections.Generic;
using System.Linq;
using AcousticKitty.Common;
using SQLite;

namespace AcousticKitty.Lodestone;

public sealed record AvatarWorldProbe(
	ulong LodestoneId, string? Name, uint? HomeWorldId, string? AvatarUrlHash);

public sealed record AvatarWorld(ulong LodestoneId, uint HomeWorldId, DateTime FoundAtUtc);

public sealed class AvatarWorldStore
{
	private const int BulkQueryBatchSize = 500;

	private readonly SQLiteConnection connection;
	private readonly StoreLock storeLock;

	internal AvatarWorldStore(SQLiteConnection connection, StoreLock storeLock)
	{
		this.connection = connection;
		this.storeLock = storeLock;
		this.connection.Execute(
			"CREATE TABLE IF NOT EXISTS \"AvatarWorlds\" (" +
			"\"LodestoneId\" integer not null, \"HomeWorldId\" integer not null, " +
			"\"FoundAt\" integer not null, " +
			"primary key (\"LodestoneId\", \"HomeWorldId\")) WITHOUT ROWID");
		this.connection.Execute(
			"CREATE TABLE IF NOT EXISTS \"AvatarWorldProbes\" (" +
			"\"LodestoneId\" integer primary key not null, \"QueuedAt\" integer not null, " +
			"\"Failures\" integer not null default 0, \"DoneAt\" integer)");
		this.connection.Execute(
			"CREATE INDEX IF NOT EXISTS AvatarWorldProbes_Pending " +
			"ON AvatarWorldProbes (QueuedAt) WHERE DoneAt IS NULL");
	}

	public event Action? ProbeQueued;

	public AvatarWorldProbe? GetNextProbe() =>
		this.Read(
			() => this.connection
				.Query<ProbeRow>(
					"SELECT p.LodestoneId, r.Name, r.HomeWorldId, r.AvatarUrlHash " +
					"FROM AvatarWorldProbes p INDEXED BY AvatarWorldProbes_Pending " +
					"LEFT JOIN ResolvedCharacters r ON r.LodestoneId = p.LodestoneId " +
					"WHERE p.DoneAt IS NULL ORDER BY p.QueuedAt, p.LodestoneId LIMIT 1")
				.Select(row => new AvatarWorldProbe(
					(ulong)row.LodestoneId, row.Name, (uint?)row.HomeWorldId,
					AvatarHashes.FromStored(row.AvatarUrlHash)))
				.FirstOrDefault(),
			null);

	public IReadOnlySet<uint> GetKnownWorlds(ulong lodestoneId) =>
		this.Read<IReadOnlySet<uint>>(
			() => this.connection
				.QueryScalars<long>(
					"SELECT HomeWorldId FROM AvatarWorlds WHERE LodestoneId = ? " +
					"UNION SELECT HomeWorldId FROM LodestoneNames WHERE LodestoneId = ?",
					(long)lodestoneId, (long)lodestoneId)
				.Select(id => (uint)id)
				.ToHashSet(),
			new HashSet<uint>());

	public IReadOnlyList<AvatarWorld> GetWorlds(IReadOnlyCollection<ulong> lodestoneIds) =>
		lodestoneIds.Distinct().Chunk(BulkQueryBatchSize)
			.SelectMany(chunk => this.Read(
				() => this.connection
					.Query<WorldRow>(
						"SELECT LodestoneId, HomeWorldId, FoundAt FROM AvatarWorlds " +
						$"WHERE LodestoneId IN ({SqlText.Placeholders(chunk.Length)})",
						chunk.Select(id => (object)(long)id).ToArray())
					.Select(row => new AvatarWorld(
						(ulong)row.LodestoneId, (uint)row.HomeWorldId,
						UtcTimestamp.FromStored(row.FoundAt)))
					.ToArray(),
				Array.Empty<AvatarWorld>()))
			.ToArray();

	public void RecordWorld(ulong lodestoneId, uint homeWorldId, DateTime foundAtUtc) =>
		this.Write(() => this.connection.Execute(
			"INSERT OR IGNORE INTO AvatarWorlds (LodestoneId, HomeWorldId, FoundAt) " +
			"VALUES (?, ?, ?)",
			(long)lodestoneId, (long)homeWorldId, UtcTimestamp.ToStored(foundAtUtc)));

	public void FinishProbe(ulong lodestoneId, DateTime doneAtUtc) =>
		this.Write(() => this.connection.Execute(
			"UPDATE AvatarWorldProbes SET DoneAt = ? WHERE LodestoneId = ?",
			UtcTimestamp.ToStored(doneAtUtc), (long)lodestoneId));

	public void RequeueProbe(ulong lodestoneId, DateTime queuedAtUtc) =>
		this.Write(() => this.connection.Execute(
			"UPDATE AvatarWorldProbes SET QueuedAt = ? WHERE LodestoneId = ? AND DoneAt IS NULL",
			UtcTimestamp.ToStored(queuedAtUtc), (long)lodestoneId));

	public int CountFailedRun(ulong lodestoneId, DateTime queuedAtUtc) =>
		this.Read(
			() => this.connection.ExecuteScalar<int>(
				"UPDATE AvatarWorldProbes SET Failures = Failures + 1, QueuedAt = ? " +
				"WHERE LodestoneId = ? AND DoneAt IS NULL RETURNING Failures",
				UtcTimestamp.ToStored(queuedAtUtc), (long)lodestoneId),
			0);

	public void DropProbe(ulong lodestoneId) =>
		this.Write(() => this.connection.Execute(
			"DELETE FROM AvatarWorldProbes WHERE LodestoneId = ?", (long)lodestoneId));

	internal bool QueueProbe(ulong lodestoneId, DateTime queuedAtUtc) =>
		this.connection.Execute(
			"INSERT OR IGNORE INTO AvatarWorldProbes (LodestoneId, QueuedAt) VALUES (?, ?)",
			(long)lodestoneId, UtcTimestamp.ToStored(queuedAtUtc)) > 0;

	internal void Delete(ulong lodestoneId)
	{
		this.connection.Execute(
			"DELETE FROM AvatarWorlds WHERE LodestoneId = ?", (long)lodestoneId);
		this.connection.Execute(
			"DELETE FROM AvatarWorldProbes WHERE LodestoneId = ?", (long)lodestoneId);
	}

	internal void NotifyProbeQueued() => this.ProbeQueued?.Invoke();

	private T Read<T>(Func<T> body, T whenClosed) => this.storeLock.Read(body, whenClosed);

	private void Write(Action body) => this.storeLock.Write(body);

	private sealed class ProbeRow
	{
		public long LodestoneId { get; set; }
		public string? Name { get; set; }
		public long? HomeWorldId { get; set; }
		public byte[]? AvatarUrlHash { get; set; }
	}

	private sealed class WorldRow
	{
		public long LodestoneId { get; set; }
		public long HomeWorldId { get; set; }
		public long FoundAt { get; set; }
	}
}
