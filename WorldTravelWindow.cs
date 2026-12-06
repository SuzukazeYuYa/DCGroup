using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Interface.Utility;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace DCGroup;

/// <summary>
/// 改造原生「跨界传送」窗口（addon: WorldTravelSelect）的服务器列表区：
/// 隐藏原生 28 条列表，按所选大区只绘制该分组内的服务器，点击时向原生窗口发「选中第 N 项」的回调。
/// </summary>
/// <remarks>
/// 为什么是「隐藏 + 自绘 + 原生回调」：
/// - 原生列表是虚拟化 <c>AtkComponentList</c>，行节点随滚动复用，写 <c>ItemLabels</c>/<c>ButtonTextNode</c>
///   会被下一帧覆盖（表现为串行、重复、跨大区残留）；<c>SetItemCount</c> 只截断显示条数，
///   游戏点击仍按自己的下标数组取服务器，会传到错误的目标。所以显示层整个换掉：隐藏原生列表，按分组自绘。
/// - 传送不能自己调 <c>AgentWorldTravel.SetupWorldTravelInfo</c>：它只写目标状态，
///   不会拉起确认框，也不会真正提交申请（实测确认后游戏报「意外错误」）。
///   正确做法是走原生回调 <c>FireCallback(0, 列表下标)</c>，
///   等价于玩家亲手点了那行，原生会自己设目标、弹 <c>SelectYesno</c>、提交申请。
/// - 列表下标由 <see cref="WorldTranslate"/> 从 <c>WorldTranslate</c> 字符串数组推算，
///   并用 <c>AgentWorldTravel.DestinationWorldName</c> 回读校验，避免传错服。
/// </remarks>
internal sealed unsafe class WorldTravelWindow
{
    private const string AddonName = "WorldTravelSelect";

    /// <summary>原生列表组件的候选节点 ID：20 为当前布局的服务器列表，7 为带大区下拉的历史布局。</summary>
    private static readonly uint[] ListNodeCandidates = [20u, 7u];

    private static readonly Vector4 RowFill = new(0.20f, 0.20f, 0.24f, 1f);
    private static readonly Vector4 RowFillHover = new(0.30f, 0.30f, 0.38f, 1f);
    private static readonly Vector4 RowBorder = new(0.42f, 0.42f, 0.50f, 1f);
    private static readonly Vector4 RowText = new(0.92f, 0.92f, 0.96f, 1f);
    private static readonly Vector4 RowTextDim = new(0.55f, 0.55f, 0.62f, 1f);
    private static readonly Vector4 HeaderText = new(0.72f, 0.72f, 0.80f, 1f);

    private readonly Configuration config;

    private AtkComponentList* list;
    private AtkResNode* hiddenNode;
    private nint owningAddon;
    private bool dumpedForThisOpen;
    private Vector2 cachedMin;
    private Vector2 cachedSize;

    private uint pendingWorld;
    private string pendingName = string.Empty;
    private int[] pendingCandidates = [];
    private int pendingStep;
    private int pendingWaitFrames;

    private long verifyAt;
    private int verifyStart;
    private int verifyCount;

    internal WorldTravelWindow(Configuration config) => this.config = config;

    internal void OnAddonEvent(AddonEvent type, AddonArgs args)
    {
        if (type is AddonEvent.PreFinalize or AddonEvent.PreHide)
        {
            RestoreNativeList();
            if (type == AddonEvent.PreFinalize) ResetState();
            return;
        }

        var unit = (AtkUnitBase*)(nint)args.Addon;
        if (unit == null) return;

        if (type is AddonEvent.PostSetup or AddonEvent.PostOpen) ResetState();

        // 这里只做指针解析，不读列表内容（RequestedUpdate 期间列表正在重建）。
        if (list == null) list = ResolveList(unit);
    }

    private void ResetState()
    {
        list = null;
        dumpedForThisOpen = false;
        ApplyInitialSelection();
    }

    /// <summary>首次运行时默认选中自己所在的大区，避免一打开还是「全部大区」。</summary>
    private void ApplyInitialSelection()
    {
        if (config.SelectionInitialized) return;

        var currentWorld = Services.PlayerState.CurrentWorld.RowId;
        if (WorldData.FindGroupByWorld(currentWorld) is { } group) config.SelectedDataCenter = group.DataCenterId;

        config.SelectionInitialized = true;
        config.Save();
    }

    private static AtkComponentList* ResolveList(AtkUnitBase* unit)
    {
        foreach (var nodeId in ListNodeCandidates)
        {
            var candidate = unit->GetComponentListById(nodeId);
            if (candidate != null && candidate->ListLength > 0) return candidate;
        }

        var uld = &unit->UldManager;
        for (var i = 0; i < uld->NodeListCount; i++)
        {
            var node = uld->NodeList[i];
            if (node == null || node->Type != NodeType.Component) continue;

            var component = ((AtkComponentNode*)node)->Component;
            if (component == null || component->GetComponentType() != ComponentType.List) continue;

            var candidate = (AtkComponentList*)component;
            if (candidate->ListLength > 0) return candidate;
        }

        return null;
    }

    /// <summary>每帧：隐藏原生列表，在原位绘制所选大区的服务器。</summary>
    internal void Draw()
    {
        var unit = (AtkUnitBase*)(nint)Services.GameGui.GetAddonByName(AddonName);
        if (unit == null || !unit->IsVisible || unit->RootNode == null) return;

        UpdateFilterVerify();

        if (owningAddon != (nint)unit)
        {
            // 窗口被重建：旧指针可能已随旧 addon 释放，只丢弃不再触碰。
            hiddenNode = null;
            ResetState();
            owningAddon = (nint)unit;
        }

        if (list == null) list = ResolveList(unit);
        if (list == null) return;

        // 实验分支：不隐藏、不自绘，交给原生列表，只改写它的数据源。
        if (config.NativeFilterTest)
        {
            RestoreNativeList();
            return;
        }

        var (min, size) = MeasureList(unit, list);
        if (size.X < 8 || size.Y < 8) return;

        HideNativeList(list);

        if (!dumpedForThisOpen)
        {
            dumpedForThisOpen = true;
            AddonDump.AutoWrite(unit);
        }

        DrawDataCenterCombo(min);
        DrawWorldRows(min, min + size);
        UpdateTravelAttempt();
    }

    /// <summary>
    /// 取列表可视区几何。节点 <c>ScreenX/ScreenY</c> 是屏幕像素，1:1 换算即可；
    /// 隐藏状态下 <c>ListWidth/ListHeight/ItemHeight</c> 全是废值（国服实测 0x0 / 1x1），
    /// 所以尺寸只认节点自身的 <c>GetWidth/GetHeight</c>，行高用固定值。
    /// </summary>
    private (Vector2 Min, Vector2 Size) MeasureList(AtkUnitBase* unit, AtkComponentList* component)
    {
        var owner = (AtkResNode*)component->OwnerNode;
        var root = unit->RootNode;
        var factor = config.UiScale > 0f ? config.UiScale : 1f;

        var hasScreen = owner->ScreenX != 0 || owner->ScreenY != 0;
        var absX = hasScreen ? owner->ScreenX : unit->X + (owner->ScreenX - root->ScreenX);
        var absY = hasScreen ? owner->ScreenY : unit->Y + (owner->ScreenY - root->ScreenY);

        cachedMin = new Vector2(absX, absY) * factor;
        cachedSize = new Vector2(owner->GetWidth(), owner->GetHeight()) * factor;
        return (cachedMin, cachedSize);
    }

    private void HideNativeList(AtkComponentList* component)
    {
        var owner = (AtkResNode*)component->OwnerNode;
        if (owner == null) return;

        hiddenNode = owner;
        if (owner->IsVisible()) owner->ToggleVisibility(false);
    }

    /// <summary>插件卸载或窗口关闭时把原生列表放回来。</summary>
    internal void RestoreNativeList()
    {
        if (hiddenNode == null) return;

        if (!hiddenNode->IsVisible()) hiddenNode->ToggleVisibility(true);
        hiddenNode = null;
    }

    private void DrawDataCenterCombo(Vector2 listMin)
    {
        var unit = config.UiScale > 0f ? config.UiScale : 1f;
        var width = config.ComboWidth * unit;
        var height = 20 * unit;

        ImGui.SetNextWindowPos(new Vector2(
            listMin.X + config.ComboOffsetX * unit,
            listMin.Y - height - 4 * unit + config.ComboOffsetY * unit));
        ImGui.SetNextWindowSize(new Vector2(width, height));

        const ImGuiWindowFlags flags =
            ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoMove |
            ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse | ImGuiWindowFlags.NoNav |
            ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.NoBringToFrontOnFocus |
            ImGuiWindowFlags.NoBackground;

        // 不压掉 WindowMinSize（默认 32）和 WindowPadding（默认 8），否则下拉会被撑高、内部控件被挤窄。
        ImGui.PushStyleVar(ImGuiStyleVar.WindowMinSize, new Vector2(1, 1));
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(0, 0));
        ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(4 * unit, 1 * unit));
        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(0, 0));
        ImGui.PushStyleColor(ImGuiCol.FrameBg, new Vector4(0.11f, 0.11f, 0.14f, 0.96f));
        ImGui.PushStyleColor(ImGuiCol.FrameBgHovered, new Vector4(0.17f, 0.17f, 0.22f, 0.98f));
        ImGui.PushStyleColor(ImGuiCol.FrameBgActive, new Vector4(0.20f, 0.20f, 0.26f, 1f));
        ImGui.PushStyleColor(ImGuiCol.PopupBg, new Vector4(0.08f, 0.08f, 0.11f, 0.98f));
        ImGui.PushStyleColor(ImGuiCol.Border, new Vector4(0.45f, 0.45f, 0.52f, 1f));
        ImGui.PushStyleColor(ImGuiCol.Text, new Vector4(0.92f, 0.92f, 0.96f, 1f));

        if (ImGui.Begin("###DCGroupCombo", flags))
        {
            var current = config.SelectedDataCenter;
            var preview = current == 0 ? "全部大区" : WorldData.FindGroup(current)?.Name ?? "全部大区";

            ImGui.SetNextItemWidth(-1);
            if (ImGui.BeginCombo("###dc", preview))
            {
                if (ImGui.Selectable("全部大区", current == 0)) SelectDataCenter(0);
                foreach (var group in WorldData.Groups)
                    if (ImGui.Selectable($"{group.Name}（{group.WorldIds.Count}）", current == group.DataCenterId))
                        SelectDataCenter(group.DataCenterId);

                ImGui.EndCombo();
            }
        }

        ImGui.End();
        ImGui.PopStyleColor(6);
        ImGui.PopStyleVar(4);
    }

    private void DrawWorldRows(Vector2 listMin, Vector2 listMax)
    {
        ImGui.SetNextWindowPos(listMin);
        ImGui.SetNextWindowSize(listMax - listMin);

        // 只保留滚轮滚动能力，不显示滚动条与边框，视觉上仍是原生列表。
        const ImGuiWindowFlags flags =
            ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoMove |
            ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoNav | ImGuiWindowFlags.NoFocusOnAppearing |
            ImGuiWindowFlags.NoBringToFrontOnFocus | ImGuiWindowFlags.NoBackground;

        ImGui.PushStyleVar(ImGuiStyleVar.WindowMinSize, new Vector2(1, 1));
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(0, 0));

        if (!ImGui.Begin("###DCGroupRows", flags))
        {
            ImGui.End();
            ImGui.PopStyleVar(2);
            return;
        }

        ImGui.PushStyleColor(ImGuiCol.ChildBg, new Vector4(0f, 0f, 0f, 0f));
        if (ImGui.BeginChild("##scroll", new Vector2(0, 0))) DrawRowList();
        ImGui.EndChild();
        ImGui.PopStyleColor();

        ImGui.End();
        ImGui.PopStyleVar(2);
    }

    private void DrawRowList()
    {
        var unit = config.UiScale > 0f ? config.UiScale : 1f;
        var rowH = config.RowHeight * unit;
        var currentWorld = Services.PlayerState.CurrentWorld.RowId;
        var showHeaders = config.SelectedDataCenter == 0;

        foreach (var group in SelectedGroups())
        {
            if (showHeaders) DrawGroupHeader(group.Name, unit);

            foreach (var worldId in group.WorldIds)
                DrawRow(worldId, currentWorld, rowH, unit);
        }
    }

    private IEnumerable<DataCenterGroup> SelectedGroups() =>
        config.SelectedDataCenter == 0
            ? WorldData.Groups
            : WorldData.FindGroup(config.SelectedDataCenter) is { } group ? [group] : [];

    private static void DrawGroupHeader(string name, float unit)
    {
        var height = 18 * unit;
        var origin = ImGui.GetCursorScreenPos();
        var width = ImGui.GetContentRegionAvail().X;

        ImGui.InvisibleButton($"##hdr{name}", new Vector2(width, height));
        var draw = ImGui.GetWindowDrawList();
        draw.AddText(new Vector2(origin.X + 6 * unit, origin.Y + 2 * unit),
            ImGui.ColorConvertFloat4ToU32(HeaderText), name);
    }

    private void DrawRow(uint worldId, uint currentWorld, float rowH, float unit)
    {
        var origin = ImGui.GetCursorScreenPos();
        var width = ImGui.GetContentRegionAvail().X;
        var isCurrent = worldId == currentWorld;

        ImGui.PushID((int)worldId);
        var clicked = ImGui.InvisibleButton("##row", new Vector2(width, rowH));
        var hovered = ImGui.IsItemHovered();
        ImGui.PopID();

        var min = origin;
        var max = new Vector2(origin.X + width, origin.Y + rowH - 2 * unit);
        var draw = ImGui.GetWindowDrawList();

        draw.AddRectFilled(min, max, ImGui.ColorConvertFloat4ToU32(hovered && !isCurrent ? RowFillHover : RowFill));
        draw.AddRect(min, max, ImGui.ColorConvertFloat4ToU32(RowBorder));

        var name = WorldData.GetName(worldId);
        var textSize = ImGui.CalcTextSize(name);
        draw.AddText(new Vector2(min.X + (width - textSize.X) * 0.5f, min.Y + (max.Y - min.Y - textSize.Y) * 0.5f),
            ImGui.ColorConvertFloat4ToU32(isCurrent ? RowTextDim : RowText), name);

        if (clicked && !isCurrent) ClickWorld(worldId);
    }

    /// <summary>
    /// 点击某台服务器：给原生窗口发「选中第 N 项」的回调，由原生完成设目标与弹确认框。
    /// 回调下标先用 <see cref="AgentWorldTravel.DestinationWorldName"/> 校验，避免传错服。
    /// </summary>
    private void ClickWorld(uint worldId)
    {
        var unit = (AtkUnitBase*)(nint)Services.GameGui.GetAddonByName(AddonName);
        if (unit == null || !unit->IsVisible)
        {
            Services.Chat.Print("[DCGroup] 跨界传送窗口已关闭，无法发起传送");
            return;
        }

        var name = WorldData.GetName(worldId);
        var entries = WorldTranslate.ReadAll();
        var listLength = list != null ? (int)list->ListLength : 0;

        if (!WorldTranslate.TryGetSelectIndex(entries, name, listLength, out var selectIndex))
        {
            Services.Chat.Print($"[DCGroup] 原生列表里找不到 {name}，请开窗后执行 /dcgroup dump");
            return;
        }

        pendingWorld = worldId;
        pendingName = name;
        // 主候选是按数组布局算出来的下标，另两个是容错（±1）。
        pendingCandidates = [selectIndex, selectIndex - 1, selectIndex + 1];
        pendingStep = 0;
        FireAttempt(unit);
    }

    private void FireAttempt(AtkUnitBase* unit)
    {
        var value = pendingCandidates[pendingStep];
        Services.Log.Information($"[DCGroup] FireSelect(0, {value}) 第 {pendingStep + 1}/{pendingCandidates.Length} 次，目标 {pendingName}");
        WorldTranslate.FireSelect(unit, value);
        pendingWaitFrames = 0;
    }

    /// <summary>回调后等两帧让 agent 写入目标服名，再校验；不一致就换下一个候选下标。</summary>
    private void UpdateTravelAttempt()
    {
        if (pendingWorld == 0) return;
        if (++pendingWaitFrames < 2) return;

        var agent = AgentWorldTravel.Instance();
        var destination = agent == null ? string.Empty : agent->DestinationWorldName.ToString();

        if (destination == pendingName)
        {
            Services.Log.Information($"[DCGroup] 传送目标校验通过：{destination}（callback value={pendingCandidates[pendingStep]}）");
            Services.Chat.Print($"[DCGroup] 已选中 {pendingName}，请在确认框点「是」");
            pendingWorld = 0;
            return;
        }

        if (++pendingStep < pendingCandidates.Length)
        {
            var unit = (AtkUnitBase*)(nint)Services.GameGui.GetAddonByName(AddonName);
            if (unit != null && unit->IsVisible)
            {
                WorldTranslate.CancelYesNo();
                FireAttempt(unit);
                return;
            }
        }

        Services.Log.Warning($"[DCGroup] 全部候选下标失败：dest='{destination}' 期望='{pendingName}'");
        Services.Chat.Print($"[DCGroup] 传送目标校验失败：agent 目标为 '{destination}'，期望 '{pendingName}'，请反馈 /dcgroup dump");
        pendingWorld = 0;
    }

    private void SelectDataCenter(uint dataCenterId)
    {
        config.SelectedDataCenter = dataCenterId;
        config.SelectionInitialized = true;
        config.Save();
    }

    /// <summary>
    /// 实验：停用自绘后，把 <c>WorldTranslate</c> 数组的服务器段改写为当前分组的服务器，
    /// 看原生列表会不会跟着变短。返回一句话结果，供聊天框打印。
    /// </summary>
    internal string ApplyNativeFilter()
    {
        var unit = (AtkUnitBase*)(nint)Services.GameGui.GetAddonByName(AddonName);
        if (unit == null || !unit->IsVisible) return "请先打开跨界传送窗口";

        var group = WorldData.FindGroup(config.SelectedDataCenter);
        if (group == null) return "当前是「全部大区」，请先在窗口里选一个大区";

        var before = WorldTranslate.ReadAll();
        var listLength = 0;
        var native = ResolveList(unit);
        if (native != null) listLength = (int)native->ListLength;

        if (!WorldTranslate.TryGetWorldRange(before, listLength, out var start, out var last))
            return "取不到 WorldTranslate 的服务器段";

        var names = group.WorldIds.Select(WorldData.GetName).ToArray();
        var slots = WorldTranslate.ApplyWorldFilter(start, names, last);
        if (slots < 0) return "取不到 WorldTranslate 数组";

        var after = WorldTranslate.ReadAll();
        var afterListLength = native == null ? 0 : (int)native->ListLength;

        Services.Log.Information($"[DCGroup] native filter: group={group.Name} slots={slots} " +
                                 $"listLength {listLength}->{afterListLength} " +
                                 $"entries='{string.Join("|", after.Where(x => x.Length > 0))}'");

        // 1.5 秒后复核：游戏若把数组写回去，说明它只是渲染缓存，不是数据源。
        verifyAt = Environment.TickCount64 + 1500;
        verifyStart = start;
        verifyCount = names.Length;

        return $"已改写 {slots} 个槽位（{group.Name}，{names.Length} 台）；" +
               $"原生 ListLength {listLength}→{afterListLength}，1.5 秒后复核…";
    }

    /// <summary>复核改写后的数组是否被游戏改回去。</summary>
    private void UpdateFilterVerify()
    {
        if (verifyAt == 0 || Environment.TickCount64 < verifyAt) return;
        verifyAt = 0;

        var entries = WorldTranslate.ReadAll();
        var unit = (AtkUnitBase*)(nint)Services.GameGui.GetAddonByName(AddonName);
        var listLength = 0;
        var native = unit == null ? null : ResolveList(unit);
        if (native != null) listLength = (int)native->ListLength;

        var slice = entries.Skip(verifyStart).Take(verifyCount).ToArray();
        var blanks = entries.Skip(verifyStart + verifyCount).Count(x => x.Length == 0);
        var nonEmpty = entries.Count(x => x.Length > 0);

        Services.Log.Information($"[DCGroup] filter verify: entries={nonEmpty} listLength={listLength} " +
                                 $"slice='{string.Join("|", slice)}' tailBlanks={blanks}");

        Services.Chat.Print($"[DCGroup] 复核：数组非空项 {nonEmpty} 条，ListLength={listLength}，" +
                            $"前缀='{string.Join("/", slice)}'");
    }
}