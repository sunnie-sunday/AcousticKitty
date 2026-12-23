// SPDX-License-Identifier: GPL-3.0-or-later
// SPDX-FileCopyrightText: 2026 https://echo-unvaulted.net
// SPDX-FileType: SOURCE
// SPDX-FileContributor: Contributions by /xivg/

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace AcousticKitty.Lodestone;

public sealed class RateLimiter(TimeSpan interval, int burst = 1)
{
	private readonly object gate = new();
	private readonly Queue<TaskCompletionSource> highPriorityQueue = new();
	private readonly Queue<TaskCompletionSource> lowPriorityQueue = new();
	private DateTime windowStartUtc = DateTime.MinValue;
	private int releasedInWindow;
	private bool pumping;

	public TimeSpan Interval { get; } = interval;

	public async Task WaitAsync(bool highPriority, CancellationToken cancellationToken = default)
	{
		var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		lock (this.gate)
		{
			(highPriority ? this.highPriorityQueue : this.lowPriorityQueue).Enqueue(tcs);
			if (!this.pumping)
			{
				this.pumping = true;
				_ = this.PumpAsync();
			}
		}

		using var registration = cancellationToken.Register(() => tcs.TrySetCanceled(cancellationToken));
		await tcs.Task.ConfigureAwait(false);
	}

	private async Task PumpAsync()
	{
		while (true)
		{
			TaskCompletionSource? next;
			lock (this.gate)
			{
				next = RateLimiter.TakeWaiting(this.highPriorityQueue) ??
					RateLimiter.TakeWaiting(this.lowPriorityQueue);
				if (next == null)
				{
					this.pumping = false;
					return;
				}
			}

			var remaining = this.Interval - (DateTime.UtcNow - this.windowStartUtc);
			if (remaining <= TimeSpan.Zero)
			{
				this.releasedInWindow = 0;
			}
			else if (this.releasedInWindow >= burst)
			{
				await Task.Delay(remaining).ConfigureAwait(false);
				this.releasedInWindow = 0;
			}

			if (next.TrySetResult() && this.releasedInWindow++ == 0)
			{
				this.windowStartUtc = DateTime.UtcNow;
			}
		}
	}

	private static TaskCompletionSource? TakeWaiting(Queue<TaskCompletionSource> queue)
	{
		while (queue.TryDequeue(out var waiter))
		{
			if (!waiter.Task.IsCompleted)
			{
				return waiter;
			}
		}

		return null;
	}
}

internal sealed class RequestPause
{
	private static readonly TimeSpan MaintenanceBackoff = TimeSpan.FromMinutes(5);
	private static readonly TimeSpan InitialBackoff = TimeSpan.FromSeconds(30);
	internal static readonly TimeSpan MaxBackoff = TimeSpan.FromMinutes(5);

	private readonly object gate = new();
	private DateTime pausedUntilUtc = DateTime.MinValue;
	private TimeSpan nextBackoff = InitialBackoff;
	private LodestonePauseReason reason;

	public LodestonePause? Current
	{
		get
		{
			lock (this.gate)
			{
				var remaining = this.pausedUntilUtc - DateTime.UtcNow;
				return remaining > TimeSpan.Zero
					? new LodestonePause(this.reason, remaining)
					: null;
			}
		}
	}

	public TimeSpan Remaining
	{
		get
		{
			lock (this.gate)
			{
				return this.pausedUntilUtc - DateTime.UtcNow;
			}
		}
	}

	public async Task WaitAsync(CancellationToken cancellationToken)
	{
		while (this.Remaining is var remaining && remaining > TimeSpan.Zero)
		{
			await Task.Delay(remaining, cancellationToken).ConfigureAwait(false);
		}
	}

	public TimeSpan? Start(LodestoneUnavailableException ex)
	{
		lock (this.gate)
		{
			var now = DateTime.UtcNow;
			if (now < this.pausedUntilUtc)
			{
				return null;
			}

			var delay = ex.RetryAfter ?? (ex is LodestoneMaintenanceException
				? MaintenanceBackoff
				: this.nextBackoff);
			if (ex.RetryAfter == null && ex is not LodestoneMaintenanceException)
			{
				var doubled = this.nextBackoff * 2;
				this.nextBackoff = doubled < MaxBackoff ? doubled : MaxBackoff;
			}

			this.pausedUntilUtc = now + delay;
			this.reason = ex switch
			{
				LodestoneMaintenanceException => LodestonePauseReason.Maintenance,
				LodestoneThrottledException => LodestonePauseReason.Throttled,
				_ => LodestonePauseReason.Unreachable,
			};
			return delay;
		}
	}

	public void Reset()
	{
		lock (this.gate)
		{
			this.nextBackoff = InitialBackoff;
		}
	}
}
