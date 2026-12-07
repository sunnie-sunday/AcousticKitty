// SPDX-License-Identifier: GPL-3.0-or-later
// SPDX-FileCopyrightText: 2026 https://echo-unvaulted.net
// SPDX-FileType: SOURCE
// SPDX-FileContributor: Contributions by /xivg/

using System;
using System.Collections.Generic;
using AcousticKitty.Lodestone;

namespace AcousticKitty.Character;

public sealed class NearbyMemberViewModel(
	KnownCharacter knownCharacter,
	bool isPinned,
	LodestoneProfile? profile,
	string? avatarUrlHash,
	bool isSearching,
	string worldName,
	string dataCenterName,
	DateTime? profileParsedAtUtc = null,
	bool isConflicted = false,
	IReadOnlyList<NameHistoryEntry>? nameHistory = null)
{
	public KnownCharacter KnownCharacter { get; } = knownCharacter;

	public bool IsPinned { get; internal set; } = isPinned;

	public bool IsConflicted { get; internal set; } = isConflicted;

	public LodestoneProfile? Profile { get; internal set; } = profile;

	public DateTime? ProfileParsedAtUtc { get; internal set; } = profileParsedAtUtc;

	public string? AvatarUrlHash { get; internal set; } = avatarUrlHash;

	public bool IsSearching { get; internal set; } = isSearching;

	public string WorldName { get; } = worldName;

	public string DataCenterName { get; } = dataCenterName;

	public IReadOnlyList<NameHistoryEntry> NameHistory { get; } =
		nameHistory ?? Array.Empty<NameHistoryEntry>();
}
