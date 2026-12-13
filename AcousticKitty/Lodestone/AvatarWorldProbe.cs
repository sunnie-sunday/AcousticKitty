// SPDX-License-Identifier: GPL-3.0-or-later
// SPDX-FileCopyrightText: 2026 https://echo-unvaulted.net
// SPDX-FileType: SOURCE
// SPDX-FileContributor: Contributions by /xivg/

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AcousticKitty.Character;
using AcousticKitty.Common;
using AcousticKitty.Echo;
using Dalamud.Plugin.Services;
using SQLite;

namespace AcousticKitty.Lodestone;

public sealed record AvatarWorldProbe(
	ulong LodestoneId, string? Name, uint? HomeWorldId, string? AvatarUrlHash);

public sealed record AvatarWorld(ulong LodestoneId, uint HomeWorldId, DateTime FoundAtUtc);

public sealed record PendingAvatarWorldProbe(
	AvatarWorldProbe Probe, IReadOnlySet<uint> KnownWorlds);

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

	public IReadOnlyList<PendingAvatarWorldProbe> GetPendingProbes(int limit) =>
		this.Read<IReadOnlyList<PendingAvatarWorldProbe>>(
			() =>
			{
				var probes = this.connection.Query<ProbeRow>(
					"SELECT p.LodestoneId, r.Name, r.HomeWorldId, r.AvatarUrlHash " +
					"FROM AvatarWorldProbes p INDEXED BY AvatarWorldProbes_Pending " +
					"LEFT JOIN ResolvedCharacters r ON r.LodestoneId = p.LodestoneId " +
					"WHERE p.DoneAt IS NULL ORDER BY p.QueuedAt, p.LodestoneId LIMIT ?",
					limit);
				if (probes.Count == 0)
				{
					return Array.Empty<PendingAvatarWorldProbe>();
				}

				var placeholders = SqlText.Placeholders(probes.Count);
				var ids = probes.Select(row => (object)row.LodestoneId).ToArray();
				var known = this.connection
					.Query<KnownWorldRow>(
						"SELECT LodestoneId, HomeWorldId FROM AvatarWorlds " +
						$"WHERE LodestoneId IN ({placeholders}) " +
						"UNION SELECT LodestoneId, HomeWorldId FROM LodestoneNames " +
						$"WHERE LodestoneId IN ({placeholders})",
						ids.Concat(ids).ToArray())
					.ToLookup(row => row.LodestoneId, row => (uint)row.HomeWorldId);
				return probes
					.Select(row => new PendingAvatarWorldProbe(
						new AvatarWorldProbe(
							(ulong)row.LodestoneId, row.Name, (uint?)row.HomeWorldId,
							AvatarHashes.FromStored(row.AvatarUrlHash)),
						known[row.LodestoneId].ToHashSet()))
					.ToArray();
			},
			Array.Empty<PendingAvatarWorldProbe>());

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
		this.Write(
			() => this.connection.ExecuteScalar<int>(
				"UPDATE AvatarWorldProbes SET Failures = Failures + 1, QueuedAt = ? " +
				"WHERE LodestoneId = ? AND DoneAt IS NULL RETURNING Failures",
				UtcTimestamp.ToStored(queuedAtUtc), (long)lodestoneId),
			0);

	public void DropProbe(ulong lodestoneId) =>
		this.Write(() => this.connection.Execute(
			"DELETE FROM AvatarWorldProbes WHERE LodestoneId = ?", (long)lodestoneId));

	/// <summary>
	/// Migration for queuing known transfers prior to <c>v0.3.4</c>.
	/// </summary>
	internal int QueueKnownTransfers(
		IReadOnlyCollection<(ulong LodestoneId, uint HomeWorldId)> pastWorlds,
		DateTime queuedAtUtc) =>
		this.Write(
			() =>
			{
				var queuedAt = UtcTimestamp.ToStored(queuedAtUtc);
				var queued = 0;
				this.connection.RunInTransaction(() =>
				{
					queued = this.connection.Execute(
						"INSERT OR IGNORE INTO AvatarWorldProbes (LodestoneId, QueuedAt) " +
						"SELECT DISTINCT n.LodestoneId, ? FROM LodestoneNames n " +
						"JOIN ResolvedCharacters r ON r.LodestoneId = n.LodestoneId " +
						"WHERE n.HomeWorldId <> r.HomeWorldId AND r.AvatarUrlHash IS NOT NULL",
						queuedAt);
					queued += this.QueuePastWorldRows(pastWorlds, queuedAt);
				});
				return queued;
			},
			0);

	public int QueuePastWorlds(
		IReadOnlyCollection<(ulong LodestoneId, uint HomeWorldId)> pastWorlds,
		DateTime queuedAtUtc)
	{
		if (pastWorlds.Count == 0)
		{
			return 0;
		}

		var queued = this.Write(
			() =>
			{
				var count = 0;
				this.connection.RunInTransaction(() => count = this.QueuePastWorldRows(
					pastWorlds, UtcTimestamp.ToStored(queuedAtUtc)));
				return count;
			},
			0);
		if (queued > 0)
		{
			this.NotifyProbeQueued();
		}

		return queued;
	}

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

	internal static (ulong LodestoneId, uint HomeWorldId)[] ResolvePastWorlds(
		IEnumerable<(ulong LodestoneId, string HomeWorldName)> named, IDataManager dataManager) =>
		named
			.Select(entry => (entry.LodestoneId,
				HomeWorldId: GameDataResolver.TryResolveWorldId(dataManager, entry.HomeWorldName)))
			.Where(entry => entry.HomeWorldId != null)
			.Select(entry => (entry.LodestoneId, entry.HomeWorldId!.Value))
			.Distinct()
			.ToArray();

	private int QueuePastWorldRows(
		IEnumerable<(ulong LodestoneId, uint HomeWorldId)> pastWorlds, long queuedAt) =>
		pastWorlds.Sum(pastWorld => this.connection.Execute(
			"INSERT OR IGNORE INTO AvatarWorldProbes (LodestoneId, QueuedAt) " +
			"SELECT LodestoneId, ? FROM ResolvedCharacters WHERE LodestoneId = ? " +
			"AND HomeWorldId <> ? AND AvatarUrlHash IS NOT NULL",
			queuedAt, (long)pastWorld.LodestoneId, (long)pastWorld.HomeWorldId));

	private T Read<T>(Func<T> body, T whenClosed) => this.storeLock.Read(body, whenClosed);
	private T Write<T>(Func<T> body, T whenClosed) => this.storeLock.Write(body, whenClosed);

	private void Write(Action body) => this.storeLock.Write(body);

	private sealed class ProbeRow
	{
		public long LodestoneId { get; set; }
		public string? Name { get; set; }
		public long? HomeWorldId { get; set; }
		public byte[]? AvatarUrlHash { get; set; }
	}

	private sealed class KnownWorldRow
	{
		public long LodestoneId { get; set; }
		public long HomeWorldId { get; set; }
	}

	private sealed class WorldRow
	{
		public long LodestoneId { get; set; }
		public long HomeWorldId { get; set; }
		public long FoundAt { get; set; }
	}
}

public sealed class AvatarWorldHistoryService(
	ILodestoneClient client,
	CharacterDirectory characterDirectory,
	LodestoneCache lodestoneCache,
	EchoList echoList,
	AvatarRequestBoard requests,
	IDataManager dataManager,
	IPluginLog log) : IDisposable
{
	private const int MaxFailedRuns = 3;
	private const int MaxListedRequests = 5_000;
	private const int MaxListedCharacters = 100;
	private static readonly TimeSpan RetryDelay = TimeSpan.FromMinutes(1);

	private readonly CancellationTokenSource disposalCts = new();
	private readonly SemaphoreSlim wake = new(0, 1);
	private readonly ConcurrentQueue<ulong> newlyLinked = new();
	private readonly SemaphoreSlim defaultAvatarGate = new(1, 1);
	private readonly Lazy<IReadOnlyList<(string Name, uint Id)>> publicWorlds = new(
		() => GameDataResolver.GetAllPublicWorldNames(dataManager)
			.Select(name => (Name: name, Id: GameDataResolver.TryResolveWorldId(dataManager, name)))
			.Where(world => world.Id != null)
			.Select(world => (world.Name, world.Id!.Value))
			.ToArray());

	private byte[]? defaultAvatarBytes;
	private AvatarRequestBoard.Entry? queueEntry;
	private int waitingChanged;
	private bool started;

	private enum ProbeOutcome
	{
		Complete,
		Unavailable,
		Failed,
	}

	public void Start()
	{
		if (this.started)
		{
			return;
		}

		this.started = true;
		this.queueEntry = requests.Add(Array.Empty<AvatarRequest>(), highPriority: false);
		lodestoneCache.AvatarWorlds.ProbeQueued += this.Wake;
		lodestoneCache.CharactersAdded += this.CheckLinked;
		characterDirectory.LodestoneIdsAssigned += this.CheckLinked;
		_ = Task.Run(() => this.RunProbesAsync(this.disposalCts.Token));
	}

	public async Task DiscoverWorldHistoryAsync(
		ulong contentId,
		string name,
		string? avatarUrlHash,
		string currentWorldName,
		CancellationToken cancellationToken)
	{
		if (string.IsNullOrEmpty(avatarUrlHash))
		{
			return;
		}

		var alreadyOnFile = characterDirectory.GetHistoryWorldNames(contentId).ToHashSet();
		var candidateWorlds = this.publicWorlds.Value
			.Where(world => world.Name != currentWorldName && !alreadyOnFile.Contains(world.Name))
			.ToArray();
		var listedRequests =
			AvatarWorldHistoryService.RequestsFor(name, avatarUrlHash, candidateWorlds);
		var listed = requests.Add(listedRequests, highPriority: false);
		try
		{
			await this.ProbeWorldsAsync(
					avatarUrlHash, candidateWorlds,
					world => characterDirectory.RecordNameHistory(
						contentId, string.Empty, world.Name, DateTime.UtcNow),
					index => requests.Complete(listed, listedRequests[index]),
					cancellationToken)
				.ConfigureAwait(false);
		}
		finally
		{
			requests.Remove(listed);
		}
	}

	public void Dispose()
	{
		lodestoneCache.AvatarWorlds.ProbeQueued -= this.Wake;
		lodestoneCache.CharactersAdded -= this.CheckLinked;
		characterDirectory.LodestoneIdsAssigned -= this.CheckLinked;
		this.disposalCts.Cancel();
		if (this.queueEntry != null)
		{
			requests.Remove(this.queueEntry);
		}
	}

	private void CheckLinked(IReadOnlyList<ulong> lodestoneIds)
	{
		foreach (var lodestoneId in lodestoneIds)
		{
			this.newlyLinked.Enqueue(lodestoneId);
		}

		this.Wake();
	}

	private void QueueInGameTransfers()
	{
		var lodestoneIds = new HashSet<ulong>();
		while (this.newlyLinked.TryDequeue(out var lodestoneId))
		{
			if (!echoList.IsPinnedLodestoneId(lodestoneId))
			{
				lodestoneIds.Add(lodestoneId);
			}
		}

		if (lodestoneIds.Count == 0)
		{
			return;
		}

		int queued;
		try
		{
			var pastWorlds = AvatarWorldStore.ResolvePastWorlds(
				characterDirectory.GetNamedHistoryWorlds(lodestoneIds), dataManager);
			queued = lodestoneCache.AvatarWorlds.QueuePastWorlds(pastWorlds, DateTime.UtcNow);
		}
		catch
		{
			foreach (var lodestoneId in lodestoneIds)
			{
				this.newlyLinked.Enqueue(lodestoneId);
			}

			throw;
		}

		if (queued > 0)
		{
			log.Debug($"Avatar worlds: {queued} character(s) with an in-game transfer queued.");
		}
	}

	private void Wake()
	{
		Interlocked.Exchange(ref this.waitingChanged, 1);
		try
		{
			this.wake.Release();
		}
		catch (SemaphoreFullException)
		{
		}
	}

	private async Task RunProbesAsync(CancellationToken cancellationToken)
	{
		while (!cancellationToken.IsCancellationRequested)
		{
			try
			{
				this.QueueInGameTransfers();
				var pending =
					lodestoneCache.AvatarWorlds.GetPendingProbes(MaxListedCharacters + 1);
				if (pending.Count > 0)
				{
					await this.RunProbeAsync(pending, cancellationToken).ConfigureAwait(false);
				}
				else
				{
					this.ShowQueue(Array.Empty<AvatarRequest>(), null, pending);
					await this.wake.WaitAsync(cancellationToken).ConfigureAwait(false);
				}
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				return;
			}
			catch (Exception ex)
			{
				log.Error(ex, "Avatar world probe failed; retrying shortly.");
				await AvatarWorldHistoryService.DelayAsync(RetryDelay, cancellationToken)
					.ConfigureAwait(false);
			}
		}
	}

	private async Task RunProbeAsync(
		IReadOnlyList<PendingAvatarWorldProbe> pending, CancellationToken cancellationToken)
	{
		var store = lodestoneCache.AvatarWorlds;
		var (probe, knownWorlds) = pending[0];
		var lodestoneId = probe.LodestoneId;
		if (echoList.IsPinnedLodestoneId(lodestoneId) ||
			probe is not { AvatarUrlHash: { } avatarUrlHash, HomeWorldId: { } currentWorldId })
		{
			store.DropProbe(lodestoneId);
			return;
		}

		var candidateWorlds = this.CandidateWorlds(currentWorldId, knownWorlds);
		var running = AvatarWorldHistoryService.RequestsFor(
			probe.Name ?? string.Empty, avatarUrlHash, candidateWorlds);
		this.ShowQueue(running, lodestoneId, pending);
		var found = 0;
		var answered = new bool[running.Length];
		var answeredGate = new object();
		var outcome = await this.ProbeWorldsAsync(
				avatarUrlHash, candidateWorlds,
				world =>
				{
					store.RecordWorld(lodestoneId, world.Id, DateTime.UtcNow);
					Interlocked.Increment(ref found);
				},
				index =>
				{
					lock (answeredGate)
					{
						answered[index] = true;
						if (Interlocked.Exchange(ref this.waitingChanged, 0) == 1)
						{
							this.ShowQueue(
								running.Where((_, i) => !answered[i]).ToArray(), lodestoneId);
						}
						else
						{
							requests.Complete(this.queueEntry!, running[index]);
						}
					}
				},
				cancellationToken)
			.ConfigureAwait(false);

		var summary =
			$"Avatar worlds of {probe.Name} ({lodestoneId}): " +
			$"{found} world(s) found in {candidateWorlds.Length} probed";
		if (outcome == ProbeOutcome.Complete)
		{
			store.FinishProbe(lodestoneId, DateTime.UtcNow);
			log.Debug($"{summary}.");
			return;
		}

		if (outcome == ProbeOutcome.Failed &&
			store.CountFailedRun(lodestoneId, DateTime.UtcNow) >= MaxFailedRuns)
		{
			store.FinishProbe(lodestoneId, DateTime.UtcNow);
			log.Debug($"{summary}, some failed in {MaxFailedRuns} runs; given up.");
			return;
		}

		if (outcome == ProbeOutcome.Unavailable)
		{
			store.RequeueProbe(lodestoneId, DateTime.UtcNow);
		}

		this.ShowQueue(Array.Empty<AvatarRequest>(), null);
		log.Debug($"{summary}, some failed; queued again.");
		await AvatarWorldHistoryService.DelayAsync(RetryDelay, cancellationToken)
			.ConfigureAwait(false);
	}

	private async Task<ProbeOutcome> ProbeWorldsAsync(
		string avatarUrlHash,
		IReadOnlyList<(string Name, uint Id)> worlds,
		Action<(string Name, uint Id)> onFound,
		Action<int> onRequested,
		CancellationToken cancellationToken)
	{
		if (worlds.Count == 0)
		{
			return ProbeOutcome.Complete;
		}

		byte[] defaultBytes;
		try
		{
			defaultBytes = await this.GetDefaultAvatarBytesAsync(cancellationToken).ConfigureAwait(false);
		}
		catch (OperationCanceledException)
		{
			throw;
		}
		catch (Exception ex)
		{
			log.Verbose($"AvatarWorldHistoryService: couldn't fetch the default-avatar reference: {ex.Message}");
			return AvatarWorldHistoryService.OutcomeOf(ex);
		}

		var outcomes = await Task
			.WhenAll(worlds.Select((world, index) => this.ProbeWorldAsync(
				avatarUrlHash, world, defaultBytes, onFound, () => onRequested(index),
				cancellationToken)))
			.ConfigureAwait(false);
		return outcomes.Contains(ProbeOutcome.Failed) ? ProbeOutcome.Failed
			: outcomes.Contains(ProbeOutcome.Unavailable) ? ProbeOutcome.Unavailable
			: ProbeOutcome.Complete;
	}

	private async Task<ProbeOutcome> ProbeWorldAsync(
		string avatarUrlHash,
		(string Name, uint Id) world,
		byte[] defaultBytes,
		Action<(string Name, uint Id)> onFound,
		Action onRequested,
		CancellationToken cancellationToken)
	{
		if (AvatarUrlBuilder.Build(avatarUrlHash, world.Name) is not { } url)
		{
			onRequested();
			return ProbeOutcome.Complete;
		}

		byte[] probeBytes;
		try
		{
			probeBytes = await client
				.GetAvatarBytesAsync(url, highPriority: false, cancellationToken)
				.ConfigureAwait(false);
		}
		catch (OperationCanceledException)
		{
			throw;
		}
		catch (Exception ex)
		{
			log.Verbose(
				$"AvatarWorldHistoryService: probe of \"{world.Name}\" failed: {ex.Message}");
			onRequested();
			return AvatarWorldHistoryService.OutcomeOf(ex);
		}

		onRequested();
		if (!probeBytes.AsSpan().SequenceEqual(defaultBytes))
		{
			onFound(world);
		}

		return ProbeOutcome.Complete;
	}

	private static AvatarRequest[] RequestsFor(
		string name, string avatarUrlHash, IEnumerable<(string Name, uint Id)> worlds) =>
		worlds.Select(world => new AvatarRequest(name, world.Name, avatarUrlHash)).ToArray();

	private (string Name, uint Id)[] CandidateWorlds(
		uint currentWorldId, IReadOnlySet<uint> known) =>
		this.publicWorlds.Value
			.Where(world => world.Id != currentWorldId && !known.Contains(world.Id))
			.ToArray();

	private void ShowQueue(
		IReadOnlyList<AvatarRequest> running,
		ulong? runningId,
		IReadOnlyList<PendingAvatarWorldProbe>? pending = null)
	{
		if (this.queueEntry == null)
		{
			return;
		}

		pending ??= lodestoneCache.AvatarWorlds.GetPendingProbes(MaxListedCharacters + 1);
		var waiting = pending
			.Take(MaxListedCharacters)
			.Where(queued => queued.Probe.LodestoneId != runningId &&
				!echoList.IsPinnedLodestoneId(queued.Probe.LodestoneId))
			.SelectMany(queued => queued.Probe is
				{ AvatarUrlHash: { } hash, HomeWorldId: { } worldId }
				? AvatarWorldHistoryService.RequestsFor(
					queued.Probe.Name ?? string.Empty, hash,
					this.CandidateWorlds(worldId, queued.KnownWorlds))
				: []);
		var listed = running.Concat(waiting).Take(MaxListedRequests + 1).ToArray();
		var hasMore = pending.Count > MaxListedCharacters || listed.Length > MaxListedRequests;
		requests.Set(
			this.queueEntry, listed[..Math.Min(listed.Length, MaxListedRequests)], hasMore);
	}

	private static ProbeOutcome OutcomeOf(Exception ex) =>
		ex is LodestoneUnavailableException ? ProbeOutcome.Unavailable : ProbeOutcome.Failed;

	private static async Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken)
	{
		try
		{
			await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
		}
		catch (OperationCanceledException)
		{
		}
	}

	private async Task<byte[]> GetDefaultAvatarBytesAsync(CancellationToken cancellationToken)
	{
		if (this.defaultAvatarBytes is { } cached)
		{
			return cached;
		}

		await this.defaultAvatarGate.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			if (this.defaultAvatarBytes is { } cachedAfterWait)
			{
				return cachedAfterWait;
			}

			var referenceUrl = AvatarUrlBuilder.Build(null, "Excalibur")!;
			var bytes = await client
				.GetAvatarBytesAsync(referenceUrl, highPriority: false, cancellationToken)
				.ConfigureAwait(false);
			this.defaultAvatarBytes = bytes;
			return bytes;
		}
		finally
		{
			this.defaultAvatarGate.Release();
		}
	}
}
