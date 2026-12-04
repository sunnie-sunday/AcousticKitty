// SPDX-License-Identifier: GPL-3.0-or-later
// SPDX-FileCopyrightText: 2026 https://echo-unvaulted.net
// SPDX-FileType: SOURCE
// SPDX-FileContributor: Contributions by /xivg/

using System;
using System.Collections.Generic;
using System.Linq;
using AcousticKitty.Character;
using AcousticKitty.Common;
using Dalamud.Plugin.Services;
using SQLite;

namespace AcousticKitty.Lodestone;

public readonly record struct FreeCompanyTagSighting(
	string Tag, uint WorldId, ulong FreeCompanyId, DateTime SeenUtc)
{
	public static FreeCompanyTagSighting? From(
		KnownCharacter known, ulong? freeCompanyId, IDataManager dataManager) =>
		known.Data.FreeCompanyTag is { Length: > 0 } tag && freeCompanyId is { } id &&
		GameDataResolver.IsFreeCompanyTagShown(dataManager, known.Data)
			? new FreeCompanyTagSighting(tag, known.Data.HomeWorldId, id, known.LastSeenUtc)
			: null;
}

public sealed class FreeCompanyStore
{
	private readonly SQLiteConnection connection;
	private readonly object gate;
	private readonly Func<bool> isDisposed;

	internal FreeCompanyStore(SQLiteConnection connection, object gate, Func<bool> isDisposed)
	{
		this.connection = connection;
		this.gate = gate;
		this.isDisposed = isDisposed;
		this.connection.CreateTable<FreeCompanyRow>();
		this.connection.CreateTable<FreeCompanyTagRow>();
	}

	public IReadOnlyList<bool> RecordTags(IReadOnlyList<FreeCompanyTagSighting> sightings)
	{
		var learned = new bool[sightings.Count];
		if (sightings.Count == 0)
		{
			return learned;
		}

		this.Write(() => this.connection.RunInTransaction(() =>
		{
			for (var i = 0; i < sightings.Count; i++)
			{
				learned[i] = this.UpsertTag(sightings[i]);
			}
		}));
		return learned;
	}

	public IReadOnlyList<(ulong FreeCompanyId, string FreeCompanyName)> GetFreeCompanies(
		string? freeCompanyTag, uint worldId)
	{
		if (string.IsNullOrEmpty(freeCompanyTag))
		{
			return Array.Empty<(ulong, string)>();
		}

		return this.Read<IReadOnlyList<(ulong, string)>>(
			() => this.connection
				.Query<FreeCompanyRow>(
					"SELECT f.FreeCompanyId, f.Name FROM FreeCompanyTags t " +
					"JOIN FreeCompanies f ON f.FreeCompanyId = t.FreeCompanyId " +
					"WHERE t.Tag = ? AND t.WorldId = ? AND f.DisbandedAt IS NULL " +
					"ORDER BY t.LastSeenAt DESC, t.Id DESC",
					freeCompanyTag, (long)worldId)
				.Select(row => ((ulong)row.FreeCompanyId, row.Name))
				.ToArray(),
			Array.Empty<(ulong, string)>());
	}

	public bool IsRosterFetchDue(ulong freeCompanyId, DateTime nowUtc) =>
		this.Read(
			() => this.connection.Find<FreeCompanyRow>((long)freeCompanyId) is not { } row ||
				(row.DisbandedAt == null && (row.LastRosterFetchedAt is not { } fetchedAt ||
					UtcTimestamp.FromStored(fetchedAt) + CharacterDirectory.RecheckCooldown <=
						nowUtc)),
			false);

	public void RecordRosterFetched(ulong freeCompanyId, string? name, DateTime startedUtc) =>
		this.Write(() =>
		{
			this.SaveFreeCompany(freeCompanyId, name);
			if (this.connection.Find<FreeCompanyRow>((long)freeCompanyId) is not { } row)
			{
				return;
			}

			var startedAt = UtcTimestamp.ToStored(startedUtc);
			if (row.LastRosterFetchedAt is not { } fetchedAt || fetchedAt < startedAt)
			{
				row.LastRosterFetchedAt = startedAt;
				this.connection.Update(row);
			}
		});

	public bool MarkDisbanded(ulong freeCompanyId, DateTime nowUtc)
	{
		var marked = false;
		this.Write(() =>
		{
			if (this.connection.Find<FreeCompanyRow>((long)freeCompanyId) is
				{ DisbandedAt: null } row)
			{
				row.DisbandedAt = UtcTimestamp.ToStored(nowUtc);
				this.connection.Update(row);
				marked = true;
			}
		});
		return marked;
	}

	internal static bool CountsMember(long writtenAt, long? rosterFetchedAt, long? disbandedAt) =>
		(rosterFetchedAt is not { } fetchedAt || writtenAt >= fetchedAt) &&
		(disbandedAt is not { } disbanded || writtenAt >= disbanded);

	internal bool CountsMember(ulong freeCompanyId, long writtenAt) =>
		this.connection.Find<FreeCompanyRow>((long)freeCompanyId) is not { } row ||
		FreeCompanyStore.CountsMember(writtenAt, row.LastRosterFetchedAt, row.DisbandedAt);

	internal void SaveFreeCompany(ulong? freeCompanyId, string? name)
	{
		if (freeCompanyId is not { } id || string.IsNullOrEmpty(name))
		{
			return;
		}

		var existing = this.connection.Find<FreeCompanyRow>((long)id);
		if (existing == null)
		{
			this.connection.Insert(new FreeCompanyRow { FreeCompanyId = (long)id, Name = name });
		}
		else if (existing.Name != name || existing.DisbandedAt != null)
		{
			existing.Name = name;
			existing.DisbandedAt = null;
			this.connection.Update(existing);
		}
	}

	private bool UpsertTag(FreeCompanyTagSighting sighting)
	{
		if (string.IsNullOrEmpty(sighting.Tag) ||
			FreeCompanyIds.HomeWorldId(sighting.FreeCompanyId) != sighting.WorldId)
		{
			return false;
		}

		var tag = sighting.Tag;
		long worldId = sighting.WorldId;
		var freeCompanyId = (long)sighting.FreeCompanyId;
		var seenAt = UtcTimestamp.ToStored(sighting.SeenUtc);
		var existing = this.connection.Query<FreeCompanyTagRow>(
			"SELECT * FROM FreeCompanyTags WHERE Tag = ? AND WorldId = ? AND FreeCompanyId = ?",
			tag, worldId, freeCompanyId).FirstOrDefault();
		if (existing == null)
		{
			this.connection.Insert(new FreeCompanyTagRow
			{
				Tag = tag,
				WorldId = worldId,
				FreeCompanyId = freeCompanyId,
				LastSeenAt = seenAt,
			});
			return true;
		}

		if (existing.LastSeenAt < seenAt)
		{
			existing.LastSeenAt = seenAt;
			this.connection.Update(existing);
		}

		return false;
	}

	private T Read<T>(Func<T> body, T whenDisposed)
	{
		lock (this.gate)
		{
			return this.isDisposed() ? whenDisposed : body();
		}
	}

	private void Write(Action body)
	{
		lock (this.gate)
		{
			if (this.isDisposed())
			{
				return;
			}

			body();
		}
	}

	[Table("FreeCompanies")]
	private sealed class FreeCompanyRow
	{
		[PrimaryKey]
		public long FreeCompanyId { get; set; }

		public string Name { get; set; } = string.Empty;

		public long? LastRosterFetchedAt { get; set; }
		public long? DisbandedAt { get; set; }
	}

	[Table("FreeCompanyTags")]
	private sealed class FreeCompanyTagRow
	{
		private const string TagIndex = "FreeCompanyTags_Tag_WorldId_FreeCompanyId";

		[PrimaryKey]
		[AutoIncrement]
		public long Id { get; set; }

		[Unique(Name = TagIndex, Order = 1)]
		public string Tag { get; set; } = string.Empty;

		[Unique(Name = TagIndex, Order = 2)]
		public long WorldId { get; set; }

		[Unique(Name = TagIndex, Order = 3)]
		public long FreeCompanyId { get; set; }

		public long LastSeenAt { get; set; }
	}
}
