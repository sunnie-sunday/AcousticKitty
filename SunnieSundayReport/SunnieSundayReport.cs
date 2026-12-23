// SPDX-License-Identifier: GPL-3.0-or-later
// SPDX-FileCopyrightText: 2026 https://echo-unvaulted.net
// SPDX-FileType: SOURCE
// SPDX-FileContributor: Contributions by /xivg/

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using SQLite;

namespace AcousticKitty.Echo;

internal static class SunnieSundayReport
{
	private const string FrontMatterFence = "---";
	private const int AvatarHashLength = 32;

	public static int Main(string[] args)
	{
		if (args.Length != 3 || string.IsNullOrWhiteSpace(args[2]))
		{
			Console.Error.WriteLine(
				"Usage: SunnieSundayReport <report clone> <output .db3> <report version>");
			return 2;
		}

		if (SunnieSundayReport.ReadCommitTime(args[0]) is not { } committedAt)
		{
			Console.Error.WriteLine(
				$"SunnieSundayReport: can't read the commit time of {args[0]} with git.");
			return 1;
		}

		if (SunnieSundayReport.RunGit(args[0], "status", "--porcelain") != string.Empty)
		{
			Console.Error.WriteLine(
				$"SunnieSundayReport: {args[0]} is incomplete or modified, delete it to clone " +
				"it again.");
			return 1;
		}

		var charactersDirectory = Path.Combine(args[0], "content", "characters");
		var rows = Directory.EnumerateFiles(charactersDirectory, "*.md")
			.Where(path => !Path.GetFileName(path).StartsWith('_'))
			.Select(SunnieSundayReport.ReadCharacter)
			.OrderBy(row => row.LodestoneId)
			.ToList();
		if (rows.GroupBy(row => row.ContentId).FirstOrDefault(group => group.Count() > 1) is
			{ } duplicates)
		{
			throw new InvalidDataException(
				$"{charactersDirectory}: content_id {duplicates.Key} is on several pages: " +
				$"{string.Join(", ", duplicates.Select(row => row.Name))}.");
		}

		var report = new ReportRow
		{
			Version = args[2],
			CommittedAt = committedAt.ToUnixTimeMilliseconds(),
		};
		SunnieSundayReport.Write(rows, report, args[1]);
		Console.WriteLine(
			$"SunnieSundayReport: wrote {rows.Count} pin(s) from report {report.Version} " +
			$"({committedAt.UtcDateTime:yyyy-MM-ddTHH:mm:ssZ}) to {args[1]}.");
		return 0;
	}

	private static DateTimeOffset? ReadCommitTime(string clone) =>
		DateTimeOffset.TryParse(
			SunnieSundayReport.RunGit(clone, "log", "-1", "--format=%cI"),
			CultureInfo.InvariantCulture, DateTimeStyles.None, out var committedAt)
			? committedAt
			: null;

	private static string? RunGit(string clone, params string[] arguments)
	{
		var start = new ProcessStartInfo("git") { RedirectStandardOutput = true };
		foreach (var argument in new[] { "-C", clone }.Concat(arguments))
		{
			start.ArgumentList.Add(argument);
		}

		using var git = Process.Start(start);
		if (git == null)
		{
			return null;
		}

		var output = git.StandardOutput.ReadToEnd().Trim();
		git.WaitForExit();
		return git.ExitCode == 0 ? output : null;
	}

	private static PinRow ReadCharacter(string path)
	{
		var fields = SunnieSundayReport.ReadFrontMatter(path, File.ReadAllText(path));

		return new PinRow
		{
			LodestoneId = SunnieSundayReport.ReadNumber<long>(
				path,
				SunnieSundayReport.ReadString(path, fields, "lodestone_id"),
				"a Lodestone ID"),
			ContentId = SunnieSundayReport.ReadNumber<long>(
				path,
				SunnieSundayReport.ReadString(path, fields, "content_id"),
				"a ContentID"),
			Name = SunnieSundayReport.ReadString(path, fields, "name"),
			HomeWorld = SunnieSundayReport.ReadString(path, fields, "world"),
			AvatarUrlHash = SunnieSundayReport.ReadAvatarHash(path, fields),
			FreeCompanyId =
				SunnieSundayReport.ReadOptionalString(path, fields, "fc_lodestone_id") is { } fcId
					? unchecked((long)SunnieSundayReport.ReadNumber<ulong>(
						path, fcId, "a Free Company ID"))
					: null,
			FreeCompanyName = SunnieSundayReport.ReadOptionalString(path, fields, "fc_name"),
			LodestoneStatus = SunnieSundayReport.ReadStatus(path, fields),
			Transfers = SunnieSundayReport.ReadList(path, fields, "transfers"),
			Aka = SunnieSundayReport.ReadList(path, fields, "aka"),
		};
	}

	private static string ReadAvatarHash(
		string path, IReadOnlyDictionary<string, string> fields)
	{
		var hash = SunnieSundayReport.ReadString(path, fields, "avatar");
		return hash.Length == AvatarHashLength && hash.All(char.IsAsciiHexDigitLower)
			? hash
			: throw new InvalidDataException(
				$"{path}: '{hash}' isn't an avatar hash ({AvatarHashLength} lowercase " +
				"hexadecimal digits).");
	}

	private static PinStatus ReadStatus(string path, IReadOnlyDictionary<string, string> fields) =>
		SunnieSundayReport.ReadOptionalString(path, fields, "lodestone_status") switch
		{
			null => PinStatus.Public,
			"private" => PinStatus.Private,
			"deleted" => PinStatus.Deleted,
			var other => throw new InvalidDataException(
				$"{path}: '{other}' isn't a lodestone_status (private or deleted)."),
		};

	private static string? ReadList(
		string path, IReadOnlyDictionary<string, string> fields, string key)
	{
		if (!fields.TryGetValue(key, out var raw))
		{
			return null;
		}

		string[]? items;
		try
		{
			items = JsonSerializer.Deserialize<string[]>(raw);
		}
		catch (JsonException)
		{
			items = null;
		}

		if (items == null || items.Any(string.IsNullOrWhiteSpace))
		{
			throw new InvalidDataException(
				$"{path}: '{key}' isn't a list of quoted names, such as [\"A\", \"B\"].");
		}

		return items.Length == 0 ? null : JsonSerializer.Serialize(items);
	}

	private static T ReadNumber<T>(string path, string text, string description)
		where T : INumber<T>
	{
		if (!T.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ||
			number <= T.Zero)
		{
			throw new InvalidDataException($"{path}: '{text}' isn't {description}.");
		}

		return number;
	}

	private static Dictionary<string, string> ReadFrontMatter(string path, string text)
	{
		using var reader = new StringReader(text);
		if (reader.ReadLine()?.Trim() != FrontMatterFence)
		{
			throw new InvalidDataException($"{path}: missing front matter.");
		}

		var fields = new Dictionary<string, string>(StringComparer.Ordinal);
		while (reader.ReadLine() is { } line)
		{
			if (line.Trim() == FrontMatterFence)
			{
				return fields;
			}

			var separator = line.IndexOf(':');
			if (separator > 0 &&
				!fields.TryAdd(line[..separator].Trim(), line[(separator + 1)..].Trim()))
			{
				throw new InvalidDataException(
					$"{path}: '{line[..separator].Trim()}' is there twice.");
			}
		}

		throw new InvalidDataException($"{path}: unterminated front matter.");
	}

	private static string ReadString(
		string path, IReadOnlyDictionary<string, string> fields, string key) =>
		SunnieSundayReport.ReadOptionalString(path, fields, key) ??
		throw new InvalidDataException($"{path}: missing '{key}'.");

	private static string? ReadOptionalString(
		string path, IReadOnlyDictionary<string, string> fields, string key)
	{
		if (!fields.TryGetValue(key, out var raw))
		{
			return null;
		}

		if (raw.Length < 2 || raw[0] != '"' || raw[^1] != '"' ||
			raw.AsSpan(1, raw.Length - 2).ContainsAny('"', '\\'))
		{
			throw new InvalidDataException(
				$"{path}: '{key}' isn't a plain \"quoted\" value: {raw}");
		}

		var value = raw[1..^1];
		if (string.IsNullOrWhiteSpace(value))
		{
			throw new InvalidDataException($"{path}: '{key}' is empty.");
		}

		return value;
	}

	private static void Write(IEnumerable<PinRow> rows, ReportRow report, string databasePath)
	{
		Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(databasePath))!);
		File.Delete(databasePath);
		using var connection = new SQLiteConnection(databasePath);
		connection.CreateTable<PinRow>();
		connection.CreateTable<ReportRow>();
		connection.InsertAll(rows);
		connection.Insert(report);
	}
}
