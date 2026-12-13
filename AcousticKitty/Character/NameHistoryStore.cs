// SPDX-License-Identifier: GPL-3.0-or-later
// SPDX-FileCopyrightText: 2026 https://echo-unvaulted.net
// SPDX-FileType: SOURCE
// SPDX-FileContributor: Contributions by /xivg/

using System;
using System.Collections.Generic;
using System.Linq;
using AcousticKitty.Common;
using SQLite;

namespace AcousticKitty.Character;

internal sealed partial class NameHistoryStore
{
	private readonly SQLiteConnection connection;
	private readonly StoreLock storeLock;

	public NameHistoryStore(SQLiteConnection connection, StoreLock storeLock)
	{
		this.connection = connection;
		this.storeLock = storeLock;
		this.connection.CreateTable<NameHistoryRow>();
	}

	public void RecordNameHistory(
		ulong contentId, string name, string homeWorldName, DateTime seenUntilUtc) =>
		this.Write(() => this.connection.Insert(new NameHistoryRow
		{
			ContentId = (long)contentId,
			Name = name,
			HomeWorldName = homeWorldName,
			SeenUntil = UtcTimestamp.ToStored(seenUntilUtc),
		}));

	public void RecordPastName(
		ulong contentId, string name, string homeWorldName, DateTime seenUntilUtc) =>
		this.Write(() =>
		{
			var seenUntil = UtcTimestamp.ToStored(seenUntilUtc);
			var existing = this.connection
				.Query<NameHistoryRow>(
					"SELECT * FROM NameHistory WHERE ContentId = ? AND Name = ? " +
					"AND HomeWorldName = ? ORDER BY Id DESC LIMIT 1",
					(long)contentId, name, homeWorldName)
				.FirstOrDefault();
			if (existing == null)
			{
				this.connection.Insert(new NameHistoryRow
				{
					ContentId = (long)contentId,
					Name = name,
					HomeWorldName = homeWorldName,
					SeenUntil = seenUntil,
				});
			}
			else if (existing.SeenUntil < seenUntil)
			{
				existing.SeenUntil = seenUntil;
				this.connection.Update(existing);
			}
		});

	public IReadOnlyList<string> GetHistoryWorldNames(ulong contentId) =>
		this.Read<IReadOnlyList<string>>(
			() => this.connection.QueryScalars<string>(
				"SELECT HomeWorldName FROM NameHistory WHERE ContentId = ?", (long)contentId),
			Array.Empty<string>());

	public IReadOnlyList<(ulong ContentId, NameHistoryEntry Entry)> GetNameHistories(
		IReadOnlyList<long> contentIds) =>
		this.Read<IReadOnlyList<(ulong ContentId, NameHistoryEntry Entry)>>(
			() => this.connection
				.Query<NameHistoryRow>(
					"SELECT * FROM NameHistory WHERE ContentId IN " +
					$"({SqlText.Placeholders(contentIds.Count)}) " +
					"ORDER BY SeenUntil DESC, Id DESC",
					contentIds.Select(id => (object)id).ToArray())
				.Select(row => ((ulong)row.ContentId, new NameHistoryEntry(
					row.Name, row.HomeWorldName, UtcTimestamp.FromStored(row.SeenUntil))))
				.ToArray(),
			Array.Empty<(ulong, NameHistoryEntry)>());

	public IReadOnlyList<(ulong LodestoneId, string HomeWorldName)> GetNamedWorldsByLodestoneId(
		IReadOnlyList<long>? lodestoneIds) =>
		this.Read<IReadOnlyList<(ulong LodestoneId, string HomeWorldName)>>(
			() => this.connection
				.Query<LodestoneWorldRow>(
					"SELECT DISTINCT k.LodestoneId, h.HomeWorldName FROM NameHistory h " +
					"JOIN KnownCharacters k ON k.ContentId = h.ContentId " +
					"WHERE h.Name <> '' AND " + (lodestoneIds == null
						? "k.LodestoneId IS NOT NULL"
						: $"k.LodestoneId IN ({SqlText.Placeholders(lodestoneIds.Count)})"),
					lodestoneIds?.Select(id => (object)id).ToArray() ?? [])
				.Select(row => ((ulong)row.LodestoneId, row.HomeWorldName))
				.ToArray(),
			Array.Empty<(ulong, string)>());

	private T Read<T>(Func<T> body, T whenClosed) => this.storeLock.Read(body, whenClosed);

	private void Write(Action body) => this.storeLock.Write(body);

	private sealed class LodestoneWorldRow
	{
		public long LodestoneId { get; set; }
		public string HomeWorldName { get; set; } = string.Empty;
	}

	[Table("NameHistory")]
	private sealed class NameHistoryRow
	{
		[PrimaryKey]
		[AutoIncrement]
		public int Id { get; set; }

		[Indexed]
		public long ContentId { get; set; }
		public string Name { get; set; } = string.Empty;
		public string HomeWorldName { get; set; } = string.Empty;
		public long SeenUntil { get; set; }
	}
}
