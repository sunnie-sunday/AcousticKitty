// SPDX-License-Identifier: GPL-3.0-or-later
// SPDX-FileCopyrightText: 2026 https://echo-unvaulted.net
// SPDX-FileType: SOURCE
// SPDX-FileContributor: Contributions by /xivg/

using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using AcousticKitty.Common;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;

namespace AcousticKitty.Windows.Views;

internal static class PagedList
{
	public static (IReadOnlyList<T> Page, int FilteredCount, int TotalPages) Apply<T>(
		FilterCache<T> cache,
		IReadOnlyList<T> entries,
		string nameFilter,
		Func<T, string> nameSelector,
		ref int page,
		int pageSize)
	{
		var filtered = cache.Filter(entries, nameFilter, nameSelector);

		var totalPages = Math.Max(1, (filtered.Count + pageSize - 1) / pageSize);
		page = Math.Clamp(page, 0, totalPages - 1);
		var start = page * pageSize;
		var pageItems = new T[Math.Clamp(filtered.Count - start, 0, pageSize)];
		for (var i = 0; i < pageItems.Length; i++)
		{
			pageItems[i] = filtered[start + i];
		}
		return (pageItems, filtered.Count, totalPages);
	}

	public static void DrawFilterAndPagerFooter(
		ref string filterText, ref int page, int totalPages, string idSuffix)
	{
		const float FilterBoxWidth = 200f;
		ImGui.SetNextItemWidth(FilterBoxWidth);
		if (ImGui.InputText($"Filter by name##{idSuffix}", ref filterText, 128))
		{
			page = 0;
		}

		ImGui.SameLine();
		PagedList.DrawPager(ref page, totalPages, idSuffix);
	}

	public static void DrawPager(ref int page, int totalPages, string idSuffix) =>
		PagedList.DrawPager(ref page, totalPages, page < totalPages - 1, idSuffix);

	public static void DrawPager(ref int page, int? totalPages, bool hasNext, string idSuffix)
	{
		var pageLabel = totalPages is { } total ? $"Page {page + 1} / {total}" : $"Page {page + 1}";
		var style = ImGui.GetStyle();
		var previousWidth = RightAlignedButton.MeasureButtonWidth("Previous");
		var nextWidth = RightAlignedButton.MeasureButtonWidth("Next");
		var labelWidth = ImGui.CalcTextSize(pageLabel).X;
		var totalWidth =
			previousWidth + style.ItemSpacing.X + labelWidth + style.ItemSpacing.X + nextWidth;

		var availWidth = ImGui.GetContentRegionAvail().X;
		ImGui.SetCursorPosX(
			ImGui.GetCursorPosX() + RightAlignedButton.RightAlignOffset(availWidth, totalWidth));

		using (ImRaii.Disabled(page <= 0))
		{
			if (ImGui.Button($"Previous##{idSuffix}Prev"))
			{
				page--;
			}
		}

		ImGui.SameLine();
		ImGui.TextUnformatted(pageLabel);
		ImGui.SameLine();
		using (ImRaii.Disabled(!hasNext))
		{
			if (ImGui.Button($"Next##{idSuffix}Next"))
			{
				page++;
			}
		}
	}

	public static void DrawScrollableList<T>(
		string childId,
		int filteredCount,
		IReadOnlyList<T> pageItems,
		string emptyMessage,
		Action<T> drawItem,
		bool virtualizeUniformRows = false)
	{
		var footerHeight = ImGui.GetFrameHeightWithSpacing();
		using (ImRaii.Child(childId, new Vector2(0, -footerHeight), true))
		{
			if (filteredCount == 0)
			{
				ImGui.TextWrapped(emptyMessage);
			}
			else if (virtualizeUniformRows)
			{
				PagedList.DrawVirtualizedRows(pageItems, drawItem);
			}
			else
			{
				foreach (var item in pageItems)
				{
					drawItem(item);
					ImGui.Separator();
				}
			}
		}
	}

	private static void DrawVirtualizedRows<T>(IReadOnlyList<T> pageItems, Action<T> drawItem)
	{
		var clipper = ImGui.ImGuiListClipper();
		clipper.Begin(pageItems.Count);
		while (clipper.Step())
		{
			for (var i = clipper.DisplayStart; i < clipper.DisplayEnd; i++)
			{
				drawItem(pageItems[i]);
				ImGui.Separator();
			}
		}

		clipper.End();
		clipper.Destroy();
	}
}

internal sealed class FilterCache<T>
{
	private string previousFilter = string.Empty;
	private IReadOnlyList<T> previousSource = Array.Empty<T>();
	private IReadOnlyList<T> previousResult = Array.Empty<T>();

	public IReadOnlyList<T> Filter(
		IReadOnlyList<T> source, string filterText, Func<T, string> nameSelector)
	{
		if (string.IsNullOrEmpty(filterText))
		{
			this.previousFilter = string.Empty;
			this.previousSource = source;
			this.previousResult = source;
			return source;
		}

		if (filterText == this.previousFilter && ReferenceEquals(source, this.previousSource))
		{
			return this.previousResult;
		}

		var extendsPrevious = ReferenceEquals(source, this.previousSource) &&
			this.previousFilter.Length > 0 &&
			filterText.StartsWith(this.previousFilter, StringComparison.OrdinalIgnoreCase);
		var searchBase = extendsPrevious ? this.previousResult : source;

		var filtered = searchBase
			.Where(item => NameFilter.Matches(nameSelector(item), filterText))
			.ToArray();
		this.previousFilter = filterText;
		this.previousSource = source;
		this.previousResult = filtered;
		return filtered;
	}
}
