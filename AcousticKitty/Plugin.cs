// SPDX-License-Identifier: GPL-3.0-or-later
// SPDX-FileCopyrightText: 2026 https://echo-unvaulted.net
// SPDX-FileType: SOURCE
// SPDX-FileContributor: Contributions by /xivg/

using AcousticKitty.Character;
using AcousticKitty.Common;
using AcousticKitty.Lodestone;
using AcousticKitty.Migrations;
using AcousticKitty.Echo;
using AcousticKitty.Windows;
using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;

namespace AcousticKitty;

// Plugin scaffolding based on goatcorp/SamplePlugin: https://github.com/goatcorp/SamplePlugin
public sealed class Plugin : IDalamudPlugin
{
	#region Dalamud Services

	[PluginService]
	internal static IDalamudPluginInterface PluginInterface { get; private set; } = null!;
	[PluginService] internal static ICommandManager CommandManager { get; private set; } = null!;
	[PluginService] internal static IClientState ClientState { get; private set; } = null!;
	[PluginService] internal static ICondition Condition { get; private set; } = null!;
	[PluginService] internal static IPlayerState PlayerState { get; private set; } = null!;
	[PluginService] internal static IObjectTable ObjectTable { get; private set; } = null!;
	[PluginService] internal static IFramework Framework { get; private set; } = null!;
	[PluginService] internal static ITextureProvider TextureProvider { get; private set; } = null!;
	[PluginService] internal static IDataManager DataManager { get; private set; } = null!;
	[PluginService] internal static IPluginLog Log { get; private set; } = null!;

	#endregion

	#region Plugin Services

	private const string CommandName = "/akitty";

	public Configuration Configuration { get; }

	public readonly WindowSystem WindowSystem = new("AcousticKitty");

	internal LodestoneClient LodestoneClient { get; }
	internal AvatarTextureCache AvatarTextureCache { get; }

	internal AvatarRequestBoard AvatarRequests { get; }
	internal GroupSearchService GroupSearchService { get; }
	internal NearbyCharactersService NearbyCharactersService { get; }
	internal DatabaseOverviewService DatabaseOverviewService { get; }
	internal ProfileRefresh ProfileRefresh { get; }
	internal MemberProfileQueue MemberProfiles { get; }
	internal RosterQueue RosterQueue { get; }

	private readonly LodestoneCache lodestoneCache;
	private readonly EchoList echoList;
	private readonly CharacterDirectory characterDirectory;
	private readonly AvatarWorldHistoryService avatarWorldHistoryService;
	private readonly MainWindow mainWindow;

	#endregion

	#region Lifecycle

	public Plugin()
	{
		this.Configuration = PluginInterface.GetPluginConfig() as Configuration ?? new Configuration();

		this.lodestoneCache = new LodestoneCache(PluginInterface.ConfigDirectory.FullName, Log);
		try
		{
			this.characterDirectory =
				new CharacterDirectory(PluginInterface.ConfigDirectory.FullName, Log);
		}
		catch
		{
			this.lodestoneCache.Dispose();
			throw;
		}

		try
		{
			MigrationRunner.RunConfiguration(
				this.Configuration, PluginInterface.ConfigDirectory.FullName,
				this.characterDirectory, this.lodestoneCache, DataManager, Log);
		}
		catch
		{
			this.characterDirectory.Dispose();
			this.lodestoneCache.Dispose();
			throw;
		}

		this.LodestoneClient = new LodestoneClient(Log);
		this.echoList =
			new EchoList(PluginInterface.AssemblyLocation.DirectoryName!, DataManager, Log);
		this.AvatarRequests = new AvatarRequestBoard();
		this.avatarWorldHistoryService = new AvatarWorldHistoryService(
			this.LodestoneClient, this.characterDirectory, this.lodestoneCache, this.echoList,
			this.AvatarRequests, DataManager, Log);
		this.ProfileRefresh = new ProfileRefresh(
			this.LodestoneClient,
			this.lodestoneCache,
			this.echoList,
			this.characterDirectory,
			this.Configuration,
			PluginInterface.Manifest.AssemblyVersion.ToString(),
			DataManager,
			Log);
		this.MemberProfiles = new MemberProfileQueue(
			this.LodestoneClient, this.lodestoneCache, DataManager, Log);
		this.RosterQueue = new RosterQueue(
			this.LodestoneClient, this.lodestoneCache.FreeCompanies, this.characterDirectory,
			DataManager, start: this.Configuration.RosterQueueMode == QueueMode.Auto, Log);
		this.AvatarTextureCache = new AvatarTextureCache(
			this.LodestoneClient, TextureProvider, this.AvatarRequests);
		this.GroupSearchService = new GroupSearchService(
			this.LodestoneClient,
			this.lodestoneCache,
			this.echoList,
			this.characterDirectory,
			DataManager,
			PlayerState,
			this.AvatarTextureCache,
			this.lodestoneCache.FreeCompanies,
			this.MemberProfiles,
			this.RosterQueue,
			Log);
		this.MemberProfiles.Finished += this.GroupSearchService.OnMemberProfileFinished;
		this.RosterQueue.PageFetched += this.GroupSearchService.OnRosterPageFetched;
		this.NearbyCharactersService = new NearbyCharactersService(
			PlayerState,
			ObjectTable,
			ClientState,
			Condition,
			Framework,
			DataManager,
			this.LodestoneClient,
			this.lodestoneCache,
			this.echoList,
			this.characterDirectory,
			this.Configuration,
			this.avatarWorldHistoryService,
			this.GroupSearchService,
			this.lodestoneCache.FreeCompanies,
			this.ProfileRefresh,
			this.MemberProfiles,
			this.RosterQueue,
			Log);
		this.DatabaseOverviewService = new DatabaseOverviewService(
			this.lodestoneCache, this.echoList, this.characterDirectory, DataManager, PlayerState, Log);

		this.mainWindow = new MainWindow(this);

		this.WindowSystem.AddWindow(this.mainWindow);

		CommandManager.AddHandler(CommandName, new CommandInfo(this.OnCommand)
		{
			HelpMessage = "Opens the Acoustic Kitty window.",
		});

		PluginInterface.UiBuilder.Draw += this.WindowSystem.Draw;
		PluginInterface.UiBuilder.OpenConfigUi += this.ToggleConfigUi;
		PluginInterface.UiBuilder.OpenMainUi += this.ToggleMainUi;

		this.avatarWorldHistoryService.Start();
	}

	public void Dispose()
	{
		PluginInterface.UiBuilder.Draw -= this.WindowSystem.Draw;
		PluginInterface.UiBuilder.OpenConfigUi -= this.ToggleConfigUi;
		PluginInterface.UiBuilder.OpenMainUi -= this.ToggleMainUi;

		this.WindowSystem.RemoveAllWindows();

		this.mainWindow.Dispose();

		this.NearbyCharactersService.Dispose();
		this.avatarWorldHistoryService.Dispose();
		this.MemberProfiles.Finished -= this.GroupSearchService.OnMemberProfileFinished;
		this.RosterQueue.PageFetched -= this.GroupSearchService.OnRosterPageFetched;
		this.RosterQueue.Dispose();
		this.GroupSearchService.Dispose();
		this.AvatarTextureCache.Dispose();
		this.LodestoneClient.Dispose();
		this.lodestoneCache.Dispose();
		this.characterDirectory.Dispose();

		CommandManager.RemoveHandler(CommandName);
	}

	#endregion

	#region Commands

	private void OnCommand(string command, string args) => this.mainWindow.Toggle();

	public void ToggleConfigUi()
	{
		this.mainWindow.SelectedTab = MainWindowTab.Settings;
		this.mainWindow.IsOpen = true;
	}

	public void ToggleMainUi() => this.mainWindow.Toggle();

	#endregion
}
