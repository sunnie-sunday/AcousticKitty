// SPDX-License-Identifier: GPL-3.0-or-later
// SPDX-FileCopyrightText: 2026 https://echo-unvaulted.net
// SPDX-FileType: SOURCE
// SPDX-FileContributor: Contributions by /xivg/

using System;

namespace AcousticKitty.Common;

public sealed class StoreLock
{
	private readonly object gate = new();
	private bool closed;

	public T Read<T>(Func<T> body, T whenClosed)
	{
		lock (this.gate)
		{
			return this.closed ? whenClosed : body();
		}
	}

	public T Write<T>(Func<T> body, T whenClosed)
	{
		lock (this.gate)
		{
			return this.closed ? whenClosed : body();
		}
	}

	public void Write(Action body)
	{
		lock (this.gate)
		{
			if (!this.closed)
			{
				body();
			}
		}
	}

	public void Close(Action close)
	{
		lock (this.gate)
		{
			this.closed = true;
			close();
		}
	}
}
