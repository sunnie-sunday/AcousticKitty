// SPDX-License-Identifier: GPL-3.0-or-later
// SPDX-FileCopyrightText: 2026 https://echo-unvaulted.net
// SPDX-FileType: SOURCE
// SPDX-FileContributor: Contributions by /xivg/

using System;
using System.Threading;
using System.Threading.Tasks;

namespace AcousticKitty.Lodestone;

internal sealed class RequestPause
{
	private static readonly TimeSpan MaintenanceBackoff = TimeSpan.FromMinutes(5);
	private static readonly TimeSpan InitialBackoff = TimeSpan.FromSeconds(30);
	private static readonly TimeSpan MaxBackoff = TimeSpan.FromMinutes(5);

	private readonly object gate = new();
	private DateTime pausedUntilUtc = DateTime.MinValue;
	private TimeSpan nextBackoff = InitialBackoff;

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
