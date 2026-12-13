// SPDX-License-Identifier: GPL-3.0-or-later
// SPDX-FileCopyrightText: 2026 https://echo-unvaulted.net
// SPDX-FileType: SOURCE
// SPDX-FileContributor: Contributions by /xivg/

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading.Tasks;
using AcousticKitty.Character;
using AcousticKitty.Lodestone;
using Dalamud.Plugin.Services;

namespace AcousticKitty.Common;

public sealed record DatabaseEntryViewModel(
	string RowKey,
	string Name,
	string World,
	bool IsPinned,
	Lazy<LodestoneProfile>? Profile,
	DateTime? ProfileParsedAtUtc,
	PlayerLocalData? CharacterData,
	DateTime? CharacterDataAsOfUtc,
	string? AvatarUrlHash = null,
	string? DataCenter = null,
	IReadOnlyList<NameHistoryEntry>? NameHistory = null,
	bool IsConflicted = false,
	NearbyLookupState? LookupState = null,
	DateTime? DueAtUtc = null);

public sealed record DatabasePageRequest(string Filter, int Page, int Generation);

public sealed record DatabasePage(
	IReadOnlyList<DatabaseEntryViewModel> Rows,
	int Page,
	int? TotalPages,
	bool HasNext,
	int? Count,
	int Generation)
{
	public static readonly DatabasePage Empty =
		new(Array.Empty<DatabaseEntryViewModel>(), 0, 1, false, null, -1);
}

public sealed class DatabasePageSource(
	string label, Func<DatabasePageRequest, DatabasePage, DatabasePage> load, IPluginLog log)
{
	private readonly object sync = new();
	private DatabasePageRequest? wanted;
	private DatabasePageRequest? loaded;
	private volatile bool isLoading;
	private volatile DatabasePage current = DatabasePage.Empty;

	public DatabasePage Current => this.current;

	public bool IsLoading => this.isLoading;

	public void Request(string filter, int page, bool refresh)
	{
		lock (this.sync)
		{
			var generation = (this.wanted?.Generation ?? 0) + (refresh ? 1 : 0);
			this.wanted = new DatabasePageRequest(filter, Math.Max(0, page), generation);
			if (this.isLoading || this.wanted == this.loaded)
			{
				return;
			}

			this.isLoading = true;
		}

		_ = Task.Run(this.LoadWanted);
	}

	private void LoadWanted()
	{
		while (true)
		{
			DatabasePageRequest request;
			lock (this.sync)
			{
				if (this.wanted == this.loaded)
				{
					this.isLoading = false;
					return;
				}

				request = this.wanted!;
			}

			var stopwatch = Stopwatch.StartNew();
			try
			{
				this.current = load(request, this.current);
				log.Verbose(
					$"Loaded Database {label} page {this.current.Page + 1} " +
					$"(filter \"{request.Filter}\") in {stopwatch.ElapsedMilliseconds} ms.");
			}
			catch (Exception ex)
			{
				log.Error(ex, $"Failed to load the Database {label} tab.");
			}

			lock (this.sync)
			{
				this.loaded = request;
			}
		}
	}
}
