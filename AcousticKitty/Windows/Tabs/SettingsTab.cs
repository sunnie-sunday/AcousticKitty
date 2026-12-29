// SPDX-License-Identifier: GPL-3.0-or-later
// SPDX-FileCopyrightText: 2026 https://echo-unvaulted.net
// SPDX-FileType: SOURCE
// SPDX-FileContributor: Contributions by /xivg/

using System;
using AcousticKitty.Echo;
using Dalamud.Bindings.ImGui;

namespace AcousticKitty.Windows.Tabs;

internal sealed class SettingsTab(Plugin plugin)
{
	public void Draw()
	{
		var configuration = plugin.Configuration;

		this.DrawAlerts(configuration);

		ImGui.Spacing();
		ImGui.Separator();
		ImGui.Spacing();

		ImGui.TextUnformatted("Lodestone queue mode");
		ImGui.Spacing();

		if (ImGui.RadioButton(
			"Manual", configuration.NearbySearchMode == QueueMode.Manual))
		{
			configuration.NearbySearchMode = QueueMode.Manual;
			configuration.Save();
		}

		ImGui.SameLine();
		if (ImGui.RadioButton("Auto", configuration.NearbySearchMode == QueueMode.Auto))
		{
			configuration.NearbySearchMode = QueueMode.Auto;
			configuration.Save();
			plugin.NearbyCharactersService.RunSearchOnce();
		}

		ImGui.BeginDisabled();
		ImGui.TextWrapped(
			"Manual looks up characters when using \"Start Lodestone queue\" on the Queues tab.");
		ImGui.TextWrapped("Auto looks up every nearby player passively in the background.");
		ImGui.EndDisabled();

		ImGui.Spacing();
		ImGui.Separator();
		ImGui.Spacing();

		ImGui.TextUnformatted("Roster queue mode");
		ImGui.Spacing();

		if (ImGui.RadioButton(
			"Manual##RosterQueueMode", configuration.RosterQueueMode == QueueMode.Manual))
		{
			configuration.RosterQueueMode = QueueMode.Manual;
			configuration.Save();
		}

		ImGui.SameLine();
		if (ImGui.RadioButton(
			"Auto##RosterQueueMode", configuration.RosterQueueMode == QueueMode.Auto))
		{
			configuration.RosterQueueMode = QueueMode.Auto;
			configuration.Save();
			plugin.RosterQueue.Start();
		}

		ImGui.BeginDisabled();
		ImGui.TextWrapped(
			"Manual fetches background rosters when using \"Start roster queue\" on the Queues tab.");
		ImGui.TextWrapped("Auto fetches them passively in the background to find hidden characters.");
		ImGui.EndDisabled();
	}

	private void DrawAlerts(Configuration configuration)
	{
		ImGui.TextUnformatted("Stalker alerts");
		ImGui.Spacing();

		var inChat = configuration.AlertInChat;
		if (ImGui.Checkbox("Chat message", ref inChat))
		{
			configuration.AlertInChat = inChat;
			configuration.Save();
		}

		ImGui.SameLine();
		var notification = configuration.AlertNotification;
		if (ImGui.Checkbox("Notification", ref notification))
		{
			configuration.AlertNotification = notification;
			configuration.Save();
		}

		ImGui.SameLine();
		var marker = configuration.AlertMarker;
		if (ImGui.Checkbox("Marker", ref marker))
		{
			configuration.AlertMarker = marker;
			configuration.Save();
		}

		ImGui.SameLine();
		var sound = configuration.AlertSound;
		if (ImGui.Checkbox("Sound", ref sound))
		{
			configuration.AlertSound = sound;
			configuration.Save();
		}

		var soundId = Math.Clamp(
			configuration.AlertSoundId, StalkerAlert.MinSoundId, StalkerAlert.MaxSoundId);
		ImGui.BeginDisabled(!configuration.AlertSound);
		ImGui.SetNextItemWidth(100f);
		if (ImGui.BeginCombo("##AlertSoundId", $"Sound {soundId}"))
		{
			for (var id = StalkerAlert.MinSoundId; id <= StalkerAlert.MaxSoundId; id++)
			{
				var isSelected = id == soundId;
				if (ImGui.Selectable($"Sound {id}", isSelected))
				{
					configuration.AlertSoundId = id;
					configuration.Save();
				}

				if (isSelected)
				{
					ImGui.SetItemDefaultFocus();
				}
			}

			ImGui.EndCombo();
		}

		ImGui.EndDisabled();

		ImGui.SameLine();
		ImGui.BeginDisabled(!plugin.StalkerAlert.IsEnabled);
		if (ImGui.Button("Test"))
		{
			plugin.StalkerAlert.Show("Test Character", "World");
		}

		ImGui.EndDisabled();

		ImGui.Spacing();

		ImGui.BeginDisabled();
		ImGui.TextWrapped("Warns you once per zone when a known stalker is nearby. Only you can see it.");
		ImGui.TextWrapped("Markers won't show in battle.");
		ImGui.EndDisabled();
	}
}
