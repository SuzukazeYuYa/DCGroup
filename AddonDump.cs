using System.Numerics;
using System.Text;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace DCGroup;

/// <summary>
/// 调试用：把原生窗口的真实节点树 / 列表条目 / 几何参数写到本地文件，
/// 路径 <c>%APPDATA%\XIVLauncherCN\DCGroup-dump.txt</c>（打开窗口时自动写一次）。
/// 所有列表读取都走与 <see cref="WorldTravelWindow"/> 相同的安全读取路径，
/// 不对 <c>GetItemLabel</c> 做任何调用——国服该函数的 ItemLabels 是空指针，会崩游戏。
/// </summary>
internal static unsafe class AddonDump
{
    private const string AddonName = "WorldTravelSelect";
    private const int MaxSaneListLength = 64;

    /// <summary>dump 文件路径（放在 XIVLauncherCN 目录下，方便直接查看）。</summary>
    internal static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "XIVLauncherCN",
        "DCGroup-dump.txt");

    internal static void Dump()
    {
        var unit = (AtkUnitBase*)(nint)Services.GameGui.GetAddonByName(AddonName);
        if (unit == null || !unit->IsVisible)
        {
            Services.Chat.Print("[DCGroup] 请先打开跨界传送窗口再执行 dump");
            return;
        }

        if (WriteToFile(unit)) Services.Chat.Print($"[DCGroup] 已写出 {FilePath}");
        else Services.Chat.Print("[DCGroup] 写文件失败，详见 /xllog");
    }

    /// <summary>窗口打开时自动调用：只在文件里留一份最新几何，供排查坐标用。</summary>
    internal static void AutoWrite(AtkUnitBase* unit)
    {
        if (unit == null || !unit->IsVisible) return;
        WriteToFile(unit);
    }

    private static bool WriteToFile(AtkUnitBase* unit)
    {
        try
        {
            var text = BuildLog(unit);
            Services.Log.Information(text);
            File.WriteAllText(FilePath, text, Encoding.UTF8);
            return true;
        }
        catch (Exception ex)
        {
            Services.Log.Error(ex, "[DCGroup] dump 写文件失败");
            return false;
        }
    }

    private static string BuildLog(AtkUnitBase* unit)
    {
        var log = new StringBuilder();
        log.AppendLine("=== DCGroup dump ===");
        log.AppendLine($"addon=0x{(nint)unit:X} visible={unit->IsVisible} ready={unit->IsReady} " +
                       $"x={unit->X} y={unit->Y} scale={unit->GetScale():0.###} " +
                       $"rootSize={unit->RootNode->GetWidth()}x{unit->RootNode->GetHeight()} " +
                       $"rootScreen=({unit->RootNode->ScreenX},{unit->RootNode->ScreenY}) " +
                       $"values={unit->AtkValuesCount}");

        if (unit->WindowNode != null)
        {
            var window = (AtkResNode*)unit->WindowNode;
            log.AppendLine($"windowNode screen=({window->ScreenX},{window->ScreenY}) " +
                           $"size={window->GetWidth()}x{window->GetHeight()}");
        }

        log.AppendLine($"imgui globalScale={ImGuiHelpers.GlobalScale:0.###} " +
                       $"viewportPos={ImGui.GetMainViewport().Pos} viewportSize={ImGui.GetMainViewport().Size} " +
                       $"displaySize={ImGui.GetIO().DisplaySize} " +
                       $"uiScaleCfg={(Plugin.Config.UiScale <= 0f ? "auto" : Plugin.Config.UiScale.ToString("0.###"))}");

        DumpNodes(unit, log);
        DumpLists(unit, log);
        DumpDropdowns(unit, log);
        DumpWorldTranslate(log);
        DumpAgent(log);
        return log.ToString();
    }

    private static void DumpNodes(AtkUnitBase* unit, StringBuilder log)
    {
        var uld = &unit->UldManager;
        log.AppendLine($"-- nodes: {uld->NodeListCount} --");
        for (var i = 0; i < uld->NodeListCount; i++)
        {
            var node = uld->NodeList[i];
            if (node == null) continue;

            log.Append($"id={node->NodeId} type={node->Type} vis={node->IsVisible()} " +
                       $"local=({node->X},{node->Y}) screen=({node->ScreenX},{node->ScreenY}) " +
                       $"size={node->GetWidth()}x{node->GetHeight()}");

            // 组件节点的 Type 是 1000 + 组件类型编号，所以 >=1000 的一律当组件读，把真实组件类型打出来，
            // 便于确认窗口里有没有原生的 DropDownList（10）/ List（9）。
            if ((int)node->Type >= 1000)
            {
                var component = ((AtkComponentNode*)node)->Component;
                if (component != null) log.Append($" comp={component->GetComponentType()}");
            }

            log.AppendLine();
        }
    }

    private static void DumpLists(AtkUnitBase* unit, StringBuilder log)
    {
        foreach (var nodeId in new uint[] { 20, 7, 21, 6 })
        {
            var list = unit->GetComponentListById(nodeId);
            if (list == null) continue;

            var owner = (AtkResNode*)list->OwnerNode;
            log.AppendLine($"-- list node {nodeId}: length={list->ListLength} allocated={list->AllocatedItemRendererListLength} " +
                           $"rows={list->NumVisibleRows}/{list->NumVisibleItems} listSize={list->ListWidth}x{list->ListHeight} " +
                           $"item={list->ItemWidth}x{list->ItemHeight} scrollMax={list->ScrollMaxIndex} " +
                           $"firstVisible={list->FirstVisibleItemIndex} selected={list->SelectedItemIndex} " +
                           $"itemLabels={(list->ItemLabels == null ? "null" : "ok")} --");

            if (owner != null)
            {
                log.AppendLine($"   ownerNode id={owner->NodeId} screen=({owner->ScreenX},{owner->ScreenY}) " +
                               $"local=({owner->X},{owner->Y}) size={owner->GetWidth()}x{owner->GetHeight()} " +
                               $"scale=({owner->ScaleX:0.###},{owner->ScaleY:0.###})");
            }

            var length = list->ListLength;
            var allocated = list->AllocatedItemRendererListLength;
            if (length <= 0 || length > MaxSaneListLength || list->ItemRendererList == null || allocated <= 0)
            {
                log.AppendLine("  (长度或指针不合法，跳过条目读取)");
                continue;
            }

            var count = Math.Min(length, allocated);
            for (var i = 0; i < count; i++)
            {
                var item = list->ItemRendererList + i;

                var renderer = item->AtkComponentListItemRenderer;
                var text = renderer != null && renderer->ButtonTextNode != null
                    ? renderer->ButtonTextNode->NodeText.ToString()
                    : string.Empty;

                // Label 只在指针看起来合法时才读，避免解引用垃圾值。
                var label = item->Label;
                label = label.HasValue && (nint)label.Value > 0x10000 ? label : default;

                var world = WorldData.TryGetId(text.Trim(), out var id) ? id.ToString() : "-";
                log.AppendLine($"  [{i}] rendererText='{text}' label='{label}' worldId={world}");
            }
        }
    }

    /// <summary>列出窗口里所有原生下拉（节点 4 那套藏在 vis=False 的老布局里），看能不能复用。</summary>
    private static void DumpDropdowns(AtkUnitBase* unit, StringBuilder log)
    {
        var uld = &unit->UldManager;
        log.AppendLine("-- dropdowns --");

        var found = false;
        for (var i = 0; i < uld->NodeListCount; i++)
        {
            var node = uld->NodeList[i];
            if (node == null || (int)node->Type < 1000) continue;

            var component = ((AtkComponentNode*)node)->Component;
            if (component == null || component->GetComponentType() != ComponentType.DropDownList) continue;

            var dropdown = (AtkComponentDropDownList*)component;
            found = true;
            log.AppendLine($"  node={node->NodeId} vis={node->IsVisible()} " +
                           $"screen=({node->ScreenX},{node->ScreenY}) size={node->GetWidth()}x{node->GetHeight()} " +
                           $"selected={dropdown->GetSelectedItemIndex()} open={dropdown->IsOpen} " +
                           $"preview={dropdown->ShowPreview} " +
                           $"listLength={(dropdown->List == null ? "null" : dropdown->List->ListLength.ToString())}");
        }

        if (!found) log.AppendLine("  (none)");
    }

    private static void DumpWorldTranslate(StringBuilder log)
    {
        // 布局：[0] 大区名、[1] 原始服务器、[2] 当前服务器，最后一段是服务器列表（长度等于原生 ListLength）。
        var entries = WorldTranslate.ReadAll();
        var listLength = 0;
        var unit = (AtkUnitBase*)(nint)Services.GameGui.GetAddonByName(AddonName);
        var native = unit == null ? null : unit->GetComponentListById(20);
        if (native != null) listLength = (int)native->ListLength;

        var last = -1;
        for (var i = 0; i < entries.Length; i++)
            if (entries[i].Length > 0) last = i;

        var start = listLength > 0 ? Math.Max(last + 1 - listLength, 0) : -1;
        log.AppendLine($"-- WorldTranslate 数组：最后一个非空下标={last} 原生列表长度={listLength} 列表段起点={start} --");

        for (var i = 0; i < entries.Length; i++)
        {
            if (entries[i].Length == 0) continue;
            var worldId = WorldData.TryGetId(entries[i], out var id) ? id.ToString() : "-";
            var callback = start >= 0 && i >= start ? (i - start + 2).ToString() : "-";
            log.AppendLine($"  [{i,2}] '{entries[i]}' worldId={worldId} callback={callback}");
        }
    }

    private static void DumpAgent(StringBuilder log)
    {
        var agent = AgentWorldTravel.Instance();
        if (agent == null)
        {
            log.AppendLine("-- agent: null --");
            return;
        }

        log.AppendLine($"-- agent: home={(agent->HomeWorldId == null ? 0 : *agent->HomeWorldId)} " +
                       $"dest={agent->DestinationWorldId} current='{agent->CurrentWorldName}' " +
                       $"destName='{agent->DestinationWorldName}' --");
    }
}