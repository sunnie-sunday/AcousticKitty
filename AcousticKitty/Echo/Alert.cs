// SPDX-License-Identifier: GPL-3.0-or-later
// SPDX-FileCopyrightText: 2026 https://echo-unvaulted.net
// SPDX-FileType: SOURCE
// SPDX-FileContributor: Contributions by /xivg/

using System;
using System.Collections.Generic;
using AcousticKitty.Common;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Interface.ImGuiNotification;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.UI;

namespace AcousticKitty.Echo;

public sealed class StalkerAlert(
	EchoList echoList,
	Configuration configuration,
	IChatGui chatGui,
	INotificationManager notificationManager,
	IDataManager dataManager,
	IPlayerState playerState,
	IPluginLog log)
{
	public const int MinSoundId = 1;
	public const int MaxSoundId = 16;

	private static readonly TimeSpan NotificationDuration = TimeSpan.FromSeconds(10);

	private readonly HashSet<ulong> alerted = new();
	private (uint TerritoryId, uint WorldId) zone;

	public bool IsEnabled =>
		configuration.AlertInChat || configuration.AlertNotification || configuration.AlertSound;

	public void Check(ulong contentId, IPlayerCharacter character, uint territoryId)
	{
		var currentZone = (territoryId, playerState.CurrentWorld.RowId);
		if (this.zone != currentZone)
		{
			this.zone = currentZone;
			this.alerted.Clear();
		}

		if (!this.IsEnabled || !echoList.IsPinned(contentId, null) ||
			this.alerted.Contains(contentId))
		{
			return;
		}

		var name = character.Name.TextValue;
		if (string.IsNullOrEmpty(name))
		{
			return;
		}

		this.alerted.Add(contentId);
		this.Show(name, GameDataResolver.ResolveWorldName(dataManager, character.HomeWorld.RowId));
	}

	public void Show(string name, string worldName)
	{
		if (configuration.AlertInChat)
		{
			chatGui.Print($"Stalker nearby: {name}@{worldName}", "Acoustic Kitty");
		}

		if (configuration.AlertNotification)
		{
			notificationManager.AddNotification(new Notification
			{
				Title = "Stalker nearby",
				Content = $"{name}@{worldName}",
				Type = NotificationType.Warning,
				InitialDuration = NotificationDuration,
				Minimized = false,
			});
		}

		if (configuration.AlertSound)
		{
			this.PlaySound(configuration.AlertSoundId);
		}
	}

	public void PlaySound(int soundId)
	{
		try
		{
			UIGlobals.PlayChatSoundEffect(
				(uint)Math.Clamp(soundId, MinSoundId, MaxSoundId));
		}
		catch (Exception ex)
		{
			log.Warning(ex, "Failed to play the stalker alert sound.");
		}
	}

	public void Reset() => this.alerted.Clear();
}
