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

	public bool IsPinned { get; } = isPinned;

	public bool IsConflicted { get; } = isConflicted;

	public LodestoneProfile? Profile { get; } = profile;

	public DateTime? ProfileParsedAtUtc { get; } = profileParsedAtUtc;

	public string? AvatarUrlHash { get; } = avatarUrlHash;

	public bool IsSearching { get; } = isSearching;

	public string WorldName { get; } = worldName;

	public string DataCenterName { get; } = dataCenterName;

	public IReadOnlyList<NameHistoryEntry> NameHistory { get; } =
		nameHistory ?? Array.Empty<NameHistoryEntry>();
}
