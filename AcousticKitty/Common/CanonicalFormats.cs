// SPDX-License-Identifier: GPL-3.0-or-later
// SPDX-FileCopyrightText: 2026 https://echo-unvaulted.net
// SPDX-FileType: SOURCE
// SPDX-FileContributor: Contributions by /xivg/

using System;
using System.Globalization;
using System.Runtime.CompilerServices;
using Dalamud.Game.ClientState.Objects.Enums;
using NativeCustomizeData = FFXIVClientStructs.FFXIV.Client.Game.Character.CustomizeData;

namespace AcousticKitty.Common;

internal static class CharacterKey
{
	public static string Build(string name, uint homeWorldId) => $"{name}@{homeWorldId}";

	public static bool TryParse(string key, out string name, out uint homeWorldId)
	{
		var at = key.LastIndexOf('@');
		name = at > 0 ? key[..at] : string.Empty;
		homeWorldId = 0;
		return at > 0 && uint.TryParse(key.AsSpan(at + 1), out homeWorldId);
	}
}

internal static class FreeCompanyIds
{
	private const ulong NMask = (1UL << 47) - 1;

	public static uint HomeWorldId(ulong freeCompanyId) => (uint)((freeCompanyId >> 47) & 0xFFFF);

	public static ulong N(ulong freeCompanyId) => freeCompanyId & NMask;

	public static ulong Build(uint homeWorldId, ulong n) =>
		(1UL << 63) | ((ulong)homeWorldId << 47) | n;

	public static bool TrySplit(ulong freeCompanyId, uint homeWorldId, out long n)
	{
		n = (long)FreeCompanyIds.N(freeCompanyId);
		return FreeCompanyIds.HomeWorldId(freeCompanyId) == homeWorldId &&
			FreeCompanyIds.Build(homeWorldId, (ulong)n) == freeCompanyId;
	}

	public static string SqlBuild(string homeWorldIdColumn, string nColumn) =>
		$"((1 << 63) | ({homeWorldIdColumn} << 47) | {nColumn})";
}

internal static class AvatarHashes
{
	public static byte[]? ToStored(string? avatarUrlHash)
	{
		if (avatarUrlHash is not { Length: 32 })
		{
			return null;
		}

		try
		{
			return Convert.FromHexString(avatarUrlHash);
		}
		catch (FormatException)
		{
			return null;
		}
	}

	public static string? FromStored(byte[]? stored) =>
		stored == null ? null : Convert.ToHexStringLower(stored);
}

internal static class CustomizeEncoding
{
	public static string Encode(byte[] customize) => Convert.ToBase64String(customize);

	public static string? FromStored(byte[]? stored) =>
		stored == null ? null : CustomizeEncoding.Encode(stored);

	public static byte[]? ToStored(string? customizeBase64)
	{
		if (string.IsNullOrEmpty(customizeBase64))
		{
			return null;
		}

		try
		{
			return Convert.FromBase64String(customizeBase64);
		}
		catch (FormatException)
		{
			return null;
		}
	}

	public static byte[]? BlankWithGender(string? gender)
	{
		if (gender is not ("M" or "F"))
		{
			return null;
		}

		var bytes = new byte[Unsafe.SizeOf<NativeCustomizeData>()];
		bytes[(int)CustomizeIndex.Gender] = gender == "F" ? (byte)1 : (byte)0;
		return bytes;
	}

	public static string DecodeGender(string? customizeBase64) =>
		CustomizeEncoding.ToStored(customizeBase64) is { } bytes &&
		bytes.Length > (int)CustomizeIndex.Gender
			? bytes[(int)CustomizeIndex.Gender] == 0 ? "M" : "F"
			: string.Empty;
}

internal static class UtcTimestamp
{
	public static string Format(DateTime utcDateTime) =>
		utcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

	public static DateTime Parse(string text) =>
		DateTimeOffset.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)
			.UtcDateTime;

	public static long ToStored(DateTime utcDateTime) =>
		(utcDateTime.Ticks - DateTime.UnixEpoch.Ticks) / TimeSpan.TicksPerMillisecond;

	public static DateTime FromStored(long unixMilliseconds) =>
		DateTime.UnixEpoch.AddMilliseconds(unixMilliseconds);
}

internal static class DisplayFormat
{
	public static string Timestamp(DateTime utc) =>
		utc.ToLocalTime().ToString("MMM d, yyyy, h:mm tt", CultureInfo.InvariantCulture);
}
