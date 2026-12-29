// SPDX-License-Identifier: GPL-3.0-or-later
// SPDX-FileCopyrightText: 2026 https://echo-unvaulted.net
// SPDX-FileType: SOURCE
// SPDX-FileContributor: Contributions by /xivg/

using System;
using System.Collections.Generic;
using System.Numerics;
using AcousticKitty.Common;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Interface.ImGuiNotification;
using Dalamud.Interface.Textures;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.UI;
using NativeCharacter = FFXIVClientStructs.FFXIV.Client.Game.Character.Character;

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

public sealed class StalkerMarker(
	Configuration configuration,
	EchoList echoList,
	IObjectTable objectTable,
	IGameGui gameGui,
	ITextureProvider textureProvider,
	ICondition condition,
	IClientState clientState,
	IDataManager dataManager) : IDisposable
{
	private const uint MarkerIconId = 240201;
	private const float MarkerSize = 40f;
	private const float NamePlateClearanceY = 60f;

	private bool isDutyTerritory;

	public void Start()
	{
		this.isDutyTerritory =
			GameDataResolver.IsDutyTerritory(dataManager, clientState.TerritoryType);
		clientState.TerritoryChanged += this.OnTerritoryChanged;
	}

	public void Dispose() => clientState.TerritoryChanged -= this.OnTerritoryChanged;

	public unsafe void Draw()
	{
		if (!configuration.AlertMarker ||
			condition[ConditionFlag.BetweenAreas] ||
			condition[ConditionFlag.BetweenAreas51] ||
			condition[ConditionFlag.DutyRecorderPlayback] ||
			condition[ConditionFlag.InDeepDungeon] ||
			this.isDutyTerritory)
		{
			return;
		}

		var localPlayer = objectTable.LocalPlayer;
		if (localPlayer == null)
		{
			return;
		}

		var icon = textureProvider.GetFromGameIcon(new GameIconLookup(MarkerIconId)).GetWrapOrDefault();
		if (icon == null)
		{
			return;
		}

		var drawList = ImGui.GetBackgroundDrawList();
		foreach (var gameObject in objectTable.PlayerObjects)
		{
			if (gameObject is not IPlayerCharacter character ||
				character.EntityId == localPlayer.EntityId)
			{
				continue;
			}

			var native = (NativeCharacter*)character.Address;
			var contentId = native->ContentId;
			if (contentId == 0 || !echoList.IsPinned(contentId, null))
			{
				continue;
			}

			var worldPos =
				character.Position + new Vector3(0f, character.HitboxRadius + 1.0f, 0f);
			if (!gameGui.WorldToScreen(worldPos, out var screenPos))
			{
				continue;
			}

			var topLeft = new Vector2(
				screenPos.X - MarkerSize / 2f,
				screenPos.Y - NamePlateClearanceY - MarkerSize);
			drawList.AddImage(
				icon.Handle, topLeft, topLeft + new Vector2(MarkerSize, MarkerSize));
		}
	}

	private void OnTerritoryChanged(uint territoryId) =>
		this.isDutyTerritory = GameDataResolver.IsDutyTerritory(dataManager, territoryId);
}
