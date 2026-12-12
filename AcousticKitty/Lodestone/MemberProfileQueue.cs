// SPDX-License-Identifier: GPL-3.0-or-later
// SPDX-FileCopyrightText: 2026 https://echo-unvaulted.net
// SPDX-FileType: SOURCE
// SPDX-FileContributor: Contributions by /xivg/

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AcousticKitty.Character;
using Dalamud.Plugin.Services;

namespace AcousticKitty.Lodestone;

public sealed record MemberProfileRequest(ulong LodestoneId, string Name, string WorldName);

public sealed class MemberProfileQueue(
	ILodestoneClient client,
	LodestoneCache lodestoneCache,
	IDataManager dataManager,
	IPluginLog log)
{
	private readonly object gate = new();
	private readonly List<MemberProfileRequest> pending = new();
	private readonly HashSet<ulong> pendingIds = new();
	private volatile IReadOnlyList<MemberProfileRequest> snapshot =
		Array.Empty<MemberProfileRequest>();
	private long activeLodestoneIdOrZero;

	public event Action<ulong, LodestoneProfile?, DateTime>? Finished;

	public IReadOnlyList<MemberProfileRequest> Pending => this.snapshot;

	public ulong ActiveLodestoneIdOrZero =>
		(ulong)Interlocked.Read(ref this.activeLodestoneIdOrZero);

	public void Add(IEnumerable<MemberProfileRequest> requests)
	{
		lock (this.gate)
		{
			foreach (var request in requests)
			{
				if (this.pendingIds.Add(request.LodestoneId))
				{
					this.pending.Add(request);
				}
			}

			this.snapshot = this.pending.ToArray();
		}
	}

	public void Remove(IReadOnlyCollection<ulong> lodestoneIds)
	{
		if (lodestoneIds.Count == 0)
		{
			return;
		}

		lock (this.gate)
		{
			if (this.pending.RemoveAll(request => lodestoneIds.Contains(request.LodestoneId)) == 0)
			{
				return;
			}

			this.pendingIds.ExceptWith(lodestoneIds);
			this.snapshot = this.pending.ToArray();
		}
	}

	public async Task<bool> TryFetchNextAsync(CancellationToken cancellationToken)
	{
		MemberProfileRequest next;
		lock (this.gate)
		{
			if (this.pending.Count == 0)
			{
				return false;
			}

			next = this.pending[0];
		}

		var lodestoneId = next.LodestoneId;
		LodestoneProfile? profile = null;
		var fetchedAtUtc = DateTime.UtcNow;
		Interlocked.Exchange(ref this.activeLodestoneIdOrZero, (long)lodestoneId);
		try
		{
			if (!this.WasFetchedRecently(lodestoneId))
			{
				profile = await client
					.GetProfileAsync(lodestoneId, dataManager, cancellationToken)
					.ConfigureAwait(false);
				fetchedAtUtc = DateTime.UtcNow;
				lodestoneCache.SaveCachedProfile(profile, fetchedAtUtc);
			}
		}
		catch (Exception ex) when (
			ex is LodestoneAccessRestrictedException or LodestoneNotFoundException)
		{
		}
		catch (LodestoneDataResolutionException ex)
		{
			log.Warning($"Profile of {next.Name} ({lodestoneId}) skipped: {ex.Message}");
		}
		catch (LodestoneUnavailableException)
		{
			return true;
		}
		catch (Exception ex) when (ex is not OperationCanceledException)
		{
			log.Error(ex, $"Failed to fetch the profile of {next.Name} ({lodestoneId}).");
		}
		finally
		{
			Interlocked.Exchange(ref this.activeLodestoneIdOrZero, 0);
		}

		this.Complete(next);
		this.Finished?.Invoke(lodestoneId, profile, fetchedAtUtc);
		return true;
	}

	private bool WasFetchedRecently(ulong lodestoneId) =>
		lodestoneCache.GetProfileFetchedSince(
			[lodestoneId], DateTime.UtcNow - CharacterDirectory.RecheckCooldown).Count > 0;

	private void Complete(MemberProfileRequest request)
	{
		lock (this.gate)
		{
			if (this.pending.Remove(request))
			{
				this.pendingIds.Remove(request.LodestoneId);
				this.snapshot = this.pending.ToArray();
			}
		}
	}
}
