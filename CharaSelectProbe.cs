using System.Text;
using Dalamud.Bindings.ImGui;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace DCGroup;

/// <summary>
/// 角色选择界面「选择服务器」窗口（<c>CharaSelectWorldServer</c>）的探测器。
/// 这个窗口只在大厅出现，插件在游戏内无法手动触发，所以改成自动扫描：
/// 每两秒枚举一次当前打开的 addon，凡是名字里带 World/Chara/Select 的、
/// 且还没记录过的，就把节点树、列表属性、<c>WorldEntries</c> 与 AtkValue 写进
/// <c>%APPDATA%\XIVLauncherCN\DCGroup-chara-dump.txt</c>，供实现自绘 UI 时对照。
/// 只读，不写任何游戏内存。
/// </summary>
internal static unsafe class CharaSelectProbe
{
    /// <summary>目标窗口的 addon 名（反射 <c>AddonCharaSelectWorldServer</c> 得出的名字）。</summary>
    internal const string AddonName = "CharaSelectWorldServer";

    private const int MaxAddonScanId = 256;
    private const int MaxSaneEntryCount = 128;

    internal static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "XIVLauncherCN",
        "DCGroup-chara-dump.txt");

    /// <summary>当前已加载窗口的全名单（每轮覆盖写），用来确认目标 addon 的确切名字。</summary>
    internal static readonly string NameListPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "XIVLauncherCN",
        "DCGroup-addons.txt");

    private static readonly HashSet<string> Dumped = new(StringComparer.OrdinalIgnoreCase);
    private static DateTime nextScan = DateTime.MinValue;

    /// <summary>每帧调用，内部自带节流，未命中时开销可忽略。</summary>
    internal static void Tick()
    {
        if (DateTime.UtcNow < nextScan) return;
        nextScan = DateTime.UtcNow.AddSeconds(2);
        Scan();
    }

    /// <summary>手动触发一次（游戏内命令用，便于复用同一套扫描逻辑）。</summary>
    internal static void ForceScan()
    {
        Dumped.Clear();
        Scan();
    }

    private static void Scan()
    {
        var manager = RaptureAtkUnitManager.Instance();
        if (manager == null) return;

        // 大厅里没有 GetAddonByName 之外的枚举接口，直接走 AtkUnitManager 的「全部已加载窗口」表。
        var list = manager->AtkUnitManager.AllLoadedUnitsList;
        var count = Math.Min((int)list.Count, MaxAddonScanId);
        var entries = list.Entries;
        var visible = new List<string>();

        for (var i = 0; i < count; i++)
        {
            var unit = entries[i].Value;
            if (unit == null || !unit->IsVisible || unit->NameString == null) continue;

            var name = unit->NameString.ToString();
            if (name.Length == 0) continue;
            visible.Add(name);

            if (!Matches(name) || Dumped.Contains(name)) continue;

            // 窗口刚弹出时 RootNode / 节点表还没建好，此时读几何会空引用，等下一轮再说。
            if (unit->RootNode == null || unit->UldManager.NodeList == null || unit->UldManager.NodeListCount == 0) continue;

            if (Write(name, unit)) Dumped.Add(name);
        }

        if (visible.Count > 0) Services.Log.Debug($"[DCGroup] 当前可见窗口：{string.Join(", ", visible)}");
        WriteNameList(manager);
    }

    /// <summary>把所有已加载窗口的名字与可见性写出来，目标窗口没打开时也能确认它叫什么。</summary>
    private static void WriteNameList(RaptureAtkUnitManager* manager)
    {
        try
        {
            var list = manager->AtkUnitManager.AllLoadedUnitsList;
            var count = Math.Min((int)list.Count, MaxAddonScanId);
            var entries = list.Entries;
            var text = new StringBuilder();
            text.AppendLine($"=== 已加载窗口 {count} 个（时间 {DateTime.Now:HH:mm:ss}）===");

            for (var i = 0; i < count; i++)
            {
                var unit = entries[i].Value;
                if (unit == null || unit->NameString == null) continue;
                text.AppendLine($"{unit->NameString} vis={unit->IsVisible} ready={unit->IsReady}");
            }

            File.WriteAllText(NameListPath, text.ToString(), Encoding.UTF8);
        }
        catch (Exception ex)
        {
            Services.Log.Error(ex, "[DCGroup] 写窗口名单失败");
        }
    }

    private static bool Matches(string name) =>
        name.Contains("World", StringComparison.OrdinalIgnoreCase)
        || name.Contains("Chara", StringComparison.OrdinalIgnoreCase)
        || name.Contains("Select", StringComparison.OrdinalIgnoreCase);

    private static bool Write(string name, AtkUnitBase* unit)
    {
        try
        {
            var text = BuildLog(name, unit);
            if (string.IsNullOrEmpty(text)) return false;

            Services.Log.Information(text);

            // 追加写：每个窗口留一段，避免后扫到的窗口把前一份覆盖掉。
            var header = $"\r\n\r\n########## {name} @ {DateTime.Now:HH:mm:ss} ##########\r\n";
            File.AppendAllText(FilePath, header + text, Encoding.UTF8);
            return true;
        }
        catch (Exception ex)
        {
            Services.Log.Error(ex, "[DCGroup] 角色选择窗口 dump 失败");
            return false;
        }
    }

    private static string BuildLog(string name, AtkUnitBase* unit)
    {
        var log = new StringBuilder();
        log.AppendLine("=== DCGroup 角色选择窗口 dump ===");

        var root = unit->RootNode;
        log.AppendLine($"addon='{name}' ptr=0x{(nint)unit:X} visible={unit->IsVisible} ready={unit->IsReady}");
        log.AppendLine($"addon pos=({unit->X},{unit->Y}) scale={unit->Scale:0.###} " +
                       $"rootScreen={(root == null ? "null" : $"({root->ScreenX},{root->ScreenY})")} " +
                       $"rootSize={(root == null ? "null" : $"{root->GetWidth()}x{root->GetHeight()}")} " +
                       $"values={unit->AtkValuesCount}");
        log.AppendLine($"imgui displaySize={ImGui.GetIO().DisplaySize}");

        // 每个段单独包一层，某一段踩到脏数据不至于把整份 dump 丢掉。
        Safe(log, "nodes", () => DumpNodes(unit, log));
        Safe(log, "components", () => DumpComponents(unit, log));
        Safe(log, "entries", () => DumpEntries(name, unit, log));
        Safe(log, "values", () => DumpValues(unit, log));
        return log.ToString();
    }

    private static void Safe(StringBuilder log, string section, Action body)
    {
        try
        {
            body();
        }
        catch (Exception ex)
        {
            log.AppendLine($"-- {section}: 读取失败（{ex.GetType().Name}: {ex.Message}）--");
        }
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

            if ((int)node->Type >= 1000)
            {
                var component = ((AtkComponentNode*)node)->Component;
                if (component != null) log.Append($" comp={component->GetComponentType()}");
            }

            log.AppendLine();
        }
    }

    /// <summary>把所有列表 / 下拉组件的属性打出来，找出「选择服务器」那一列到底是哪个节点。</summary>
    private static void DumpComponents(AtkUnitBase* unit, StringBuilder log)
    {
        var uld = &unit->UldManager;
        log.AppendLine("-- list & dropdown components --");

        var any = false;
        for (var i = 0; i < uld->NodeListCount; i++)
        {
            var node = uld->NodeList[i];
            if (node == null || (int)node->Type < 1000) continue;

            var component = ((AtkComponentNode*)node)->Component;
            if (component == null) continue;

            switch (component->GetComponentType())
            {
                case ComponentType.List:
                {
                    any = true;
                    var list = (AtkComponentList*)component;
                    log.AppendLine($"  [List] node={node->NodeId} length={list->ListLength} " +
                                   $"allocated={list->AllocatedItemRendererListLength} " +
                                   $"rows={list->NumVisibleRows}/{list->NumVisibleItems} " +
                                   $"listSize={list->ListWidth}x{list->ListHeight} item={list->ItemWidth}x{list->ItemHeight} " +
                                   $"scrollMax={list->ScrollMaxIndex} firstVisible={list->FirstVisibleItemIndex} " +
                                   $"selected={list->SelectedItemIndex} " +
                                   $"itemLabels={(list->ItemLabels == null ? "null" : "ok")}");
                    break;
                }

                case ComponentType.TreeList:
                {
                    any = true;
                    var tree = (AtkComponentTreeList*)component;
                    var inner = unit->GetComponentListById(node->NodeId);
                    log.AppendLine($"  [TreeList] node={node->NodeId} innerList={(inner == null ? "null" : inner->ListLength.ToString())}");
                    _ = tree;
                    break;
                }

                case ComponentType.DropDownList:
                {
                    any = true;
                    var dropdown = (AtkComponentDropDownList*)component;
                    log.AppendLine($"  [DropDown] node={node->NodeId} selected={dropdown->GetSelectedItemIndex()} " +
                                   $"open={dropdown->IsOpen} preview={dropdown->ShowPreview} " +
                                   $"screen=({node->ScreenX},{node->ScreenY}) size={node->GetWidth()}x{node->GetHeight()}");
                    break;
                }
            }
        }

        if (!any) log.AppendLine("  (none)");
    }

    /// <summary>读 <c>AddonCharaSelectWorldServer.WorldEntries</c>：这是国服真实的服务器清单，含 worldId 与角色数。</summary>
    private static void DumpEntries(string name, AtkUnitBase* unit, StringBuilder log)
    {
        log.AppendLine("-- WorldEntries --");
        if (!name.TrimStart('_').Equals(AddonName, StringComparison.OrdinalIgnoreCase))
        {
            log.AppendLine("  (非目标窗口，跳过)");
            return;
        }

        var addon = (AddonCharaSelectWorldServer*)unit;
        var entries = addon->WorldEntries;
        var count = (int)entries.LongCount;
        log.AppendLine($"  count={count} worldList={(addon->WorldList == null ? "null" : "ok")}");

        if (count <= 0 || count > MaxSaneEntryCount) return;

        var span = entries.AsSpan();
        for (var i = 0; i < count; i++)
        {
            var entry = span[i];
            var display = entry.DisplayName.ToString().Trim();
            var world = WorldData.TryGetId(display, out var id) ? id.ToString() : "-";
            log.AppendLine($"  [{i,2}] '{display}' worldId={entry.WorldId} mapped={world} " +
                           $"chars={entry.CharacterCount} unk0={entry.Unk0}");
        }
    }

    private static void DumpValues(AtkUnitBase* unit, StringBuilder log)
    {
        log.AppendLine($"-- atkValues: {unit->AtkValuesCount} --");
        if (unit->AtkValues == null || unit->AtkValuesCount > 64) return;

        for (var i = 0; i < unit->AtkValuesCount; i++)
        {
            var value = unit->AtkValues[i];
            log.AppendLine(value.Type switch
            {
                AtkValueType.Int => $"  [{i}] int={value.Int}",
                AtkValueType.UInt => $"  [{i}] uint={value.UInt}",
                AtkValueType.Bool => $"  [{i}] bool={value.Byte != 0}",
                AtkValueType.String => $"  [{i}] string='{value.String}'",
                _ => $"  [{i}] type={value.Type} int={value.Int}",
            });
        }
    }
}