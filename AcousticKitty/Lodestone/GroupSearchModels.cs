// SPDX-License-Identifier: GPL-3.0-or-later
// SPDX-FileCopyrightText: 2026 https://echo-unvaulted.net
// SPDX-FileType: SOURCE
// SPDX-FileContributor: Contributions by /xivg/

using System;
using System.Collections.Generic;
using AcousticKitty.Character;

namespace AcousticKitty.Lodestone;

public sealed record RosterFetch(SocialGroupKind Kind, string GroupId, string Name);
public sealed record ProfileFetchProgress(int Done, int Total);

public enum GroupSearchState
{
	Idle,
	SearchingGroups,
	AwaitingSelection,
	FetchingRoster,
	FetchingProfiles,
	Ready,
	NoMembers,
	NotFound,
	Error,
	Cancelled,
}

public sealed class GroupMemberViewModel(MemberListEntry entry)
{
	public MemberListEntry Entry { get; } = entry;

	public bool IsPinned { get; internal set; }
	public bool IsConflicted { get; internal set; }
	public bool IsFetchingProfile { get; internal set; }

	public LodestoneProfile? Profile { get; internal set; }
	public DateTime? ProfileParsedAtUtc { get; internal set; }
	public KnownCharacter? KnownCharacter { get; internal set; }
	public IReadOnlyList<NameHistoryEntry>? NameHistory { get; internal set; }
}
