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

		long world = worldId;
		return this.Read<IReadOnlyList<(ulong, string)>>(
			() =>
			{
				var result = new List<(ulong, string)>();
				foreach (var tag in this.connection.Table<FreeCompanyTagRow>()
					.Where(row => row.Tag == freeCompanyTag && row.WorldId == world)
					.OrderByDescending(row => row.LastSeenAt)
					.ThenByDescending(row => row.Id)
					.ToList())
				{
					if (this.connection.Find<FreeCompanyRow>(tag.FreeCompanyId) is { } freeCompany)
					{
						result.Add(((ulong)tag.FreeCompanyId, freeCompany.Name));
					}
				}

				return result;
			},
			Array.Empty<(ulong, string)>());
	}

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
		else if (existing.Name != name)
		{
			existing.Name = name;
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
		var existing = this.connection.Table<FreeCompanyTagRow>()
			.Where(row => row.Tag == tag && row.WorldId == worldId &&
				row.FreeCompanyId == freeCompanyId)
			.FirstOrDefault();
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
