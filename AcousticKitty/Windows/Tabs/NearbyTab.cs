// SPDX-License-Identifier: GPL-3.0-or-later
// SPDX-FileCopyrightText: 2026 https://echo-unvaulted.net
// SPDX-FileType: SOURCE
// SPDX-FileContributor: Contributions by /xivg/

using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using AcousticKitty.Character;
using AcousticKitty.Windows.Views;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Colors;
using Dalamud.Interface.ImGuiFileDialog;
using Dalamud.Interface.Utility.Raii;

namespace AcousticKitty.Windows.Tabs;

internal sealed class NearbyTab(Plugin plugin, FileDialogManager fileDialogManager)
{
	private IReadOnlyList<NearbyMemberViewModel> displayedMembers =
		Array.Empty<NearbyMemberViewModel>();
	private IReadOnlyList<NearbyMemberViewModel>? importedMembers;
	private bool isPaused;

	private IReadOnlyList<NearbyMemberViewModel>? countedDisplayed;
	private IReadOnlyList<NearbyMemberViewModel>? countedLive;
	private string resumeLabel = "Resume view";

	private string nameFilter = string.Empty;
	private readonly FilterCache<NearbyMemberViewModel> filterCache = new();

	private readonly Dictionary<string, string> lodestoneIdInputs = new();

	private volatile string? importValidationError;
	private volatile bool isImporting;

	public void Draw()
	{
		var nearby = plugin.NearbyCharactersService;

		if (Interlocked.Exchange(ref this.importedMembers, null) is { } imported)
		{
			this.displayedMembers = imported;
			this.isPaused = true;
		}
		else if (!this.isPaused)
		{
			this.displayedMembers = nearby.CurrentlyNearby;
		}

		this.DrawFilterAndPause(nearby);

		if (this.importValidationError != null)
		{
			ImGui.TextColored(ImGuiColors.ErrorForeground, this.importValidationError);
		}

		ImGui.Spacing();

		if (this.displayedMembers.Count == 0)
		{
			ImGui.TextWrapped("No nearby players found.");
			return;
		}

		var filtered = this.filterCache.Filter(
			this.displayedMembers, this.nameFilter, member => member.KnownCharacter.Data.Name);

		if (filtered.Count == 0)
		{
			ImGui.TextWrapped("No characters match this filter.");
			return;
		}

		using (ImRaii.Child("CurrentlyNearbyResults", Vector2.Zero, true))
		{
			foreach (var member in filtered)
			{
				NearbyMemberRow.Draw(plugin, nearby, member, this.lodestoneIdInputs);
				ImGui.Separator();
			}
		}
	}

	private void DrawFilterAndPause(NearbyCharactersService nearby)
	{
		var label = this.isPaused ? this.ResumeLabel(nearby.CurrentlyNearby) : "Pause view";
		FilterAndButtonsRow.Draw(
			ref this.nameFilter,
			onFilterChanged: null,
			button: (label, true, () => this.isPaused = !this.isPaused),
			idSuffix: "NearbyPause",
			busyMessage: this.isImporting ? "Importing..." : null,
			extraButton: ("Import from file", this.OnImportClicked));
	}

	private string ResumeLabel(IReadOnlyList<NearbyMemberViewModel> live)
	{
		if (ReferenceEquals(this.displayedMembers, this.countedDisplayed) &&
			ReferenceEquals(live, this.countedLive))
		{
			return this.resumeLabel;
		}

		var shown = this.displayedMembers.Select(NearbyTab.ContentIdOf).ToHashSet();
		var current = live.Select(NearbyTab.ContentIdOf).ToHashSet();
		var waiting = new List<string>(2);
		if (current.Count(id => !shown.Contains(id)) is var arrived and > 0)
		{
			waiting.Add($"{arrived} new");
		}

		if (shown.Count(id => !current.Contains(id)) is var left and > 0)
		{
			waiting.Add($"{left} left");
		}

		this.countedDisplayed = this.displayedMembers;
		this.countedLive = live;
		this.resumeLabel = waiting.Count == 0
			? "Resume view"
			: $"Resume view ({string.Join(", ", waiting)})";
		return this.resumeLabel;
	}

	private static ulong ContentIdOf(NearbyMemberViewModel member) =>
		member.KnownCharacter.Data.ContentId;

	private void OnImportClicked()
	{
		if (this.isImporting)
		{
			return;
		}

		fileDialogManager.OpenFileDialog(
			"Import Nearby Characters",
			".json",
			(isOk, path) =>
			{
				if (isOk && !this.isImporting)
				{
					this.isImporting = true;
					_ = Task.Run(() => this.TryImport(path));
				}
			});
	}

	private void TryImport(string path)
	{
		try
		{
			var imported = PcsFile.Load(path);
			if (imported.Count == 0)
			{
				this.importValidationError = "The file contained no characters.";
				return;
			}

			this.importValidationError = null;
			var members = plugin.NearbyCharactersService.ImportSnapshots(imported);
			Volatile.Write(ref this.importedMembers, members);
		}
		catch (PcsFileException ex)
		{
			this.importValidationError = ex.Message;
		}
		catch (Exception ex)
		{
			Plugin.Log.Error(ex, "Failed to import nearby characters.");
			this.importValidationError = "The import failed, see the log for details.";
		}
		finally
		{
			this.isImporting = false;
		}
	}
}
