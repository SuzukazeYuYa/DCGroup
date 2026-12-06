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

    public Plugin(IDalamudPluginInterface pluginInterface)
    {
        pluginInterface.Create<Services>();

        this.pluginInterface = pluginInterface;
        Config = pluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
        Config.Initialize(pluginInterface);

        window = new WorldTravelWindow(Config);

        Services.Commands.AddHandler(CommandName, new CommandInfo(OnCommand)
        {
            HelpMessage = "dump：输出跨界传送窗口结构；scale <值>：手动校准坐标换算系数（0=自动）",
        });

        Services.AddonLifecycle.RegisterListener(AddonEvent.PostSetup, AddonName, window.OnAddonEvent);
        Services.AddonLifecycle.RegisterListener(AddonEvent.PostOpen, AddonName, window.OnAddonEvent);
        Services.AddonLifecycle.RegisterListener(AddonEvent.PostRefresh, AddonName, window.OnAddonEvent);
        Services.AddonLifecycle.RegisterListener(AddonEvent.PreHide, AddonName, window.OnAddonEvent);
        Services.AddonLifecycle.RegisterListener(AddonEvent.PreFinalize, AddonName, window.OnAddonEvent);

        pluginInterface.UiBuilder.Draw += window.Draw;
        Services.Log.Information("[DCGroup] 已加载");
    }

    public void Dispose()
    {
        pluginInterface.UiBuilder.Draw -= window.Draw;
        Services.AddonLifecycle.UnregisterListener(window.OnAddonEvent);
        Services.Commands.RemoveHandler(CommandName);
        window.RestoreNativeList();
    }

    private void OnCommand(string command, string arguments)
    {
        var args = arguments.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);

        if (args.Length == 0)
        {
            Services.Chat.Print("[DCGroup] /dcgroup dump | /dcgroup scale <值>");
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

            // 实验分支：停用「隐藏 + 自绘」，改写原生数组看列表会不会自己变短。
            case "native":
                Config.NativeFilterTest = args.Length < 2 || args[1] != "off";
                Config.Save();
                Services.Chat.Print(Config.NativeFilterTest
                    ? "[DCGroup] 已停用自绘，改走原生数组筛选（重开窗口生效）"
                    : "[DCGroup] 已恢复「隐藏 + 自绘」模式（重开窗口生效）");
                break;

            case "filter":
                Services.Chat.Print($"[DCGroup] {window.ApplyNativeFilter()}");
                break;

            default:
                Services.Chat.Print("[DCGroup] /dcgroup dump | /dcgroup scale <值> | /dcgroup native [off] | /dcgroup filter");
                break;
        }
    }
}