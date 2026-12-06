using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Interface.GameFonts;
using Dalamud.Interface.ManagedFontAtlas;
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

    /// <summary>覆盖在原生窗口上的透明层：不要装饰、不要背景、不接受焦点。</summary>
    private const ImGuiWindowFlags OverlayFlags =
        ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoMove |
        ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse | ImGuiWindowFlags.NoNav |
        ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.NoBringToFrontOnFocus |
        ImGuiWindowFlags.NoBackground;

    /// <summary>原生列表组件的候选节点 ID：20 为当前布局的服务器列表，7 为带大区下拉的历史布局。</summary>
    private static readonly uint[] ListNodeCandidates = [20u, 7u];

    private static readonly Vector4 RowFill = new(0.20f, 0.20f, 0.24f, 1f);
    private static readonly Vector4 RowFillHover = new(0.30f, 0.30f, 0.38f, 1f);
    private static readonly Vector4 RowBorder = new(0.42f, 0.42f, 0.50f, 1f);
    private static readonly Vector4 RowText = new(0.92f, 0.92f, 0.96f, 1f);
    private static readonly Vector4 RowTextDim = new(0.55f, 0.55f, 0.62f, 1f);
    private static readonly Vector4 HeaderText = new(0.72f, 0.72f, 0.80f, 1f);

    private readonly Configuration config;
    private readonly IFontHandle gameFont;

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

    /// <summary>大区选择区（点一下弹出菜单），位置与尺寸每帧重算，供菜单定位。</summary>
    private Vector2 headerMin;
    private Vector2 headerSize;
    private bool menuOpen;

    internal WorldTravelWindow(Configuration config, IFontAtlas fontAtlas)
    {
        this.config = config;
        // 用游戏字体（Axis）画文字，这是“像原生”最关键的一步。
        gameFont = fontAtlas.NewGameFontHandle(new GameFontStyle(GameFontFamily.Axis, 20f));
    }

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
        menuOpen = false;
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

        if (owningAddon != (nint)unit)
        {
            // 窗口被重建：旧指针可能已随旧 addon 释放，只丢弃不再触碰。
            hiddenNode = null;
            ResetState();
            owningAddon = (nint)unit;
        }

        if (list == null) list = ResolveList(unit);
        if (list == null) return;

        var (min, size) = MeasureList(unit, list);
        if (size.X < 8 || size.Y < 8) return;

        HideNativeList(list);

        if (!dumpedForThisOpen)
        {
            dumpedForThisOpen = true;
            AddonDump.AutoWrite(unit);
        }

        // 全部文字改用游戏字体（Axis 20px），字体未就绪时退回 ImGui 默认字体。
        var fontScope = gameFont.Available ? gameFont.Push() : null;
        try
        {
            DrawDataCenterSelector(min);
            DrawWorldRows(min, min + size);
            DrawDataCenterMenu();
            UpdateTravelAttempt();
        }
        finally
        {
            fontScope?.Dispose();
        }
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

    /// <summary>
    /// 大区选择区：画一条“大区：陆行鸟 ▾”的标题条，点一下在下方弹出菜单。
    /// 形状与交互按游戏右键菜单做（悬停高亮、点选生效、ESC/点列表关闭）。
    /// </summary>
    private void DrawDataCenterSelector(Vector2 listMin)
    {
        var unit = config.UiScale > 0f ? config.UiScale : 1f;
        headerSize = new Vector2(config.ComboWidth * unit, 22 * unit);
        headerMin = new Vector2(
            listMin.X + config.ComboOffsetX * unit,
            listMin.Y - headerSize.Y - 4 * unit + config.ComboOffsetY * unit);

        ImGui.SetNextWindowPos(headerMin);
        ImGui.SetNextWindowSize(headerSize);

        ImGui.PushStyleVar(ImGuiStyleVar.WindowMinSize, new Vector2(1, 1));
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(0, 0));
        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(0, 0));

        if (ImGui.Begin("###DCGroupHeader", OverlayFlags))
        {
            var hovered = ImGui.IsMouseHoveringRect(headerMin, headerMin + headerSize);
            var clicked = ImGui.InvisibleButton("##header", headerSize);
            var draw = ImGui.GetWindowDrawList();

            draw.AddRectFilled(headerMin, headerMin + headerSize,
                ImGui.ColorConvertFloat4ToU32(hovered || menuOpen ? RowFillHover : RowFill));
            draw.AddRect(headerMin, headerMin + headerSize, ImGui.ColorConvertFloat4ToU32(RowBorder));

            var label = $"大区：{CurrentDataCenterName()}";
            var textSize = ImGui.CalcTextSize(label);
            draw.AddText(new Vector2(headerMin.X + 8 * unit, headerMin.Y + (headerSize.Y - textSize.Y) * 0.5f),
                ImGui.ColorConvertFloat4ToU32(RowText), label);

            // 右下角的小三角，提示可展开。
            var cx = headerMin.X + headerSize.X - 12 * unit;
            var cy = headerMin.Y + headerSize.Y * 0.5f;
            draw.AddTriangleFilled(new Vector2(cx - 4 * unit, cy - 2 * unit), new Vector2(cx + 4 * unit, cy - 2 * unit),
                new Vector2(cx, cy + 3 * unit), ImGui.ColorConvertFloat4ToU32(RowText));

            if (clicked) menuOpen = !menuOpen;
        }

        ImGui.End();
        ImGui.PopStyleVar(3);
    }

    /// <summary>大区菜单本体；条目数与分组表一致，选中即生效并关闭。</summary>
    private void DrawDataCenterMenu()
    {
        if (!menuOpen) return;

        if (ImGui.IsKeyPressed(ImGuiKey.Escape))
        {
            menuOpen = false;
            return;
        }

        var unit = config.UiScale > 0f ? config.UiScale : 1f;
        var itemHeight = 24 * unit;
        var entries = 1 + WorldData.Groups.Count;
        var menuMin = new Vector2(headerMin.X, headerMin.Y + headerSize.Y + 2 * unit);
        var menuSize = new Vector2(Math.Max(headerSize.X, 150 * unit), entries * itemHeight + 4 * unit);

        ImGui.SetNextWindowPos(menuMin);
        ImGui.SetNextWindowSize(menuSize);

        ImGui.PushStyleVar(ImGuiStyleVar.WindowMinSize, new Vector2(1, 1));
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(2 * unit, 2 * unit));
        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(0, 0));

        if (ImGui.Begin("###DCGroupMenu", OverlayFlags))
        {
            var draw = ImGui.GetWindowDrawList();
            draw.AddRectFilled(menuMin, menuMin + menuSize, ImGui.ColorConvertFloat4ToU32(new Vector4(0.06f, 0.06f, 0.08f, 0.97f)));
            draw.AddRect(menuMin, menuMin + menuSize, ImGui.ColorConvertFloat4ToU32(RowBorder));

            if (ImGui.BeginChild("##menuScroll", new Vector2(0, 0)))
            {
                var innerWidth = ImGui.GetContentRegionAvail().X;

                if (DrawMenuEntry("全部大区", config.SelectedDataCenter == 0, innerWidth, itemHeight))
                    SelectDataCenter(0);

                foreach (var group in WorldData.Groups)
                    if (DrawMenuEntry($"{group.Name}（{group.WorldIds.Count}）", config.SelectedDataCenter == group.DataCenterId, innerWidth, itemHeight))
                        SelectDataCenter(group.DataCenterId);

                ImGui.EndChild();
            }
        }

        ImGui.End();
        ImGui.PopStyleVar(3);
    }

    private bool DrawMenuEntry(string label, bool selected, float width, float height)
    {
        var origin = ImGui.GetCursorScreenPos();
        ImGui.PushID(label);
        var clicked = ImGui.InvisibleButton("##entry", new Vector2(width, height));
        var hovered = ImGui.IsItemHovered();
        ImGui.PopID();

        var draw = ImGui.GetWindowDrawList();
        var min = origin;
        var max = new Vector2(origin.X + width, origin.Y + height);
        if (hovered) draw.AddRectFilled(min, max, ImGui.ColorConvertFloat4ToU32(new Vector4(0.24f, 0.22f, 0.30f, 1f)));

        var textSize = ImGui.CalcTextSize(label);
        draw.AddText(new Vector2(min.X + (width - textSize.X) * 0.5f, min.Y + (height - textSize.Y) * 0.5f),
            ImGui.ColorConvertFloat4ToU32(selected ? RowTextDim : RowText), label);

        if (clicked) menuOpen = false;
        return clicked;
    }

    private string CurrentDataCenterName() =>
        config.SelectedDataCenter == 0 ? "全部大区" : WorldData.FindGroup(config.SelectedDataCenter)?.Name ?? "全部大区";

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

        if (clicked && !isCurrent)
        {
            menuOpen = false;
            ClickWorld(worldId);
        }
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
}