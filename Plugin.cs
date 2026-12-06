using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Command;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;

namespace DCGroup;

public sealed class Plugin : IDalamudPlugin
{
    internal const string AddonName = "WorldTravelSelect";
    private const string CommandName = "/dcgroup";

    internal static Configuration Config { get; private set; } = null!;

    private readonly IDalamudPluginInterface pluginInterface;
    private readonly WorldTravelWindow window;
    private readonly CharaSelectWindow charaSelect;
    private readonly SettingsUi settings;

    public Plugin(IDalamudPluginInterface pluginInterface)
    {
        pluginInterface.Create<Services>();

        this.pluginInterface = pluginInterface;
        Config = pluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
        Config.Initialize(pluginInterface);

        // v1 → v2：原生列表实验开关默认关闭（该路径在国服客户端会崩），已保存的配置一并纠正。
        if (Config.Version < 2)
        {
            Config.NativeList = false;
            Config.FilterNativeList = false;
            Config.Version = 2;
            Config.Save();
        }

        // v2 → v3：「返回」按钮的校准值定为 66 / -20（已实测对准），旧配置里是 0 / 0，一并迁移。
        if (Config.Version < 3)
        {
            Config.ReturnOffsetX = 66f;
            Config.ReturnOffsetY = -20f;
            Config.Version = 3;
            Config.Save();
        }

        // v3 → v4：66 / -20 已经被写进代码作为基线，配置偏移回归 0 / 0。
        if (Config.Version < 4)
        {
            Config.ReturnOffsetX = 0f;
            Config.ReturnOffsetY = 0f;
            Config.Version = 4;
            Config.Save();
        }

        // v4 → v5：新增两个功能总开关（游戏内跨大区 / 角色列表），老配置默认都开启以保持原有行为。
        if (Config.Version < 5)
        {
            Config.EnableWorldTravel = true;
            Config.EnableCharaSelect = true;
            Config.Version = 5;
            Config.Save();
        }

        window = new WorldTravelWindow(Config, pluginInterface.UiBuilder.FontAtlas);
        charaSelect = new CharaSelectWindow(Config);
        settings = new SettingsUi(Config);

        Services.Commands.AddHandler(CommandName, new CommandInfo(OnCommand)
        {
            HelpMessage = "dump：输出窗口结构；scale <值>；font game|default；list native|overlay；filter on|off；legacy；config：打开设置",
        });

        Services.AddonLifecycle.RegisterListener(AddonEvent.PostSetup, AddonName, window.OnAddonEvent);
        Services.AddonLifecycle.RegisterListener(AddonEvent.PostOpen, AddonName, window.OnAddonEvent);
        Services.AddonLifecycle.RegisterListener(AddonEvent.PostRefresh, AddonName, window.OnAddonEvent);
        Services.AddonLifecycle.RegisterListener(AddonEvent.PreHide, AddonName, window.OnAddonEvent);
        Services.AddonLifecycle.RegisterListener(AddonEvent.PreFinalize, AddonName, window.OnAddonEvent);

        // 角色选择界面的「选择服务器」窗口：只在大厅出现，与游戏内窗口互不影响。
        Services.AddonLifecycle.RegisterListener(AddonEvent.PostSetup, CharaSelectWindow.AddonName, charaSelect.OnAddonEvent);
        Services.AddonLifecycle.RegisterListener(AddonEvent.PostOpen, CharaSelectWindow.AddonName, charaSelect.OnAddonEvent);
        Services.AddonLifecycle.RegisterListener(AddonEvent.PostRefresh, CharaSelectWindow.AddonName, charaSelect.OnAddonEvent);
        Services.AddonLifecycle.RegisterListener(AddonEvent.PreHide, CharaSelectWindow.AddonName, charaSelect.OnAddonEvent);
        Services.AddonLifecycle.RegisterListener(AddonEvent.PreFinalize, CharaSelectWindow.AddonName, charaSelect.OnAddonEvent);

        pluginInterface.UiBuilder.Draw += window.Draw;
        pluginInterface.UiBuilder.Draw += charaSelect.Draw;
        pluginInterface.UiBuilder.Draw += settings.Draw;
        pluginInterface.UiBuilder.Draw += CharaSelectProbe.Tick;

        // 卫月插件列表里的「设置」与「打开」按钮：都指向同一个设置窗口，避免开发警告。
        pluginInterface.UiBuilder.OpenConfigUi += settings.Toggle;
        pluginInterface.UiBuilder.OpenMainUi += settings.Toggle;

        Services.Log.Information("[DCGroup] 已加载");
    }

    public void Dispose()
    {
        pluginInterface.UiBuilder.Draw -= window.Draw;
        pluginInterface.UiBuilder.Draw -= charaSelect.Draw;
        pluginInterface.UiBuilder.Draw -= settings.Draw;
        pluginInterface.UiBuilder.Draw -= CharaSelectProbe.Tick;
        pluginInterface.UiBuilder.OpenConfigUi -= settings.Toggle;
        pluginInterface.UiBuilder.OpenMainUi -= settings.Toggle;
        Services.AddonLifecycle.UnregisterListener(window.OnAddonEvent);
        Services.AddonLifecycle.UnregisterListener(charaSelect.OnAddonEvent);
        Services.Commands.RemoveHandler(CommandName);
        window.RestoreNativeList();
        charaSelect.Restore();
    }

    private void OnCommand(string command, string arguments)
    {
        var args = arguments.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);

        if (args.Length == 0)
        {
            Services.Chat.Print("[DCGroup] /dcgroup config | dump | scale <值> | font game|default | list native|overlay | filter on|off | legacy");
            return;
        }

        switch (args[0].ToLowerInvariant())
        {
            case "dump":
                AddonDump.Dump();
                break;

            case "scale" when args.Length > 1 && float.TryParse(args[1], out var value):
                Config.UiScale = value < 0f ? 0f : value;
                Config.Save();
                Services.Chat.Print($"[DCGroup] UiScale = {(Config.UiScale <= 0f ? "自动" : Config.UiScale.ToString("0.###"))}");
                break;

            case "list" when args.Length > 1 && (args[1] is "native" or "overlay"):
                Config.NativeList = args[1] == "native";
                Config.FilterNativeList = Config.NativeList;
                Config.Save();
                window.Reload();
                Services.Chat.Print($"[DCGroup] 列表模式 = {(Config.NativeList ? "原生置灰（实验，可能崩）" : "插件自绘（稳定）")}");
                break;

            case "font" when args.Length > 1 && (args[1] is "game" or "default"):
                Config.UseGameFont = args[1] == "game";
                Config.Save();
                Services.Chat.Print($"[DCGroup] 字体 = {(Config.UseGameFont ? "游戏 Axis" : "ImGui 默认")}");
                break;

            case "config":
                settings.Toggle();
                break;

            case "legacy":
                Services.Chat.Print($"[DCGroup] {window.ToggleLegacy()}");
                break;

            case "filter" when args.Length > 1 && (args[1] is "on" or "off"):
                Config.FilterNativeList = args[1] == "on";
                Config.Save();
                window.Reload();
                Services.Chat.Print($"[DCGroup] 原生列表置灰 = {(Config.FilterNativeList ? "开" : "关（不碰列表内存）")}");
                break;

            default:
                Services.Chat.Print("[DCGroup] /dcgroup dump | config | scale <值> | font game|default | list native|overlay | filter on|off | legacy");
                break;
        }
    }
}