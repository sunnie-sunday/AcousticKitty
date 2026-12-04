// SPDX-License-Identifier: GPL-3.0-or-later
// SPDX-FileCopyrightText: 2026 https://echo-unvaulted.net
// SPDX-FileType: SOURCE
// SPDX-FileContributor: Contributions by /xivg/

using System;
using System.Collections.Generic;

namespace AcousticKitty.Lodestone;

public sealed record LodestoneProfile(
	ulong LodestoneId,
	string Name,
	uint HomeWorldId,
	string? AvatarUrlHash,
	bool IsPartiallyPrivate,
	ulong? FreeCompanyId,
	string? FreeCompanyName)
{
	public static LodestoneProfile BuildPartial(
		ulong lodestoneId, string name, uint homeWorldId, string? avatarUrlHash,
		ulong? freeCompanyId, string? freeCompanyName, bool isPrivate) =>
		new(lodestoneId, name, homeWorldId, avatarUrlHash, IsPartiallyPrivate: isPrivate,
			freeCompanyId, freeCompanyName);

	public static (Lazy<LodestoneProfile>? Profile, DateTime? FetchedAtUtc) ResolveOrPartial(
		CachedProfileEntry? cached, ResolvedCharacterEntry? resolved, bool isPrivate)
	{
		if (cached != null)
		{
			return (cached.Profile, cached.FetchedAtUtc);
		}

		if (resolved == null)
		{
			return (null, null);
		}

		var partial = LodestoneProfile.BuildPartial(
			resolved.LodestoneId, resolved.Name, resolved.HomeWorldId, resolved.AvatarUrlHash,
			resolved.FreeCompanyId, resolved.FreeCompanyName, isPrivate);
		return (new Lazy<LodestoneProfile>(() => partial), null);
	}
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
}

public enum GroupSearchMode
{
	Name,
	Id,
}

public sealed record GroupSearchResult(
	string Id, string Name, uint? WorldId, uint DataCenterId, IReadOnlyList<string> IconUrls);

public sealed record GroupRoster(
	string? FreeCompanyName,
	IReadOnlyList<MemberListEntry> Members,
	int PageCount,
	bool IsComplete);

public sealed record CachedProfileEntry(
	string Key, Lazy<LodestoneProfile> Profile, DateTime FetchedAtUtc);

public sealed record ResolvedCharacterEntry(
	string Key,
	string Name,
	uint HomeWorldId,
	ulong LodestoneId,
	DateTime ResolvedAtUtc,
	string? AvatarUrlHash,
	ulong? FreeCompanyId = null,
	string? FreeCompanyName = null,
	DateTime? ProfileFetchedAtUtc = null);

public sealed record PinnedProfileSnapshot(LodestoneProfile Profile, DateTime? FetchedAtUtc);

public sealed record MemberListEntry(
	ulong CharacterId,
	string Name,
	uint HomeWorldId,
	string? AvatarUrlHash,
	ulong? FreeCompanyId,
	string? FreeCompanyName);

public sealed class LodestoneDataResolutionException(string scrapedText)
	: Exception($"Could not resolve \"{scrapedText}\" to any known game data.");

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
