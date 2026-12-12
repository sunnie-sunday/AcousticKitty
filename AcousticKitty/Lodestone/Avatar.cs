// SPDX-License-Identifier: GPL-3.0-or-later
// SPDX-FileCopyrightText: 2026 https://echo-unvaulted.net
// SPDX-FileType: SOURCE
// SPDX-FileContributor: Contributions by /xivg/

using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AcousticKitty.Character;
using AcousticKitty.Common;
using AcousticKitty.Echo;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Plugin.Services;

namespace AcousticKitty.Lodestone;

internal static class AvatarUrlBuilder
{
	private const string DefaultAvatarHash = "c21f969b5f03d33d43e04f8f136e7682";

	public static string? ExtractHash(string? scrapedAvatarUrl)
	{
		if (string.IsNullOrEmpty(scrapedAvatarUrl))
		{
			return null;
		}

		var fileName = scrapedAvatarUrl[(scrapedAvatarUrl.LastIndexOf('/') + 1)..];
		var underscoreIndex = fileName.IndexOf('_');
		return underscoreIndex > 0 ? fileName[..underscoreIndex] : null;
	}

	public static string? Build(string? avatarUrlHash, string? worldName)
	{
		if (string.IsNullOrEmpty(worldName))
		{
			return null;
		}

		var hash = string.IsNullOrEmpty(avatarUrlHash) ? DefaultAvatarHash : avatarUrlHash;
		var worldHash = Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes(worldName)));
		return $"https://img2.finalfantasyxiv.com/f/{hash}_{worldHash}fc0.jpg";
	}
}

public sealed class AvatarTextureCache(ILodestoneClient client, ITextureProvider textureProvider)
	: IDisposable
{
	private const int MaxCachedTextures = 5_000;

	private readonly Dictionary<string, (Task<IDalamudTextureWrap?> Task, LinkedListNode<string> Node)>
		cache = new();

	private readonly LinkedList<string> usageOrder = new();
	private readonly object gate = new();

	public Task<IDalamudTextureWrap?> GetOrFetchAsync(string url, CancellationToken cancellationToken)
	{
		lock (this.gate)
		{
			if (this.cache.TryGetValue(url, out var existing))
			{
				this.usageOrder.Remove(existing.Node);
				this.usageOrder.AddFirst(existing.Node);
				return existing.Task;
			}

			var node = this.usageOrder.AddFirst(url);
			var task = this.FetchAsync(url, cancellationToken);
			this.cache[url] = (task, node);
			this.HandleCompletion(url, task);
			this.EvictOldestIfOverCapacity();
			return task;
		}
	}

	private async Task<IDalamudTextureWrap?> FetchAsync(
		string url,
		CancellationToken cancellationToken)
	{
		var bytes = await client
			.GetAvatarBytesAsync(url, highPriority: true, cancellationToken)
			.ConfigureAwait(false);
		try
		{
			return await textureProvider
				.CreateFromImageAsync(bytes, url, cancellationToken)
				.ConfigureAwait(false);
		}
		catch (OperationCanceledException)
		{
			throw;
		}
		catch
		{
			return null;
		}
	}

	private void HandleCompletion(string url, Task<IDalamudTextureWrap?> task)
	{
		_ = task.ContinueWith(
			completed =>
			{
				lock (this.gate)
				{
					var stillCurrent = this.cache.TryGetValue(url, out var current) && current.Task == task;

					if (completed.Status == TaskStatus.RanToCompletion)
					{
						if (!stillCurrent)
						{
							completed.Result?.Dispose();
						}

						return;
					}

					_ = completed.Exception;
					if (stillCurrent)
					{
						this.cache.Remove(url);
						this.usageOrder.Remove(current.Node);
					}
				}
			},
			CancellationToken.None,
			TaskContinuationOptions.ExecuteSynchronously,
			TaskScheduler.Default);
	}

	private void EvictOldestIfOverCapacity()
	{
		while (this.cache.Count > MaxCachedTextures && this.usageOrder.Last is { } oldest)
		{
			this.usageOrder.RemoveLast();
			if (this.cache.Remove(oldest.Value, out var evicted) && evicted.Task.IsCompletedSuccessfully)
			{
				evicted.Task.Result?.Dispose();
			}
		}
	}

	public void Dispose()
	{
		lock (this.gate)
		{
			foreach (var entry in this.cache.Values)
			{
				if (entry.Task.IsCompletedSuccessfully)
				{
					entry.Task.Result?.Dispose();
				}
			}

			this.cache.Clear();
			this.usageOrder.Clear();
		}
	}
}

public sealed class AvatarWorldHistoryService(
	ILodestoneClient client,
	CharacterDirectory characterDirectory,
	LodestoneCache lodestoneCache,
	EchoList echoList,
	IDataManager dataManager,
	IPluginLog log) : IDisposable
{
	private const int MaxFailedRuns = 3;
	private static readonly TimeSpan RetryDelay = TimeSpan.FromMinutes(1);

	private readonly CancellationTokenSource disposalCts = new();
	private readonly SemaphoreSlim wake = new(0, 1);
	private readonly SemaphoreSlim defaultAvatarGate = new(1, 1);
	private readonly Lazy<IReadOnlyList<(string Name, uint Id)>> publicWorlds = new(
		() => GameDataResolver.GetAllPublicWorldNames(dataManager)
			.Select(name => (Name: name, Id: GameDataResolver.TryResolveWorldId(dataManager, name)))
			.Where(world => world.Id != null)
			.Select(world => (world.Name, world.Id!.Value))
			.ToArray());

	private byte[]? defaultAvatarBytes;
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
		lodestoneCache.AvatarWorlds.ProbeQueued += this.Wake;
		_ = Task.Run(() => this.RunProbesAsync(this.disposalCts.Token));
	}

	public async Task DiscoverWorldHistoryAsync(
		ulong contentId, string? avatarUrlHash, string currentWorldName, CancellationToken cancellationToken)
	{
		if (string.IsNullOrEmpty(avatarUrlHash))
		{
			return;
		}

		var alreadyOnFile = characterDirectory.GetHistoryWorldNames(contentId).ToHashSet();
		var candidateWorlds = this.publicWorlds.Value
			.Where(world => world.Name != currentWorldName && !alreadyOnFile.Contains(world.Name))
			.ToArray();
		await this.ProbeWorldsAsync(
				avatarUrlHash, candidateWorlds,
				world => characterDirectory.RecordNameHistory(
					contentId, string.Empty, world.Name, DateTime.UtcNow),
				cancellationToken)
			.ConfigureAwait(false);
	}

	public void Dispose()
	{
		lodestoneCache.AvatarWorlds.ProbeQueued -= this.Wake;
		this.disposalCts.Cancel();
	}

	private void Wake()
	{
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
				if (lodestoneCache.AvatarWorlds.GetNextProbe() is { } probe)
				{
					await this.RunProbeAsync(probe, cancellationToken).ConfigureAwait(false);
				}
				else
				{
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

	private async Task RunProbeAsync(AvatarWorldProbe probe, CancellationToken cancellationToken)
	{
		var store = lodestoneCache.AvatarWorlds;
		var lodestoneId = probe.LodestoneId;
		if (echoList.IsPinnedLodestoneId(lodestoneId) ||
			probe is not { AvatarUrlHash: { } avatarUrlHash, HomeWorldId: { } currentWorldId })
		{
			store.DropProbe(lodestoneId);
			return;
		}

		var known = store.GetKnownWorlds(lodestoneId);
		var candidateWorlds = this.publicWorlds.Value
			.Where(world => world.Id != currentWorldId && !known.Contains(world.Id))
			.ToArray();
		var found = 0;
		var outcome = await this.ProbeWorldsAsync(
				avatarUrlHash, candidateWorlds,
				world =>
				{
					store.RecordWorld(lodestoneId, world.Id, DateTime.UtcNow);
					found++;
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

		log.Debug($"{summary}, some failed; queued again.");
		await AvatarWorldHistoryService.DelayAsync(RetryDelay, cancellationToken)
			.ConfigureAwait(false);
	}

	private async Task<ProbeOutcome> ProbeWorldsAsync(
		string avatarUrlHash,
		IReadOnlyList<(string Name, uint Id)> worlds,
		Action<(string Name, uint Id)> onFound,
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

		var outcome = ProbeOutcome.Complete;
		foreach (var world in worlds)
		{
			cancellationToken.ThrowIfCancellationRequested();

			if (AvatarUrlBuilder.Build(avatarUrlHash, world.Name) is not { } url)
			{
				continue;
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
				if (outcome != ProbeOutcome.Failed)
				{
					outcome = AvatarWorldHistoryService.OutcomeOf(ex);
				}
				continue;
			}

			if (!probeBytes.AsSpan().SequenceEqual(defaultBytes))
			{
				onFound(world);
			}
		}

		return outcome;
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
