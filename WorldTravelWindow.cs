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

    /// <summary>探针开关：显示隐藏分支（节点 2）里的原生大区下拉，隐藏当前 TreeList。</summary>
    private bool legacyMode;
    private bool legacyModeApplied;
    private string appliedSignature = string.Empty;
    private string lastDestination = string.Empty;
    private bool nativeInputDisabled;
    private int highlightedRow = -1;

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
            RestoreNativeInput();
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
        appliedSignature = string.Empty;
        lastDestination = string.Empty;
        RestoreNativeInput();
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

        // 探针：把隐藏分支（原生大区下拉 + 老布局列表）显示出来，其它一概不画。
        if (legacyMode)
        {
            ApplyLegacyVisibility(unit, true);
            return;
        }

        if (legacyModeApplied)
        {
            ApplyLegacyVisibility(unit, false);
            legacyModeApplied = false;
        }

        var (min, size) = MeasureList(unit, list);
        if (size.X < 8 || size.Y < 8) return;

        var fontScope = gameFont.Available ? gameFont.Push() : null;
        try
        {
            if (config.NativeList)
            {
                // 列表保持原生：不隐藏、不自绘，只把条目数与文字改成当前分组。
                // 原生指针操作单独兜住异常，否则某一帧出错会把标题条一起吞掉、看起来就是“点不动”。
                try
                {
                    ApplyNativeListFilter(unit);
                    HandleNativeClicks(unit);
                    WatchNativeSelection();
                }
                catch (Exception ex)
                {
                    Services.Log.Error(ex, "[DCGroup] 原生列表操作失败");
                }

                var anchor = HeaderAnchorForNativeList(unit, min);
                DrawDataCenterSelector(anchor);
                DrawDataCenterMenu();
            }
            else
            {
                RestoreNativeInput();
                HideNativeList(list);
                DrawDataCenterSelector(min);
                var unitScale = config.UiScale > 0f ? config.UiScale : 1f;
                var rowsMin = new Vector2(min.X, headerMin.Y + headerSize.Y + 2 * unitScale);
                DrawWorldRows(rowsMin, min + size);
                DrawDataCenterMenu();
            }

            UpdateTravelAttempt();
        }
        finally
        {
            fontScope?.Dispose();
        }

        if (!dumpedForThisOpen)
        {
            dumpedForThisOpen = true;
            AddonDump.AutoWrite(unit);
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
        nativeInputDisabled = false;
        highlightedRow = -1;

        if (hiddenNode == null) return;

        if (!hiddenNode->IsVisible()) hiddenNode->ToggleVisibility(true);
        hiddenNode = null;
    }

    /// <summary>把 TreeList 的输入还回去（插件卸载、切回自绘、开关窗口时都要做）。</summary>
    internal void RestoreNativeInput()
    {
        if (!nativeInputDisabled) return;

        var unit = (AtkUnitBase*)(nint)Services.GameGui.GetAddonByName(AddonName);
        if (unit != null)
        {
            var node = FindNodeById(unit, 20);
            var component = node == null ? null : ((AtkComponentNode*)node)->Component;
            if (component != null && component->GetComponentType() == ComponentType.TreeList)
                ((AtkComponentTreeList*)component)->SetEnabledState(true);
        }

        nativeInputDisabled = false;
        highlightedRow = -1;
    }

    /// <summary>切换列表模式后重置缓存，让下一帧重新套用。</summary>
    internal void Reload()
    {
        appliedSignature = string.Empty;
        lastDestination = string.Empty;
        RestoreNativeList();
    }

    /// <summary>
    /// 原生列表模式下的标题条锚点：贴着「服务器列表」文字标签（节点 19）的右边缘，
    /// 高度与标签行对齐。这样既不盖标签，也不压列表第一行。
    /// </summary>
    private static Vector2 HeaderAnchorForNativeList(AtkUnitBase* unit, Vector2 listMin)
    {
        var label = FindNodeById(unit, 19);
        if (label == null || label->GetWidth() < 8f)
            return new Vector2(listMin.X + 210f, listMin.Y - 26f);

        return new Vector2(label->ScreenX + label->GetWidth() + 16f, label->ScreenY - 2f);
    }

    /// <summary>
    /// 大区选择区：画一条“大区：陆行鸟 ▾”的标题条，点一下在下方弹出菜单。
    /// 形状与交互按游戏右键菜单做（悬停高亮、点选生效、ESC/点列表关闭）。
    /// </summary>
    private void DrawDataCenterSelector(Vector2 listMin)
    {
        var unit = config.UiScale > 0f ? config.UiScale : 1f;
        headerSize = new Vector2(Math.Min(config.ComboWidth * unit, 210 * unit), 24 * unit);
        headerMin = new Vector2(
            listMin.X + config.ComboOffsetX * unit,
            listMin.Y + config.ComboOffsetY * unit);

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

    /// <summary>
    /// 大区菜单：直接用前景绘制层画（<see cref="ImGui.GetForegroundDrawList"/>），
    /// 因此永远盖在列表之上，不受 ImGui 窗口 z-order 影响。命中测试手动做。
    /// </summary>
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
        var labels = new List<string> { "全部大区" };
        labels.AddRange(WorldData.Groups.Select(g => $"{g.Name}（{g.WorldIds.Count}）"));

        var menuMin = new Vector2(headerMin.X, headerMin.Y + headerSize.Y + 2 * unit);
        var menuSize = new Vector2(Math.Max(headerSize.X, 150 * unit), labels.Count * itemHeight + 4 * unit);
        var menuMax = menuMin + menuSize;

        var draw = ImGui.GetForegroundDrawList();
        draw.AddRectFilled(menuMin, menuMax, ImGui.ColorConvertFloat4ToU32(new Vector4(0.06f, 0.06f, 0.08f, 0.97f)));
        draw.AddRect(menuMin, menuMax, ImGui.ColorConvertFloat4ToU32(RowBorder));

        var mouse = ImGui.GetMousePos();
        var hoveredIndex = -1;
        for (var i = 0; i < labels.Count; i++)
        {
            var itemMin = new Vector2(menuMin.X + 2 * unit, menuMin.Y + 2 * unit + i * itemHeight);
            var itemMax = new Vector2(menuMax.X - 2 * unit, itemMin.Y + itemHeight);
            if (mouse.X >= itemMin.X && mouse.X <= itemMax.X && mouse.Y >= itemMin.Y && mouse.Y <= itemMax.Y)
                hoveredIndex = i;
        }

        for (var i = 0; i < labels.Count; i++)
        {
            var itemMin = new Vector2(menuMin.X + 2 * unit, menuMin.Y + 2 * unit + i * itemHeight);
            var itemMax = new Vector2(menuMax.X - 2 * unit, itemMin.Y + itemHeight);
            if (i == hoveredIndex)
                draw.AddRectFilled(itemMin, itemMax, ImGui.ColorConvertFloat4ToU32(new Vector4(0.24f, 0.22f, 0.30f, 1f)));

            var selected = config.SelectedDataCenter == (i == 0 ? 0 : WorldData.Groups[i - 1].DataCenterId);
            var textSize = ImGui.CalcTextSize(labels[i]);
            draw.AddText(new Vector2(itemMin.X + (itemMax.X - itemMin.X - textSize.X) * 0.5f,
                    itemMin.Y + (itemHeight - textSize.Y) * 0.5f),
                ImGui.ColorConvertFloat4ToU32(selected ? RowTextDim : RowText), labels[i]);
        }

        if (!ImGui.IsMouseClicked(ImGuiMouseButton.Left)) return;

        if (hoveredIndex >= 0)
        {
            SelectDataCenter(hoveredIndex == 0 ? 0u : WorldData.Groups[hoveredIndex - 1].DataCenterId);
            return;
        }

        // 点菜单外（且不是标题条）就关闭。
        var inHeader = mouse.X >= headerMin.X && mouse.X <= headerMin.X + headerSize.X &&
                       mouse.Y >= headerMin.Y && mouse.Y <= headerMin.Y + headerSize.Y;
        if (!inHeader) menuOpen = false;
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
    private void ClickWorld(uint worldId) => SelectWorld(WorldData.GetName(worldId));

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
    /// 原生列表筛选：不改可见性、不画一行，只把 TreeList 的条目数与每行文字换成当前分组。
    /// 这样行高、悬停、选中、滚动全是游戏的，插件只提供数据。
    /// </summary>
    /// <remarks>
    /// 注意：<c>AtkComponentTreeList</c> 是**内嵌** <c>AtkComponentList</c>，不是继承，
    /// 所以取 <c>ListLength/ItemHeight/NumVisibleRows</c> 必须走 <c>GetComponentListById</c>，
    /// 不能把 TreeList 指针强转成 List（会读到父结构里的无关字段）。
    /// </remarks>
    private void ApplyNativeListFilter(AtkUnitBase* unit)
    {
        var node = FindNodeById(unit, 20);
        var component = node == null ? null : ((AtkComponentNode*)node)->Component;
        if (component == null || component->GetComponentType() != ComponentType.TreeList) return;

        var tree = (AtkComponentTreeList*)component;
        var list = unit->GetComponentListById(20);
        var names = CurrentWorldNames();
        if (names.Length == 0) return;

        if (node->IsVisible() == false) node->ToggleVisibility(true);

        // 原生 addon 每次刷新都会按 AtkValues 重建条目，所以要每帧核对，被改回去就再写一遍。
        var current = tree->GetItemCount();
        if (current == names.Length && appliedSignature == SignatureOf(names)) return;

        tree->SetItemCount((short)names.Length);
        for (var i = 0; i < names.Length; i++) tree->SetItemLabel(i, names[i]);

        tree->UpdateListItems();
        tree->RecalculateVisibleItems(false);
        tree->ScrollToItem(0);

        appliedSignature = SignatureOf(names);
        var itemHeight = list == null ? -1 : list->ItemHeight;
        Services.Log.Information($"[DCGroup] 原生列表 {current}→{tree->GetItemCount()} 条" +
                                 $"（期望 {names.Length}，ListLength={(list == null ? -1 : list->ListLength)}，" +
                                 $"ItemHeight={itemHeight}，rows={(list == null ? -1 : list->NumVisibleRows)}）");
        Services.Chat.Print($"[DCGroup] 列表 {current}→{tree->GetItemCount()} 条" +
                            $"（ListLength={(list == null ? -1 : list->ListLength)}，行高={itemHeight}）");
    }

    private static string SignatureOf(string[] names) => $"{names.Length}|{string.Join(",", names)}";

    /// <summary>
    /// 点击接管：关掉 TreeList 自己的输入，避免游戏按它 28 台的老下标写错目标；
    /// 鼠标位置换算成行号后由插件发原生回调（<c>FireCallback</c>，走的还是游戏自己的点击流程），
    /// 悬停高亮用 <c>SetItemHighlightedState</c> 补，外观仍是原生。
    /// </summary>
    private void HandleNativeClicks(AtkUnitBase* unit)
    {
        var node = FindNodeById(unit, 20);
        var component = node == null ? null : ((AtkComponentNode*)node)->Component;
        if (component == null || component->GetComponentType() != ComponentType.TreeList) return;

        var list = unit->GetComponentListById(20);
        if (list == null) return;

        var tree = (AtkComponentTreeList*)component;
        if (!nativeInputDisabled)
        {
            tree->SetEnabledState(false);
            nativeInputDisabled = true;
        }

        var scaleY = node->ScaleY <= 0 ? 1f : node->ScaleY;
        var itemHeight = list->ItemHeight * scaleY;
        if (itemHeight <= 1f) return;

        var names = CurrentWorldNames();
        var mouse = ImGui.GetMousePos();
        var left = node->ScreenX;
        var top = node->ScreenY;
        var right = left + node->GetWidth() * (node->ScaleX <= 0 ? 1f : node->ScaleX);
        var bottom = top + node->GetHeight() * (node->ScaleY <= 0 ? 1f : node->ScaleY);

        var inside = mouse.X >= left && mouse.X <= right && mouse.Y >= top && mouse.Y <= bottom;
        var row = inside ? (int)((mouse.Y - top) / itemHeight) : -1;
        if (row >= names.Length) row = -1;

        if (row != highlightedRow)
        {
            if (highlightedRow >= 0) tree->SetItemHighlightedState(highlightedRow, false, true);
            if (row >= 0) tree->SetItemHighlightedState(row, true, false);
            highlightedRow = row;
        }

        if (row < 0 || !inside || ImGui.GetIO().WantCaptureMouse) return;
        if (!ImGui.IsMouseClicked(ImGuiMouseButton.Left)) return;

        SelectWorld(names[row]);
    }

    /// <summary>按服务器名发原生点击回调（下标由数组布局换算，已实测可用）。</summary>
    private void SelectWorld(string worldName)
    {
        var unit = (AtkUnitBase*)(nint)Services.GameGui.GetAddonByName(AddonName);
        if (unit == null || !unit->IsVisible)
        {
            Services.Chat.Print("[DCGroup] 跨界传送窗口已关闭，无法发起传送");
            return;
        }

        var entries = WorldTranslate.ReadAll();
        var list = unit->GetComponentListById(20);
        var listLength = list != null ? (int)list->ListLength : 0;

        if (!WorldTranslate.TryGetSelectIndex(entries, worldName, listLength, out var selectIndex))
        {
            Services.Chat.Print($"[DCGroup] 原生列表里找不到 {worldName}，请执行 /dcgroup dump");
            return;
        }

        var worldId = WorldData.TryGetId(worldName, out var id) ? id : 0;
        pendingWorld = worldId;
        pendingName = worldName;
        pendingCandidates = [selectIndex, selectIndex - 1, selectIndex + 1];
        pendingStep = 0;
        FireAttempt(unit);
    }

    /// <summary>当前分组要显示的服务器名；「全部大区」时退回数组里的 28 台原名。</summary>
    private string[] CurrentWorldNames()
    {
        if (WorldData.FindGroup(config.SelectedDataCenter) is { } group)
            return group.WorldIds.Select(WorldData.GetName).ToArray();

        var entries = WorldTranslate.ReadAll();
        if (!WorldTranslate.TryGetWorldRange(entries, 28, out var start, out var last))
            return [];

        return entries[start..(last + 1)].Where(x => x.Length > 0).ToArray();
    }

    /// <summary>
    /// 原生点击兜底：游戏按它自己的下标写目标服，可能和我们显示的行对不上。
    /// 一旦发现 agent 目标变了、且这个目标在数组里的行号对应的应该是别的服，就取消并改发正确下标。
    /// </summary>
    private void WatchNativeSelection()
    {
        var agent = AgentWorldTravel.Instance();
        if (agent == null) return;

        var destination = agent->DestinationWorldName.ToString();
        if (destination == lastDestination) return;
        lastDestination = destination;

        if (destination.Length == 0 || pendingWorld != 0) return;

        var entries = WorldTranslate.ReadAll();
        if (!WorldTranslate.TryGetWorldRange(entries, 28, out var start, out var last)) return;

        var row = Array.IndexOf(entries, destination, start, last - start + 1);
        if (row < 0) return;

        var names = CurrentWorldNames();
        var rowOffset = row - start;
        if (rowOffset >= names.Length)
        {
            // 点到了超出本分组条数的空行：游戏按 28 台的老下标写了个别的服，直接取消。
            WorldTranslate.CancelYesNo();
            Services.Chat.Print($"[DCGroup] 该行不属于当前分组（第 {rowOffset + 1} 行 > {names.Length} 台），已取消");
            return;
        }

        if (names[rowOffset] == destination) return;

        // 行号 rowOffset 上显示的是 names[rowOffset]，游戏却写成了别的服 → 改发正确下标。
        var worldId = WorldData.TryGetId(names[rowOffset], out var id) ? id : 0;
        if (worldId == 0) return;

        Services.Log.Warning($"[DCGroup] 原生点击落到 '{destination}'，行 {rowOffset} 应为 '{names[rowOffset]}'，改发正确下标");
        WorldTranslate.CancelYesNo();

        var unit = (AtkUnitBase*)(nint)Services.GameGui.GetAddonByName(AddonName);
        if (unit == null || !unit->IsVisible) return;

        if (WorldTranslate.TryGetSelectIndex(entries, names[rowOffset], 28, out var selectIndex))
        {
            pendingWorld = worldId;
            pendingName = names[rowOffset];
            pendingCandidates = [selectIndex];
            pendingStep = 0;
            FireAttempt(unit);
        }
    }

    /// <summary>探针：开关隐藏分支（节点 2 里的原生大区下拉 + 老布局列表）。</summary>
    internal string ToggleLegacy()
    {
        var unit = (AtkUnitBase*)(nint)Services.GameGui.GetAddonByName(AddonName);
        if (unit == null || !unit->IsVisible) return "请先打开跨界传送窗口";

        legacyMode = !legacyMode;
        if (!legacyMode) ApplyLegacyVisibility(unit, false);
        else ApplyLegacyVisibility(unit, true);

        return legacyMode
            ? "已切到隐藏分支：原生大区下拉 + 老布局列表，看一眼窗口显示成什么样，再 /dcgroup dump"
            : "已切回「隐藏 + 自绘」模式";
    }

    /// <summary>把节点 2（隐藏布局）和节点 20（TreeList）的可见性对调。</summary>
    private void ApplyLegacyVisibility(AtkUnitBase* unit, bool legacy)
    {
        var legacyRoot = FindNodeById(unit, 2);
        if (legacyRoot != null && legacyRoot->IsVisible() != legacy) legacyRoot->ToggleVisibility(legacy);

        var treeList = FindNodeById(unit, 20);
        if (treeList != null && treeList->IsVisible() == legacy) treeList->ToggleVisibility(!legacy);

        legacyModeApplied = legacy;
    }

    private static AtkResNode* FindNodeById(AtkUnitBase* unit, uint id)
    {
        var uld = &unit->UldManager;
        for (var i = 0; i < uld->NodeListCount; i++)
        {
            var node = uld->NodeList[i];
            if (node != null && node->NodeId == id) return node;
        }

        return null;
    }
}