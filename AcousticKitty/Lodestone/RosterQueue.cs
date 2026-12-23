// SPDX-License-Identifier: GPL-3.0-or-later
// SPDX-FileCopyrightText: 2026 https://echo-unvaulted.net
// SPDX-FileType: SOURCE
// SPDX-FileContributor: Contributions by /xivg/

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AcousticKitty.Character;
using AcousticKitty.Common;
using Dalamud.Plugin.Services;

namespace AcousticKitty.Lodestone;

public sealed class RosterQueue : IDisposable
{
	internal const int MaxRosterPages = 11;

	private readonly ILodestoneClient client;
	private readonly FreeCompanyStore freeCompanies;
	private readonly CharacterDirectory characterDirectory;
	private readonly IDataManager dataManager;
	private readonly IPluginLog log;
	private readonly CancellationTokenSource disposalCts = new();
	private readonly object forceSearchGate = new();
	private readonly HashSet<(SocialGroupKind Kind, string GroupId)> forceSearchedGroups = new();
	private readonly SemaphoreSlim forceResolveGate = new(1, 1);
	private readonly object activeRosterFetchesGate = new();
	private readonly List<RosterFetch> activeRosterFetches = new();
	private readonly object switchGate = new();
	private TaskCompletionSource<CancellationToken> running = RosterQueue.NewRunning();
	private CancellationTokenSource? runCts;

	public RosterQueue(
		ILodestoneClient client,
		FreeCompanyStore freeCompanies,
		CharacterDirectory characterDirectory,
		IDataManager dataManager,
		bool start,
		IPluginLog log)
	{
		this.client = client;
		this.freeCompanies = freeCompanies;
		this.characterDirectory = characterDirectory;
		this.dataManager = dataManager;
		this.log = log;
		if (start)
		{
			this.Start();
		}
	}

	public event Action<SocialGroupKind, ulong?, string, IReadOnlyList<MemberListEntry>,
		CancellationToken>? PageFetched;

	public IReadOnlyList<RosterFetch> ActiveRosterFetches
	{
		get
		{
			lock (this.activeRosterFetchesGate)
			{
				return this.activeRosterFetches.ToArray();
			}
		}
	}

	public bool IsRunning
	{
		get
		{
			lock (this.switchGate)
			{
				return this.runCts != null;
			}
		}
	}

	public void Start()
	{
		lock (this.switchGate)
		{
			if (this.runCts != null)
			{
				return;
			}

			this.runCts = new CancellationTokenSource();
			this.running.SetResult(this.runCts.Token);
		}
	}

	public void Stop()
	{
		lock (this.switchGate)
		{
			if (this.runCts == null)
			{
				return;
			}

			this.runCts.Cancel();
			this.runCts = null;
			this.running = RosterQueue.NewRunning();
		}
	}

	internal Task ForceResolveFreeCompanyRosterAsync(ulong freeCompanyId, string freeCompanyName) =>
		this.ForceResolveRosterAsync(
			SocialGroupKind.FreeCompany, freeCompanyId.ToString(CultureInfo.InvariantCulture),
			freeCompanyName);

	internal async Task ForceResolveRosterAsync(
		SocialGroupKind kind, string groupId, string groupName)
	{
		if (this.disposalCts.IsCancellationRequested)
		{
			return;
		}

		var cancellationToken = this.disposalCts.Token;
		lock (this.forceSearchGate)
		{
			if (!this.forceSearchedGroups.Add((kind, groupId)))
			{
				return;
			}
		}

		var knownFreeCompanyId = RosterQueue.ParseFreeCompanyId(kind, groupId);
		if (knownFreeCompanyId is { } skippedId &&
			!this.freeCompanies.IsRosterFetchDue(skippedId, DateTime.UtcNow))
		{
			this.log.Information(
				$"{kind.DisplayName()} {groupName} ({groupId}) skipped: its roster was fetched " +
				"in the last 7 days, or it was disbanded.");
			return;
		}

		var fetch = this.TrackRosterFetch(kind, groupId, groupName);
		try
		{
			while (!await this
				.TryFetchBackgroundRosterAsync(
					kind, groupId, groupName, knownFreeCompanyId, cancellationToken)
				.ConfigureAwait(false))
			{
			}
		}
		catch (OperationCanceledException)
		{
		}
		catch (LodestoneNotFoundException)
		{
			this.MarkDisbanded(kind, groupId, groupName, knownFreeCompanyId);
		}
		catch (LodestoneUnavailableException ex)
		{
			lock (this.forceSearchGate)
			{
				this.forceSearchedGroups.Remove((kind, groupId));
			}

			this.log.Warning(
				$"{kind.DisplayName()} {groupName} ({groupId}) roster interrupted: {ex.Message}");
		}
		catch (Exception ex)
		{
			this.log.Error(ex, $"Failed to fetch the roster of {kind.DisplayName()} {groupName} ({groupId}).");
		}
		finally
		{
			this.UntrackRosterFetch(fetch);
		}
	}

	internal void RecordTagAndBackfill(
		KnownCharacter known, ulong? freeCompanyId, string? freeCompanyName)
	{
		if (FreeCompanyTagSighting.From(known, freeCompanyId, this.dataManager) is { } sighting &&
			this.freeCompanies.RecordTags([sighting])[0] && freeCompanyName != null &&
			this.characterDirectory.HasHiddenWithFreeCompanyTag(
				sighting.Tag, sighting.WorldId, known.Data.ContentId))
		{
			_ = this.ForceResolveFreeCompanyRosterAsync(sighting.FreeCompanyId, freeCompanyName);
		}
	}

	internal void BackfillByTag(KnownCharacter known)
	{
		foreach (var (freeCompanyId, freeCompanyName) in this.freeCompanies.GetFreeCompanies(
			known.Data.FreeCompanyTag, known.Data.HomeWorldId))
		{
			_ = this.ForceResolveFreeCompanyRosterAsync(freeCompanyId, freeCompanyName);
		}
	}

	internal void QueueMemberFreeCompanies(IEnumerable<MemberListEntry> entries)
	{
		var memberFreeCompanies = entries
			.Where(entry => entry.FreeCompanyId is { } id &&
				FreeCompanyIds.HomeWorldId(id) == entry.HomeWorldId)
			.GroupBy(entry => entry.FreeCompanyId!.Value)
			.OrderByDescending(group => group.Count())
			.Select(group => (Id: group.Key, Name: group
				.Select(entry => entry.FreeCompanyName)
				.FirstOrDefault(name => !string.IsNullOrEmpty(name))))
			.ToArray();
		foreach (var (id, name) in memberFreeCompanies)
		{
			_ = this.ForceResolveFreeCompanyRosterAsync(
				id, name ?? id.ToString(CultureInfo.InvariantCulture));
		}
	}

	internal RosterFetch TrackRosterFetch(SocialGroupKind kind, string groupId, string name)
	{
		var fetch = new RosterFetch(kind, groupId, name);
		lock (this.activeRosterFetchesGate)
		{
			this.activeRosterFetches.Add(fetch);
		}

		return fetch;
	}

	internal RosterFetch RenameRosterFetch(RosterFetch fetch, string name)
	{
		var renamed = fetch with { Name = name };
		lock (this.activeRosterFetchesGate)
		{
			var index = this.activeRosterFetches.IndexOf(fetch);
			if (index >= 0)
			{
				this.activeRosterFetches[index] = renamed;
			}
		}

		return renamed;
	}

	internal void UntrackRosterFetch(RosterFetch fetch)
	{
		lock (this.activeRosterFetchesGate)
		{
			this.activeRosterFetches.Remove(fetch);
		}
	}

	internal void RecordRosterFetched(
		SocialGroupKind kind, string groupId, ulong? freeCompanyId, GroupRoster roster,
		DateTime startedUtc)
	{
		if (!roster.IsComplete)
		{
			var name = roster.Header?.Name ?? groupId;
			this.log.Information(
				$"{kind.DisplayName()} {name} ({groupId}) roster cut at {MaxRosterPages} of its " +
				$"{roster.PageCount} pages.");
			return;
		}

		if (freeCompanyId is { } id)
		{
			this.freeCompanies.RecordRosterFetched(id, roster.Header?.Name, startedUtc);
		}
	}

	internal void MarkDisbanded(
		SocialGroupKind kind, string groupId, string groupName, ulong? freeCompanyId)
	{
		var marked =
			freeCompanyId is { } id && this.freeCompanies.MarkDisbanded(id, DateTime.UtcNow);
		this.log.Information(
			$"{kind.DisplayName()} {groupName} ({groupId}) wasn't found on the Lodestone" +
			(marked ? "; marked disbanded." : "."));
	}

	internal static ulong? ParseFreeCompanyId(SocialGroupKind kind, string groupId) =>
		kind == SocialGroupKind.FreeCompany && ulong.TryParse(groupId, out var freeCompanyId)
			? freeCompanyId
			: null;

	public void Dispose()
	{
		this.disposalCts.Cancel();
	}

	private async Task<bool> TryFetchBackgroundRosterAsync(
		SocialGroupKind kind, string groupId, string groupName, ulong? knownFreeCompanyId,
		CancellationToken cancellationToken)
	{
		Task<CancellationToken> running;
		lock (this.switchGate)
		{
			running = this.running.Task;
		}

		var runToken = await running.WaitAsync(cancellationToken).ConfigureAwait(false);
		using var linkedCts =
			CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, runToken);
		var linkedToken = linkedCts.Token;
		try
		{
			await this.forceResolveGate.WaitAsync(linkedToken).ConfigureAwait(false);
			try
			{
				var startedUtc = DateTime.UtcNow;
				var roster = await this.client
					.GetGroupRosterAsync(
						kind, groupId, MaxRosterPages, this.dataManager,
						(pageEntries, header) => this.PageFetched?.Invoke(
							kind, knownFreeCompanyId, header?.Name ?? groupName, pageEntries,
							linkedToken),
						highPriority: false,
						linkedToken)
					.ConfigureAwait(false);
				this.RecordRosterFetched(kind, groupId, knownFreeCompanyId, roster, startedUtc);
			}
			finally
			{
				this.forceResolveGate.Release();
			}

			return true;
		}
		catch (OperationCanceledException) when (
			runToken.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
		{
			return false;
		}
		catch (LodestoneUnavailableException ex) when (
			ex is LodestoneThrottledException or LodestoneMaintenanceException)
		{
			this.log.Information(
				$"{kind.DisplayName()} {groupName} ({groupId}) roster starts over after the " +
				$"pause: {ex.Message}");
			return false;
		}
	}

	private static TaskCompletionSource<CancellationToken> NewRunning() =>
		new(TaskCreationOptions.RunContinuationsAsynchronously);
}
