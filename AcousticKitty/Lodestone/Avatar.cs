// SPDX-License-Identifier: GPL-3.0-or-later
// SPDX-FileCopyrightText: 2026 https://echo-unvaulted.net
// SPDX-FileType: SOURCE
// SPDX-FileContributor: Contributions by /xivg/

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Plugin.Services;

namespace AcousticKitty.Lodestone;

internal static class AvatarUrlBuilder
{
	internal const string DefaultAvatarHash = "c21f969b5f03d33d43e04f8f136e7682";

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

public sealed class AvatarRequest(string name, string worldName, string avatarHash)
{
	private string? url;

	public string Name { get; } = name;
	public string WorldName { get; } = worldName;
	public string AvatarHash { get; } = avatarHash;
	public string Url => this.url ??= AvatarUrlBuilder.Build(this.AvatarHash, this.WorldName)!;

	public static AvatarRequest? For(string name, string? avatarUrlHash, string? worldName) =>
		string.IsNullOrEmpty(worldName)
			? null
			: new AvatarRequest(
				name, worldName,
				string.IsNullOrEmpty(avatarUrlHash)
					? AvatarUrlBuilder.DefaultAvatarHash
					: avatarUrlHash);
}

public sealed class AvatarRequestBoard
{
	private readonly object gate = new();
	private readonly List<Entry> display = new();
	private readonly List<Entry> probes = new();
	private AvatarRequestList pending = AvatarRequestList.Empty;

	public AvatarRequestList Pending => Volatile.Read(ref this.pending);

	public Entry Add(IReadOnlyList<AvatarRequest> requests, bool highPriority)
	{
		var entry = new Entry(requests);
		lock (this.gate)
		{
			(highPriority ? this.display : this.probes).Add(entry);
			this.Publish();
		}

		return entry;
	}

	public void Set(Entry entry, IReadOnlyList<AvatarRequest> requests, bool hasMore = false)
	{
		lock (this.gate)
		{
			entry.Requests = requests;
			entry.HasMore = hasMore;
			this.Publish();
		}
	}

	public void Complete(Entry entry, AvatarRequest request)
	{
		lock (this.gate)
		{
			var requests = entry.Requests;
			for (var i = 0; i < requests.Count; i++)
			{
				if (ReferenceEquals(requests[i], request))
				{
					entry.Requests = requests.Take(i).Concat(requests.Skip(i + 1)).ToArray();
					this.Publish();
					return;
				}
			}
		}
	}

	public void Remove(Entry entry)
	{
		lock (this.gate)
		{
			if (this.display.Remove(entry) || this.probes.Remove(entry))
			{
				this.Publish();
			}
		}
	}

	private void Publish() =>
		Volatile.Write(
			ref this.pending, new AvatarRequestList(this.display.Concat(this.probes).ToArray()));

	public sealed class Entry(IReadOnlyList<AvatarRequest> requests)
	{
		internal IReadOnlyList<AvatarRequest> Requests { get; set; } = requests;

		internal bool HasMore { get; set; }
	}

	public sealed class AvatarRequestList : IReadOnlyList<AvatarRequest>
	{
		internal static readonly AvatarRequestList Empty = new(Array.Empty<Entry>());

		private readonly IReadOnlyList<AvatarRequest>[] segments;
		private readonly int[] ends;

		internal AvatarRequestList(IReadOnlyList<Entry> entries)
		{
			this.HasMore = entries.Any(entry => entry.HasMore);
			this.segments = entries
				.Select(entry => entry.Requests)
				.Where(requests => requests.Count > 0)
				.ToArray();
			this.ends = new int[this.segments.Length];
			var total = 0;
			for (var i = 0; i < this.segments.Length; i++)
			{
				total += this.segments[i].Count;
				this.ends[i] = total;
			}
		}

		public int Count => this.ends.Length == 0 ? 0 : this.ends[^1];

		public bool HasMore { get; }

		public AvatarRequest this[int index]
		{
			get
			{
				if ((uint)index >= (uint)this.Count)
				{
					throw new ArgumentOutOfRangeException(nameof(index));
				}

				var found = Array.BinarySearch(this.ends, index);
				var segment = found < 0 ? ~found : found + 1;
				var segmentStart = segment == 0 ? 0 : this.ends[segment - 1];
				return this.segments[segment][index - segmentStart];
			}
		}

		public IEnumerator<AvatarRequest> GetEnumerator()
		{
			foreach (var requests in this.segments)
			{
				foreach (var request in requests)
				{
					yield return request;
				}
			}
		}

		IEnumerator IEnumerable.GetEnumerator() => this.GetEnumerator();
	}
}

public sealed class AvatarTextureCache(
	ILodestoneClient client, ITextureProvider textureProvider, AvatarRequestBoard requests)
	: IDisposable
{
	private const int MaxCachedTextures = 768;
	private const int MaxTextureSize = 64;

	private readonly CancellationTokenSource disposalCts = new();
	private readonly Dictionary<string, (Task<IDalamudTextureWrap?> Task, LinkedListNode<string> Node)>
		cache = new();

	private readonly LinkedList<string> usageOrder = new();
	private readonly object gate = new();

	public Task<IDalamudTextureWrap?> GetOrFetchAsync(
		AvatarRequest request, CancellationToken? cancellationToken = null) =>
		this.GetOrFetchAsync(
			request.Url, request, cancellationToken ?? this.disposalCts.Token);

	public Task<IDalamudTextureWrap?> GetOrFetchAsync(string url) =>
		this.GetOrFetchAsync(url, null, this.disposalCts.Token);

	private Task<IDalamudTextureWrap?> GetOrFetchAsync(
		string url, AvatarRequest? request, CancellationToken cancellationToken)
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
			var listed = request != null ? requests.Add([request], highPriority: true) : null;
			var task = this.FetchAsync(url, cancellationToken);
			this.cache[url] = (task, node);
			this.HandleCompletion(url, task, listed);
			this.EvictOldestIfOverCapacity();
			return task;
		}
	}

	private async Task<IDalamudTextureWrap?> FetchAsync(
		string url,
		CancellationToken cancellationToken)
	{
		try
		{
			var bytes = await client
				.GetAvatarBytesAsync(url, highPriority: true, cancellationToken)
				.ConfigureAwait(false);
			var texture = await textureProvider
				.CreateFromImageAsync(bytes, url, cancellationToken)
				.ConfigureAwait(false);
			return texture.Width <= MaxTextureSize
				? texture
				: await textureProvider
					.CreateFromExistingTextureAsync(
						texture,
						new TextureModificationArgs
						{
							NewWidth = MaxTextureSize,
							NewHeight = MaxTextureSize,
						},
						leaveWrapOpen: false, url, cancellationToken)
					.ConfigureAwait(false);
		}
		catch (Exception ex) when (
			ex is not (OperationCanceledException or LodestoneUnavailableException))
		{
			return null;
		}
	}

	private void HandleCompletion(
		string url, Task<IDalamudTextureWrap?> task, AvatarRequestBoard.Entry? listed)
	{
		_ = task.ContinueWith(
			completed =>
			{
				if (listed != null)
				{
					requests.Remove(listed);
				}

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
		this.disposalCts.Cancel();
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
