// SPDX-License-Identifier: GPL-3.0-or-later
// SPDX-FileCopyrightText: 2026 https://echo-unvaulted.net
// SPDX-FileType: SOURCE
// SPDX-FileContributor: Contributions by /xivg/

using Dalamud.Bindings.ImGui;

namespace AcousticKitty.Windows.Tabs;

internal sealed class SettingsTab(Plugin plugin)
{
	public void Draw()
	{
		var configuration = plugin.Configuration;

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
			"Manual looks up characters when using \"Start Lodestone queue\" on the Queue tab.");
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
			"Manual fetches background rosters when using \"Start roster queue\" on the Queue tab.");
		ImGui.TextWrapped(
			"Auto fetches them passively in the background to find hidden characters.");
		ImGui.EndDisabled();
	}
}
