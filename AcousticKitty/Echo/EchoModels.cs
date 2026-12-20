// SPDX-License-Identifier: GPL-3.0-or-later
// SPDX-FileCopyrightText: 2026 https://echo-unvaulted.net
// SPDX-FileType: SOURCE
// SPDX-FileContributor: Contributions by /xivg/

using System.Collections.Generic;
using SQLite;

namespace AcousticKitty.Echo;

public enum PinStatus
{
	Public,
	Private,
	Deleted,
}

public sealed record PinnedPastName(string Name, uint HomeWorldId);

public sealed record PinnedCharacter(
	ulong ContentId,
	ulong LodestoneId,
	string NameWorldKey,
	string Name,
	uint HomeWorldId,
	string AvatarUrlHash,
	ulong? FreeCompanyId,
	string? FreeCompanyName,
	PinStatus LodestoneStatus,
	IReadOnlyList<uint> TransferWorldIds,
	IReadOnlyList<PinnedPastName> PastNames);

/// <summary>
/// The <c>Pins</c> stalker table, written by SunnieSundayReport at build time.
/// Needs to avoid Dalamud or other plugin types for the generator.
/// </summary>
[Table("Pins")]
internal sealed class PinRow
{
	[PrimaryKey]
	public long LodestoneId { get; set; }

	[Indexed]
	[NotNull]
	public long ContentId { get; set; }

	[NotNull]
	public string Name { get; set; } = string.Empty;

	[NotNull]
	public string HomeWorld { get; set; } = string.Empty;

	[NotNull]
	public string AvatarUrlHash { get; set; } = string.Empty;

	public long? FreeCompanyId { get; set; }
	public string? FreeCompanyName { get; set; }

	[NotNull]
	public PinStatus LodestoneStatus { get; set; }

	public string? Transfers { get; set; }
	public string? Aka { get; set; }
}

[Table("Report")]
internal sealed class ReportRow
{
	[NotNull]
	public string Version { get; set; } = string.Empty;

	public long CommittedAt { get; set; }
}
