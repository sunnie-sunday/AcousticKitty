// SPDX-License-Identifier: GPL-3.0-or-later
// SPDX-FileCopyrightText: 2026 https://echo-unvaulted.net
// SPDX-FileType: SOURCE
// SPDX-FileContributor: Contributions by /xivg/

using System;
using System.Collections.Generic;
using AcousticKitty.Common;

namespace AcousticKitty.Lodestone;

public sealed record LodestoneProfile
{
	public LodestoneProfile(
		ulong lodestoneId, string name, uint homeWorldId, string? avatarUrlHash,
		bool isPartiallyPrivate, ulong? freeCompanyId, string? freeCompanyName)
	{
		var freeCompanyOnOwnWorld = freeCompanyId is not { } id ||
			FreeCompanyIds.HomeWorldId(id) == homeWorldId;
		this.LodestoneId = lodestoneId;
		this.Name = name;
		this.HomeWorldId = homeWorldId;
		this.AvatarUrlHash = avatarUrlHash;
		this.IsPartiallyPrivate = isPartiallyPrivate;
		this.FreeCompanyId = freeCompanyOnOwnWorld ? freeCompanyId : null;
		this.FreeCompanyName = freeCompanyOnOwnWorld ? freeCompanyName : null;
		this.IsFreeCompanyKnown = !isPartiallyPrivate && freeCompanyOnOwnWorld;
	}

	public ulong LodestoneId { get; }
	public string Name { get; }
	public uint HomeWorldId { get; }
	public string? AvatarUrlHash { get; }
	public bool IsPartiallyPrivate { get; }
	public ulong? FreeCompanyId { get; }
	public string? FreeCompanyName { get; }

	public bool IsFreeCompanyKnown { get; }
}

public enum SocialGroupKind
{
	FreeCompany,
	Linkshell,
	CrossWorldLinkshell,
	PvpTeam,
}

public static class SocialGroupKindExtensions
{
	public static string DisplayName(this SocialGroupKind kind) => kind switch
	{
		SocialGroupKind.FreeCompany => "Free Company",
		SocialGroupKind.Linkshell => "Linkshell",
		SocialGroupKind.CrossWorldLinkshell => "Cross-world Linkshell",
		SocialGroupKind.PvpTeam => "PvP Team",
		_ => kind.ToString(),
	};

	public static bool BelongsToRegion(this SocialGroupKind kind) =>
		kind is SocialGroupKind.CrossWorldLinkshell or SocialGroupKind.PvpTeam;
}

public enum GroupSearchMode
{
	Name,
	Id,
}

public sealed record GroupSearchResult(
	string Id,
	string Name,
	uint? WorldId,
	uint? DataCenterId,
	uint? RegionId,
	IReadOnlyList<string> IconUrls);

public sealed record GroupSearchPage(
	IReadOnlyList<GroupSearchResult> Results, int Page, int PageCount, int Total);

public sealed record GroupRoster(
	GroupSearchResult? Header,
	IReadOnlyList<MemberListEntry> Members,
	int PageCount,
	bool IsComplete);

public sealed record OldLodestoneName(
	ulong LodestoneId, string Name, uint HomeWorldId, DateTime SeenUntilUtc);

public sealed record ResolvedCharacterEntry(
	string Name,
	uint HomeWorldId,
	ulong LodestoneId,
	DateTime ResolvedAtUtc,
	string? AvatarUrlHash,
	ulong? FreeCompanyId,
	string? FreeCompanyName)
{
	public LodestoneProfile ToProfile(bool isPrivate) =>
		new(
			this.LodestoneId, this.Name, this.HomeWorldId, this.AvatarUrlHash, isPrivate,
			this.FreeCompanyId, this.FreeCompanyName);
}

public sealed record MemberListEntry(
	ulong CharacterId,
	string Name,
	uint HomeWorldId,
	string? AvatarUrlHash,
	ulong? FreeCompanyId,
	string? FreeCompanyName)
{
	public LodestoneProfile ToProfile(bool isPrivate) =>
		new(
			this.CharacterId, this.Name, this.HomeWorldId, this.AvatarUrlHash, isPrivate,
			this.FreeCompanyId, this.FreeCompanyName);
}

public sealed class LodestoneDataResolutionException(string scrapedText)
	: Exception($"Could not resolve \"{scrapedText}\" to any known game data.");

public sealed class LodestoneUnrecognizedPageException()
	: Exception("The Lodestone returned an unrecognized page.");

public sealed class LodestoneNotFoundException()
	: Exception("The Lodestone returned 404 for this character.");

public sealed class LodestoneAccessRestrictedException()
	: Exception("This character has made their Lodestone profile private.");

public class LodestoneUnavailableException(
	string message, TimeSpan? retryAfter, Exception? innerException = null)
	: Exception(message, innerException)
{
	public TimeSpan? RetryAfter { get; } = retryAfter;
}

public sealed class LodestoneMaintenanceException(TimeSpan? retryAfter)
	: LodestoneUnavailableException(
		"The Lodestone is currently undergoing maintenance.", retryAfter);

public sealed class LodestoneThrottledException(TimeSpan? retryAfter)
	: LodestoneUnavailableException("The Lodestone is throttling requests.", retryAfter);

public enum LodestonePauseReason
{
	Maintenance,
	Throttled,
	Unreachable,
}

public sealed record LodestonePause(LodestonePauseReason Reason, TimeSpan Remaining)
{
	public string Describe(string requests)
	{
		var reason = this.Reason switch
		{
			LodestonePauseReason.Maintenance => "maintenance",
			LodestonePauseReason.Throttled => "throttled",
			_ => "unreachable",
		};
		var seconds = (int)Math.Ceiling(this.Remaining.TotalSeconds);
		return $"{requests} paused ({reason}), resuming in {seconds / 60}:{seconds % 60:00}.";
	}
}
