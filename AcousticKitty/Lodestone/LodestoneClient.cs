// SPDX-License-Identifier: GPL-3.0-or-later
// SPDX-FileCopyrightText: 2026 https://echo-unvaulted.net
// SPDX-FileType: SOURCE
// SPDX-FileContributor: Contributions by /xivg/

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using AcousticKitty.Common;
using Dalamud.Plugin.Services;

namespace AcousticKitty.Lodestone;

#region Interface

public interface ILodestoneClient
{
	Task<MemberListEntry?> SearchCharacterAsync(
		string characterName,
		string worldName,
		IDataManager dataManager,
		CancellationToken cancellationToken);

	Task<ulong?> SearchCharacterIdAsync(
		string characterName,
		string worldName,
		IDataManager dataManager,
		CancellationToken cancellationToken);

	Task<LodestoneProfile> GetProfileAsync(
		ulong lodestoneId,
		IDataManager dataManager,
		CancellationToken cancellationToken);

	Task<GroupSearchPage> SearchGroupAsync(
		SocialGroupKind kind,
		string name,
		string? dataCenterOrRegion,
		int page,
		IDataManager dataManager,
		CancellationToken cancellationToken);

	Task<GroupRoster> GetGroupRosterAsync(
		SocialGroupKind kind,
		string groupId,
		int maxPages,
		IDataManager dataManager,
		Action<IReadOnlyList<MemberListEntry>, GroupSearchResult?> onPageFetched,
		bool highPriority,
		CancellationToken cancellationToken);

	Task<byte[]> GetAvatarBytesAsync(string avatarUrl, bool highPriority, CancellationToken cancellationToken);

	Task WaitUntilAvailableAsync(CancellationToken cancellationToken);
}

#endregion

public sealed class LodestoneClient(IPluginLog log)
	: ILodestoneClient, IDisposable
{
	private const string Host = "na.finalfantasyxiv.com";
	private const string HeavyTrafficText = "The server is experiencing unusually heavy traffic";
	private const int AvatarBurst = 50;
	private const int MaxConnectionsPerHost = 6;
	private const string UserAgent =
		"Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) " +
		"Chrome/156.0.0.0 Safari/537.36 Edg/156.0.0.0";

	private readonly RateLimiter profileRateLimiter = new(TimeSpan.FromSeconds(1));
	private readonly RateLimiter rosterRateLimiter = new(TimeSpan.FromSeconds(1));
	private readonly RateLimiter avatarRateLimiter = new(TimeSpan.FromSeconds(1), AvatarBurst);

	private readonly RequestPause pagePause = new();
	private readonly RequestPause avatarPause = new();

	private readonly object clientGate = new();

	private HttpClient? cachedClient;

	#region Endpoints

	public async Task<MemberListEntry?> SearchCharacterAsync(
		string characterName,
		string worldName,
		IDataManager dataManager,
		CancellationToken cancellationToken)
	{
		var url = $"https://{Host}/lodestone/character/" +
			$"?q={Uri.EscapeDataString(characterName)}&worldname={Uri.EscapeDataString(worldName)}";
		var html = await this.GetStringAsync(url, this.profileRateLimiter, cancellationToken)
			.ConfigureAwait(false);
		return LodestoneParser.FindCharacterEntry(dataManager, html, characterName, worldName);
	}

	public async Task<ulong?> SearchCharacterIdAsync(
		string characterName,
		string worldName,
		IDataManager dataManager,
		CancellationToken cancellationToken) =>
		(await this.SearchCharacterAsync(characterName, worldName, dataManager, cancellationToken)
			.ConfigureAwait(false))
		?.CharacterId;

	public async Task<LodestoneProfile> GetProfileAsync(
		ulong lodestoneId,
		IDataManager dataManager,
		CancellationToken cancellationToken)
	{
		var url = $"https://{Host}/lodestone/character/{lodestoneId}/";
		var html = await this.GetStringAsync(url, this.profileRateLimiter, cancellationToken)
			.ConfigureAwait(false);
		return LodestoneParser.ParseProfile(dataManager, html, lodestoneId);
	}

	public async Task<GroupSearchPage> SearchGroupAsync(
		SocialGroupKind kind,
		string name,
		string? dataCenterOrRegion,
		int page,
		IDataManager dataManager,
		CancellationToken cancellationToken)
	{
		var byRegion = kind.BelongsToRegion();
		var paramName = byRegion ? "dcname" : "worldname";
		var filter = string.IsNullOrWhiteSpace(dataCenterOrRegion)
			? string.Empty
			: Uri.EscapeDataString(byRegion
				? "_region_" + (GameDataResolver.TryResolveRegionId(dataManager, dataCenterOrRegion)
					?? throw new LodestoneDataResolutionException(dataCenterOrRegion))
				: $"_dc_{dataCenterOrRegion}");
		var url = $"https://{Host}/lodestone/{GetGroupUrlSegment(kind)}/" +
			$"?q={Uri.EscapeDataString(name)}&{paramName}={filter}&page={page}";

		var html = await this.GetStringAsync(url, this.rosterRateLimiter, cancellationToken)
			.ConfigureAwait(false);
		return LodestoneParser.ParseGroupSearchPage(dataManager, html, kind);
	}

	public async Task<GroupRoster> GetGroupRosterAsync(
		SocialGroupKind kind,
		string groupId,
		int maxPages,
		IDataManager dataManager,
		Action<IReadOnlyList<MemberListEntry>, GroupSearchResult?> onPageFetched,
		bool highPriority,
		CancellationToken cancellationToken)
	{
		var firstPageHtml = await this
			.GetGroupMemberPageHtmlAsync(kind, groupId, 1, highPriority, cancellationToken)
			.ConfigureAwait(false);

		var header = LodestoneParser.ParseRosterHeader(dataManager, firstPageHtml, kind, groupId);

		var firstPageMembers = LodestoneParser.ParseMemberListEntries(dataManager, firstPageHtml);
		var members = new List<MemberListEntry>(firstPageMembers);
		onPageFetched(firstPageMembers, header);

		var pageCount = LodestoneParser.ParsePageCount(firstPageHtml);
		var totalPages = Math.Min(pageCount, maxPages);
		for (var page = 2; page <= totalPages; page++)
		{
			var html = await this
				.GetGroupMemberPageHtmlAsync(kind, groupId, page, highPriority, cancellationToken)
				.ConfigureAwait(false);
			var pageMembers = LodestoneParser.ParseMemberListEntries(dataManager, html);
			members.AddRange(pageMembers);
			onPageFetched(pageMembers, header);
		}

		return new GroupRoster(header, members, pageCount, pageCount <= maxPages);
	}

	private Task<string> GetGroupMemberPageHtmlAsync(
		SocialGroupKind kind,
		string groupId,
		int page,
		bool highPriority,
		CancellationToken cancellationToken)
	{
		var memberSegment = kind == SocialGroupKind.FreeCompany ? "member/" : string.Empty;
		var url = $"https://{Host}/lodestone/{GetGroupUrlSegment(kind)}/{groupId}/" +
			$"{memberSegment}?page={page}";
		return this.GetStringAsync(url, this.rosterRateLimiter, cancellationToken, highPriority);
	}

	public async Task<byte[]> GetAvatarBytesAsync(
		string avatarUrl,
		bool highPriority,
		CancellationToken cancellationToken)
	{
		await this.WaitForRequestSlotAsync(
				this.avatarPause, this.avatarRateLimiter, highPriority, cancellationToken)
			.ConfigureAwait(false);
		try
		{
			var bytes = await this.SendForBytesAsync(avatarUrl, cancellationToken).ConfigureAwait(false);
			this.avatarPause.Reset();
			return bytes;
		}
		catch (LodestoneUnavailableException ex)
		{
			this.Pause(this.avatarPause, "avatar", ex);
			throw;
		}
	}

	public Task WaitUntilAvailableAsync(CancellationToken cancellationToken) =>
		this.pagePause.WaitAsync(cancellationToken);

	public LodestonePause? PagePause => this.pagePause.Current;
	public LodestonePause? AvatarPause => this.avatarPause.Current;

	#endregion

	#region Plumbing

	private static string GetGroupUrlSegment(SocialGroupKind kind) => kind switch
	{
		SocialGroupKind.FreeCompany => "freecompany",
		SocialGroupKind.Linkshell => "linkshell",
		SocialGroupKind.CrossWorldLinkshell => "crossworld_linkshell",
		SocialGroupKind.PvpTeam => "pvpteam",
		_ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
	};

	private async Task<string> GetStringAsync(
		string url, RateLimiter rateLimiter, CancellationToken cancellationToken,
		bool highPriority = true)
	{
		await this.WaitForRequestSlotAsync(
				this.pagePause, rateLimiter, highPriority, cancellationToken)
			.ConfigureAwait(false);
		try
		{
			var body = await this.SendAsync(url, cancellationToken).ConfigureAwait(false);
			this.pagePause.Reset();
			return body;
		}
		catch (LodestoneUnavailableException ex)
		{
			this.Pause(this.pagePause, "Lodestone", ex);
			throw;
		}
	}

	private async Task WaitForRequestSlotAsync(
		RequestPause pause, RateLimiter rateLimiter, bool highPriority,
		CancellationToken cancellationToken)
	{
		while (true)
		{
			await pause.WaitAsync(cancellationToken).ConfigureAwait(false);
			await rateLimiter.WaitAsync(highPriority, cancellationToken).ConfigureAwait(false);
			if (pause.Remaining <= TimeSpan.Zero)
			{
				return;
			}
		}
	}

	private void Pause(RequestPause pause, string requests, LodestoneUnavailableException ex)
	{
		if (pause.Start(ex) is { } delay)
		{
			log.Warning($"Pausing {requests} requests for {delay.TotalSeconds:0} s: {ex.Message}");
		}
	}

	private async Task<string> SendAsync(string url, CancellationToken cancellationToken)
	{
		var client = this.GetOrCreateHttpClient();
		var stopwatch = Stopwatch.StartNew();
		using var response = await LodestoneClient
			.WithNetworkErrorsAsUnavailableAsync(
				() => client.GetAsync(
					url, HttpCompletionOption.ResponseHeadersRead, cancellationToken),
				cancellationToken)
			.ConfigureAwait(false);

		try
		{
			var body = await LodestoneClient
				.WithNetworkErrorsAsUnavailableAsync(
					() => response.Content.ReadAsStringAsync(cancellationToken), cancellationToken)
				.ConfigureAwait(false);
			LodestoneClient.ThrowIfFailed(response, body);
			return body;
		}
		finally
		{
			log.Debug(
				$"Lodestone GET {url} -> {(int)response.StatusCode} {response.ReasonPhrase} " +
				$"({stopwatch.ElapsedMilliseconds} ms)");
		}
	}

	private async Task<byte[]> SendForBytesAsync(string url, CancellationToken cancellationToken)
	{
		var client = this.GetOrCreateHttpClient();
		using var request = new HttpRequestMessage(HttpMethod.Get, url)
		{
			Version = HttpVersion.Version20,
			VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
		};
		using var response = await LodestoneClient
			.WithNetworkErrorsAsUnavailableAsync(
				() => client.SendAsync(
					request, HttpCompletionOption.ResponseHeadersRead, cancellationToken),
				cancellationToken)
			.ConfigureAwait(false);
		var bytes = await LodestoneClient
			.WithNetworkErrorsAsUnavailableAsync(
				() => response.Content.ReadAsByteArrayAsync(cancellationToken), cancellationToken)
			.ConfigureAwait(false);
		LodestoneClient.ThrowIfFailed(response, string.Empty);
		return bytes;
	}

	private static async Task<T> WithNetworkErrorsAsUnavailableAsync<T>(
		Func<Task<T>> request, CancellationToken cancellationToken)
	{
		try
		{
			return await request().ConfigureAwait(false);
		}
		catch (HttpRequestException ex)
		{
			throw new LodestoneUnavailableException(
				$"The Lodestone could not be reached: {ex.Message}", null, ex);
		}
		catch (IOException ex)
		{
			throw new LodestoneUnavailableException(
				$"The connection to the Lodestone was interrupted: {ex.Message}", null, ex);
		}
		catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
		{
			throw new LodestoneUnavailableException(
				"The Lodestone did not respond in time.", null, ex);
		}
	}

	// Error handling based on Simbiat/lodestone-parser: https://github.com/Simbiat/lodestone-parser
	private static void ThrowIfFailed(HttpResponseMessage response, string body)
	{
		if (response.IsSuccessStatusCode)
		{
			return;
		}

		var statusCode = (int)response.StatusCode;
		var retryAfter = LodestoneClient.GetRetryAfter(response);
		if (response.StatusCode == HttpStatusCode.TooManyRequests ||
			body.Contains(HeavyTrafficText, StringComparison.OrdinalIgnoreCase))
		{
			throw new LodestoneThrottledException(retryAfter);
		}

		if (response.StatusCode == HttpStatusCode.NotFound)
		{
			throw new LodestoneNotFoundException();
		}

		if (response.StatusCode == HttpStatusCode.Forbidden)
		{
			throw LodestoneClient.IsLodestonePage(body)
				? new LodestoneAccessRestrictedException()
				: new LodestoneThrottledException(retryAfter);
		}

		if (response.StatusCode == HttpStatusCode.ServiceUnavailable)
		{
			throw new LodestoneMaintenanceException(retryAfter);
		}

		if (statusCode >= 500)
		{
			throw new LodestoneUnavailableException(
				$"The Lodestone returned {statusCode} {response.ReasonPhrase}.", retryAfter);
		}

		response.EnsureSuccessStatusCode();
	}

	private static bool IsLodestonePage(string body) =>
		body.Contains("error__heading", StringComparison.Ordinal) ||
		body.Contains("parts__zero", StringComparison.Ordinal);

	private static TimeSpan? GetRetryAfter(HttpResponseMessage response) =>
		response.Headers.RetryAfter switch
		{
			{ Delta: { } delta } => delta,
			{ Date: { } date } when date > DateTimeOffset.UtcNow => date - DateTimeOffset.UtcNow,
			{ Date: not null } => TimeSpan.Zero,
			_ => null,
		};

	private HttpClient GetOrCreateHttpClient()
	{
		if (this.cachedClient != null)
		{
			return this.cachedClient;
		}

		lock (this.clientGate)
		{
			if (this.cachedClient != null)
			{
				return this.cachedClient;
			}

			var handler = new SocketsHttpHandler
			{
				AutomaticDecompression = DecompressionMethods.All,
				ConnectTimeout = TimeSpan.FromSeconds(15),
				MaxConnectionsPerServer = MaxConnectionsPerHost,
			};
			var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
			client.DefaultRequestHeaders.UserAgent.ParseAdd(LodestoneClient.UserAgent);
			client.DefaultRequestHeaders.AcceptLanguage.ParseAdd("en-US,en;q=0.9");

			this.cachedClient = client;
			return client;
		}
	}

	public void Dispose()
	{
		this.cachedClient?.Dispose();
	}

	#endregion
}
