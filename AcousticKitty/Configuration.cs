// SPDX-License-Identifier: GPL-3.0-or-later
// SPDX-FileCopyrightText: 2026 https://echo-unvaulted.net
// SPDX-FileType: SOURCE
// SPDX-FileContributor: Contributions by /xivg/

using System;
using Dalamud.Configuration;

namespace AcousticKitty;

public enum QueueMode
{
	Auto,
	Manual,
}

[Serializable]
public sealed class Configuration : IPluginConfiguration
{
	public int Version { get; set; } = 1;

	public QueueMode NearbySearchMode { get; set; } = QueueMode.Auto;
	public QueueMode RosterQueueMode { get; set; } = QueueMode.Auto;

	public bool AlertInChat { get; set; } = true;
	public bool AlertNotification { get; set; } = true;
	public bool AlertMarker { get; set; } = true;
	public bool AlertSound { get; set; } = false;
	public int AlertSoundId { get; set; } = 4;

	public string? ReportAppliedFor { get; set; }

	public void Save()
	{
		Plugin.PluginInterface.SavePluginConfig(this);
	}
}
