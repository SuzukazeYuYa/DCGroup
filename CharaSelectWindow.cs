using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace DCGroup;

/// <summary>
/// 改造角色选择界面的「选择服务器」窗口（addon：<c>_CharaSelectWorldServer</c>）：
/// 把原生窗口整个藏掉，在原位按大区分组重绘一个同风格的窗口。
/// </summary>
/// <remarks>
/// 与游戏内「跨界传送」的做法一致——**只看几何、不写列表内存**：
/// - 服务器清单来自 <c>AddonCharaSelectWorldServer.WorldEntries</c>（每项含 <c>DisplayName</c> /
///   <c>WorldId</c> / <c>CharacterCount</c>），比字符串数组反推可靠，点击下标天然就是它在向量里的位置。
/// - 点击某行时向 addon 发原生回调，等价于玩家亲手点了那一行；回调形态先按「单值下标」发，
///   用 <c>AgentLobby.WorldId</c> 回读校验，不对就换另一种形态重试（最多三次）。
/// - 原生窗口只隐藏根节点 <c>1</c>，不改任何条目数据；窗口关闭或插件卸载时恢复显示。
/// </remarks>
internal sealed unsafe class CharaSelectWindow
{
    internal const string AddonName = "_CharaSelectWorldServer";

    /// <summary>整窗根节点 Id：只用来量几何，不再做隐藏。</summary>
    private const uint RootNodeId = 1;

    /// <summary>列表组件候选节点：5 是当前布局的服务器列表，6 / 4 是其它状态下的同位置列表。</summary>
    private static readonly uint[] ListNodeCandidates = [5u, 6u, 4u];

    private const float TitleHeight = 36f;
    private const float SelectorHeight = 28f;
    private const float RowHeight = 36f;
    private const int MaxSaneEntries = 128;

    /// <summary>悬停切换的停留帧数（约 0.13 秒 @60fps），避免鼠标扫过时连环切换。</summary>
    private const int HoverDwellFrames = 8;

    private const ImGuiWindowFlags PanelFlags =
        ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoMove |
        ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse | ImGuiWindowFlags.NoNav |
        ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.NoBringToFrontOnFocus | ImGuiWindowFlags.NoBackground;

    // 配色跟游戏内那个窗口保持一致：深蓝底、暖金字、极淡描边。
    // 原生窗口的框体和标题还在，用接近不透明的底色盖住，只留我们这一层。
    private static readonly Vector4 PanelFill = new(0.055f, 0.062f, 0.086f, 0.97f);
    private static readonly Vector4 PanelBorder = new(0.46f, 0.40f, 0.24f, 0.75f);
    private static readonly Vector4 TitleText = new(0.86f, 0.74f, 0.50f, 1f);
    private static readonly Vector4 RowText = new(0.905f, 0.898f, 0.878f, 1f);
    private static readonly Vector4 RowTextCurrent = new(1f, 0.94f, 0.72f, 1f);
    private static readonly Vector4 RowTextDim = new(0.58f, 0.58f, 0.62f, 1f);
    private static readonly Vector4 RowHover = new(1f, 1f, 1f, 0.09f);
    private static readonly Vector4 RowCurrent = new(1f, 1f, 1f, 0.05f);
    private static readonly Vector4 BarFill = new(0.06f, 0.06f, 0.08f, 0.72f);
    private static readonly Vector4 BarFillHover = new(0.10f, 0.10f, 0.13f, 0.86f);
    private static readonly Vector4 MenuFill = new(0.06f, 0.06f, 0.08f, 0.94f);
    private static readonly Vector4 MenuItemHover = new(1f, 1f, 1f, 0.12f);
    private static readonly Vector4 IconColor = new(0.85f, 0.78f, 0.55f, 0.9f);
    private static readonly Vector4 ScrollTrack = new(1f, 1f, 1f, 0.06f);
    private static readonly Vector4 ScrollThumb = new(0.86f, 0.74f, 0.50f, 0.55f);

    private readonly Configuration config;

    /// <summary>一行服务器：<see cref="NativeIndex"/> 就是它在原生列表里的下标。</summary>
    private readonly record struct WorldRow(uint NativeIndex, string Name, uint WorldId, uint CharacterCount);

    private readonly List<WorldRow> allWorlds = [];
    private readonly List<WorldRow> filtered = [];

    private nint owningAddon;
    private AtkResNode* hiddenNode;
    private Vector2 rectMin;
    private Vector2 rectSize;
    private Vector2 contentMin;
    private Vector2 contentSize;

    private uint dataCenterId;
    private bool dataCenterInitialized;
    private bool menuOpen;
    private float scroll;
    private Vector2 selectorMin;
    private Vector2 selectorSize;

    private uint pendingWorldId;
    private uint pendingNativeIndex;
    private bool pendingClose;
    private int pendingAttempt;
    private int pendingFrames;

    /// <summary>悬停切换：记录当前停住的行，停够若干帧才发回调，避免鼠标扫过时连环触发。</summary>
    private uint hoverWorldId;
    private int hoverFrames;

    internal CharaSelectWindow(Configuration config) => this.config = config;

    /// <summary>
    /// addon 生命周期：这里**不调用任何原生函数**。
    /// 事件回调是在游戏自己的 AtkEvent 派发里进来的，此时节点可能正在销毁或重建，
    /// 对缓存指针调 <c>ToggleVisibility</c> 会直接 0xC0000005 崩游戏（已实测）。
    /// 恢复显示统一放到每帧 <see cref="Draw"/> 里，用当场取到的指针做。
    /// </summary>
    internal void OnAddonEvent(AddonEvent type, AddonArgs args)
    {
        switch (type)
        {
            case AddonEvent.PostSetup:
            case AddonEvent.PostOpen:
                ResetState();
                break;

            case AddonEvent.PreHide:
            case AddonEvent.PreFinalize:
                // 只丢缓存，不碰节点：窗口关掉后节点状态由游戏自己处理，下次打开是新的节点树。
                hiddenNode = null;
                owningAddon = 0;
                allWorlds.Clear();
                filtered.Clear();
                pendingWorldId = 0;
                menuOpen = false;
                scroll = 0f;
                break;
        }
    }

    private void ResetState()
    {
        owningAddon = 0;
        dataCenterInitialized = false;
        menuOpen = false;
        scroll = 0f;
        pendingWorldId = 0;
        allWorlds.Clear();
        filtered.Clear();
    }

    /// <summary>
    /// 把原生列表节点恢复显示。只在插件卸载、或关闭总开关时调用，
    /// 并且用「当场取到的 addon 指针」重新找节点，绝不复用缓存的旧指针。
    /// </summary>
    internal void Restore()
    {
        hiddenNode = null;

        try
        {
            var unit = (AtkUnitBase*)(nint)Services.GameGui.GetAddonByName(AddonName);
            if (unit == null || !unit->IsVisible || unit->RootNode == null) return;

            var list = FindListNode(unit);
            if (list != null) list->ToggleVisibility(true);
        }
        catch (Exception ex)
        {
            Services.Log.Error(ex, "[DCGroup] 恢复原生服务器列表失败");
        }
    }

    internal void Draw()
    {
        var unit = (AtkUnitBase*)(nint)Services.GameGui.GetAddonByName(AddonName);
        var alive = unit != null && unit->IsVisible && unit->RootNode != null;

        if (!config.EnableCharaSelect)
        {
            // 关掉开关时把原生窗口放出来（窗口没开着就什么都不做）。
            if (alive) Restore();
            return;
        }

        if (!alive)
        {
            hiddenNode = null;
            return;
        }

        if (owningAddon != (nint)unit)
        {
            // 窗口重建：旧指针可能已释放，只丢弃不触碰。
            hiddenNode = null;
            ResetState();
            owningAddon = (nint)unit;
        }

        // 先量几何再隐藏：节点隐藏后几何仍然可读，但第一帧拿到的是最准的。
        if (rectSize.X < 8f) Measure(unit);
        if (rectSize.X < 8f || rectSize.Y < 8f) return;

        if (!ReadWorlds(unit)) return;

        HideNativeList(unit);
        UpdatePending(unit);

        if (ImGui.IsKeyPressed(ImGuiKey.Escape))
        {
            CloseAddon(unit);
            return;
        }

        DrawPanel(unit);
    }

    /// <summary>量出整窗与内容区的屏幕矩形（国服实测：整窗 274×522，内容区 246×465，偏移 (14,36)）。</summary>
    private void Measure(AtkUnitBase* unit)
    {
        var factor = config.UiScale > 0f ? config.UiScale : 1f;
        var root = unit->RootNode;

        rectMin = new Vector2(unit->X, unit->Y);
        rectSize = new Vector2(root->GetWidth(), root->GetHeight()) * factor;
        if (rectSize.X < 8f || rectSize.Y < 8f) return;

        contentMin = rectMin + new Vector2(14f, TitleHeight) * factor;
        contentSize = new Vector2(rectSize.X - 28f * factor, rectSize.Y - TitleHeight - 21f * factor);
    }

    /// <summary>从 <c>WorldEntries</c> 读服务器清单（名称 / worldId / 角色数），顺序即原生列表顺序。</summary>
    private bool ReadWorlds(AtkUnitBase* unit)
    {
        if (allWorlds.Count > 0) return true;

        var addon = (AddonCharaSelectWorldServer*)unit;
        var entries = addon->WorldEntries;
        var count = (int)entries.LongCount;
        if (count <= 0 || count > MaxSaneEntries) return false;

        var span = entries.AsSpan();
        for (var i = 0; i < count; i++)
        {
            var entry = span[i];
            var name = entry.DisplayName.ToString().Trim();
            if (name.Length == 0) continue;
            allWorlds.Add(new WorldRow((uint)i, name, entry.WorldId, entry.CharacterCount));
        }

        if (allWorlds.Count == 0) return false;

        // 默认选中「当前所选世界」所属大区，取不到就落到「全部」。
        if (!dataCenterInitialized)
        {
            var lobby = AgentLobby.Instance();
            var currentWorld = lobby == null ? 0u : lobby->WorldId;
            dataCenterId = WorldData.FindGroupByWorld(currentWorld)?.DataCenterId ?? 0u;
            dataCenterInitialized = true;
        }

        RebuildFiltered();
        return true;
    }

    private void RebuildFiltered()
    {
        filtered.Clear();
        var group = WorldData.FindGroup(dataCenterId);
        foreach (var row in allWorlds)
        {
            if (group == null || group.WorldIds.Contains(row.WorldId)) filtered.Add(row);
        }

        scroll = 0f;
    }

    /// <summary>
    /// 把原生列表节点藏起来。
    /// 注意：**不要隐藏整窗根节点**——实测那样会让 addon 自己的事件派发踩空指针
    /// （<c>AddonVirtualTable.OnAddonReceiveEvent → 原生 ReceiveEvent</c>，0xC0000005，RAX=0）。
    /// 只隐藏列表组件节点，和游戏内跨界传送窗口的做法一致，且原生窗口结构保持完整。
    /// </summary>
    private void HideNativeList(AtkUnitBase* unit)
    {
        if (hiddenNode != null) return;

        var node = FindListNode(unit);
        if (node == null) return;

        hiddenNode = node;
        node->ToggleVisibility(false);
        Services.Log.Information($"[DCGroup] 角色选择：已隐藏原生列表节点 {node->NodeId}");
    }

    /// <summary>找列表组件对应的节点（节点 5 为主，取不到就在同类型组件里找）。</summary>
    private static AtkResNode* FindListNode(AtkUnitBase* unit)
    {
        foreach (var nodeId in ListNodeCandidates)
        {
            var node = FindNode(unit, nodeId);
            if (node == null) continue;

            var list = unit->GetComponentListById(nodeId);
            if (list != null && list->ListLength > 0) return node;
        }

        // 兜底：扫第一个「有内容」的 List 组件节点。
        var uld = &unit->UldManager;
        for (var i = 0; i < uld->NodeListCount; i++)
        {
            var node = uld->NodeList[i];
            if (node == null || node->Type != NodeType.Component) continue;

            var component = ((AtkComponentNode*)node)->Component;
            if (component == null || component->GetComponentType() != ComponentType.List) continue;

            var list = (AtkComponentList*)component;
            if (list->ListLength > 0) return node;
        }

        return null;
    }

    private static AtkResNode* FindNode(AtkUnitBase* unit, uint nodeId)
    {
        var uld = &unit->UldManager;
        for (var i = 0; i < uld->NodeListCount; i++)
        {
            var node = uld->NodeList[i];
            if (node != null && node->NodeId == nodeId) return node;
        }

        return null;
    }

    private void DrawPanel(AtkUnitBase* unit)
    {
        var unitScale = config.UiScale > 0f ? config.UiScale : 1f;

        ImGui.SetNextWindowPos(rectMin);
        ImGui.SetNextWindowSize(rectSize);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowMinSize, new Vector2(1, 1));
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(0, 0));

        if (!ImGui.Begin("###DCGroupCharaSelect", PanelFlags))
        {
            ImGui.End();
            ImGui.PopStyleVar(2);
            return;
        }

        var draw = ImGui.GetWindowDrawList();
        var max = rectMin + rectSize;

        draw.AddRectFilled(rectMin, max, ImGui.ColorConvertFloat4ToU32(PanelFill));
        draw.AddRect(rectMin, max, ImGui.ColorConvertFloat4ToU32(PanelBorder));

        DrawTitleBar(draw, unit, unitScale);
        DrawSelector(unitScale);

        var rowsTop = contentMin.Y + SelectorHeight + 4f * unitScale;
        var rowsBottom = rectMin.Y + rectSize.Y - 8f * unitScale;
        DrawRows(draw, rowsTop, rowsBottom, unit, unitScale);

        DrawMenu(unitScale);
        UpdatePending(unit);

        ImGui.End();
        ImGui.PopStyleVar(2);
    }

    /// <summary>标题条：左侧「选择服务器组」，右侧关闭按钮（原生那套标题的仿制）。</summary>
    private void DrawTitleBar(ImDrawListPtr draw, AtkUnitBase* unit, float unitScale)
    {
        var text = "选择服务器组";
        var textSize = ImGui.CalcTextSize(text);
        draw.AddText(new Vector2(rectMin.X + 14f * unitScale,
                rectMin.Y + (TitleHeight * unitScale - textSize.Y) * 0.5f),
            ImGui.ColorConvertFloat4ToU32(TitleText), text);

        var closeSize = new Vector2(22f, 22f) * unitScale;
        var closeMin = new Vector2(rectMin.X + rectSize.X - 26f * unitScale,
            rectMin.Y + (TitleHeight * unitScale - closeSize.Y) * 0.5f);
        var closeMax = closeMin + closeSize;

        var mouse = ImGui.GetMousePos();
        var hovered = mouse.X >= closeMin.X && mouse.X <= closeMax.X &&
                      mouse.Y >= closeMin.Y && mouse.Y <= closeMax.Y;

        var color = ImGui.ColorConvertFloat4ToU32(hovered ? RowText : RowTextDim);
        var cx = (closeMin.X + closeMax.X) * 0.5f;
        var cy = (closeMin.Y + closeMax.Y) * 0.5f;
        var arm = 5f * unitScale;
        draw.AddLine(new Vector2(cx - arm, cy - arm), new Vector2(cx + arm, cy + arm), color, 1.6f);
        draw.AddLine(new Vector2(cx + arm, cy - arm), new Vector2(cx - arm, cy + arm), color, 1.6f);

        if (hovered && ImGui.IsMouseClicked(ImGuiMouseButton.Left)) CloseAddon(unit);
    }

    /// <summary>大区选择条：<c>◀ 陆行鸟 ▶</c>，两端箭头循环切换，中间点击展开菜单。</summary>
    private void DrawSelector(float unitScale)
    {
        selectorMin = new Vector2(contentMin.X, contentMin.Y);
        selectorSize = new Vector2(contentSize.X, SelectorHeight * unitScale);

        var arrowW = 18f * unitScale;
        var midW = Math.Max(selectorSize.X - arrowW * 2f, 24f * unitScale);

        ImGui.SetCursorScreenPos(selectorMin);
        var prev = ImGui.InvisibleButton("##charaPrev", new Vector2(arrowW, selectorSize.Y));
        ImGui.SetCursorScreenPos(new Vector2(selectorMin.X + selectorSize.X - arrowW, selectorMin.Y));
        var next = ImGui.InvisibleButton("##charaNext", new Vector2(arrowW, selectorSize.Y));
        ImGui.SetCursorScreenPos(new Vector2(selectorMin.X + arrowW, selectorMin.Y));
        var clicked = ImGui.InvisibleButton("##charaLabel", new Vector2(midW, selectorSize.Y));

        var draw = ImGui.GetWindowDrawList();
        var hovered = ImGui.IsMouseHoveringRect(selectorMin, selectorMin + selectorSize);
        draw.AddRectFilled(selectorMin, selectorMin + selectorSize,
            ImGui.ColorConvertFloat4ToU32(hovered || menuOpen ? BarFillHover : BarFill));
        draw.AddRect(selectorMin, selectorMin + selectorSize, ImGui.ColorConvertFloat4ToU32(PanelBorder));

        var label = CurrentDataCenterName();
        var textSize = ImGui.CalcTextSize(label);
        draw.AddText(new Vector2(selectorMin.X + arrowW + (midW - textSize.X) * 0.5f,
                selectorMin.Y + (selectorSize.Y - textSize.Y) * 0.5f),
            ImGui.ColorConvertFloat4ToU32(RowText), label);

        var cy = selectorMin.Y + selectorSize.Y * 0.5f;
        var leftCx = selectorMin.X + arrowW * 0.5f;
        var rightCx = selectorMin.X + selectorSize.X - arrowW * 0.5f;
        var color = ImGui.ColorConvertFloat4ToU32(RowText);
        draw.AddTriangleFilled(new Vector2(leftCx + 3f * unitScale, cy - 5f * unitScale),
            new Vector2(leftCx + 3f * unitScale, cy + 5f * unitScale),
            new Vector2(leftCx - 4f * unitScale, cy), color);
        draw.AddTriangleFilled(new Vector2(rightCx - 3f * unitScale, cy - 5f * unitScale),
            new Vector2(rightCx - 3f * unitScale, cy + 5f * unitScale),
            new Vector2(rightCx + 4f * unitScale, cy), color);

        if (pendingWorldId != 0) return;

        if (prev) CycleDataCenter(-1);
        else if (next) CycleDataCenter(1);
        else if (clicked) menuOpen = !menuOpen;
    }

    private void DrawRows(ImDrawListPtr draw, float top, float bottom, AtkUnitBase* unit, float unitScale)
    {
        var rowH = RowHeight * unitScale;
        var area = Math.Max(bottom - top, rowH);
        var visibleCount = Math.Max(1, (int)(area / rowH));
        var maxScroll = Math.Max(0f, filtered.Count - visibleCount);

        var mouse = ImGui.GetMousePos();
        var inRows = mouse.X >= contentMin.X && mouse.X <= contentMin.X + contentSize.X &&
                     mouse.Y >= top && mouse.Y <= bottom;

        if (inRows && ImGui.GetIO().MouseWheel != 0f) scroll -= ImGui.GetIO().MouseWheel * 1.5f;
        scroll = Math.Clamp(scroll, 0f, maxScroll);

        var start = (int)MathF.Floor(scroll);
        var frac = scroll - start;
        draw.PushClipRect(new Vector2(contentMin.X, top), new Vector2(contentMin.X + contentSize.X, bottom), true);

        var lobby = AgentLobby.Instance();
        var currentWorld = lobby == null ? 0u : lobby->WorldId;
        var hoverIndex = -1;

        for (var i = 0; i <= visibleCount && start + i < filtered.Count; i++)
        {
            var row = filtered[start + i];
            var rowTop = top + i * rowH - frac * rowH;
            if (rowTop + rowH < top || rowTop > bottom) continue;

            var rowMin = new Vector2(contentMin.X, rowTop);
            var rowMax = new Vector2(contentMin.X + contentSize.X, rowTop + rowH);

            // 角色数为 0 的行没有任何交互：既不高亮，也不参与悬停切换（与原版一致）。
            if (inRows && row.CharacterCount > 0 && mouse.Y >= rowMin.Y && mouse.Y < rowMax.Y)
                hoverIndex = start + i;

            if (row.WorldId == currentWorld)
                draw.AddRectFilled(rowMin, rowMax, ImGui.ColorConvertFloat4ToU32(RowCurrent));
            if (inRows && hoverIndex == start + i)
                draw.AddRectFilled(rowMin, rowMax, ImGui.ColorConvertFloat4ToU32(RowHover));

            var textColor = row.WorldId == currentWorld ? RowTextCurrent
                : row.CharacterCount == 0 ? RowTextDim
                : RowText;
            var textSize = ImGui.CalcTextSize(row.Name);
            draw.AddText(new Vector2(rowMin.X + 10f * unitScale, rowMin.Y + (rowH - textSize.Y) * 0.5f),
                ImGui.ColorConvertFloat4ToU32(textColor), row.Name);

            DrawCharacterCount(draw, row, rowMax, rowH, unitScale, textColor);
        }

        draw.PopClipRect();

        // 内容超出可视区时画一条极细的滚动条，位置与宽度都贴着右缘。
        if (maxScroll > 0f)
        {
            var trackW = 3f * unitScale;
            var trackX = contentMin.X + contentSize.X - trackW;
            draw.AddRectFilled(new Vector2(trackX, top), new Vector2(trackX + trackW, bottom),
                ImGui.ColorConvertFloat4ToU32(ScrollTrack));

            var ratio = visibleCount / (float)filtered.Count;
            var thumbH = Math.Max(area * ratio, 12f * unitScale);
            var travel = area - thumbH;
            var thumbY = top + travel * (scroll / maxScroll);
            draw.AddRectFilled(new Vector2(trackX, thumbY), new Vector2(trackX + trackW, thumbY + thumbH),
                ImGui.ColorConvertFloat4ToU32(ScrollThumb));
        }

        // 原版行为：悬停即可切换（不管该服有没有角色），角色数为 0 的行点击无效。
        UpdateHoverSwitch(hoverIndex, currentWorld, unit);

        if (hoverIndex < 0 || !ImGui.IsMouseClicked(ImGuiMouseButton.Left) || menuOpen) return;

        var target = filtered[hoverIndex];
        if (target.CharacterCount == 0)
        {
            Services.Log.Debug($"[DCGroup] 角色选择：{target.Name} 没有角色，点击忽略（与原版一致）");
            return;
        }

        ClickWorld(unit, target);
    }

    /// <summary>
    /// 悬停切换：鼠标在同一行停住 <see cref="HoverDwellFrames"/> 帧就向原生窗口发一次选择，
    /// 相当于原版的「鼠标划过就预览该服」；已经在目标服上、或上一次操作还没结算时不动手。
    /// </summary>
    private void UpdateHoverSwitch(int hoverIndex, uint currentWorld, AtkUnitBase* unit)
    {
        if (hoverIndex < 0 || hoverIndex >= filtered.Count)
        {
            hoverWorldId = 0;
            hoverFrames = 0;
            return;
        }

        var row = filtered[hoverIndex];
        if (row.WorldId != hoverWorldId)
        {
            hoverWorldId = row.WorldId;
            hoverFrames = 0;
            return;
        }

        hoverFrames++;
        if (hoverFrames != HoverDwellFrames) return;

        // 0 角色的行悬停也不切换：鼠标停在这种行上等于没停。
        if (row.CharacterCount == 0) return;
        if (row.WorldId == currentWorld || pendingWorldId != 0 || menuOpen) return;

        RequestSelect(unit, row, closeOnApply: false);
    }

    /// <summary>角色数：右侧一个小人图标 + 数字，与原生的信息位对应。</summary>
    private static void DrawCharacterCount(ImDrawListPtr draw, WorldRow row, Vector2 rowMax, float rowH,
        float unitScale, Vector4 textColor)
    {
        if (row.CharacterCount == 0) return;

        var text = row.CharacterCount.ToString();
        var textSize = ImGui.CalcTextSize(text);
        var cy = rowMax.Y - rowH * 0.5f;
        var textX = rowMax.X - 10f * unitScale - textSize.X;
        draw.AddText(new Vector2(textX, cy - textSize.Y * 0.5f),
            ImGui.ColorConvertFloat4ToU32(textColor), text);

        var iconCx = textX - 8f * unitScale;
        var color = ImGui.ColorConvertFloat4ToU32(IconColor);
        draw.AddCircleFilled(new Vector2(iconCx, cy - 3.5f * unitScale), 2.4f * unitScale, color);
        draw.AddRectFilled(new Vector2(iconCx - 3.6f * unitScale, cy + 0.8f * unitScale),
            new Vector2(iconCx + 3.6f * unitScale, cy + 5.4f * unitScale), color, 2f * unitScale);
    }

    /// <summary>大区菜单：用前景绘制层画，永远盖在服务器行之上。</summary>
    private void DrawMenu(float unitScale)
    {
        if (!menuOpen) return;

        if (ImGui.IsKeyPressed(ImGuiKey.Escape))
        {
            menuOpen = false;
            return;
        }

        var itemHeight = 24f * unitScale;
        var labels = new List<string> { "全部" };
        labels.AddRange(WorldData.Groups.Select(g => g.Name));

        var menuMin = new Vector2(selectorMin.X, selectorMin.Y + selectorSize.Y + 2f * unitScale);
        var menuSize = new Vector2(selectorSize.X, labels.Count * itemHeight + 4f * unitScale);
        var menuMax = menuMin + menuSize;

        var draw = ImGui.GetForegroundDrawList();
        draw.AddRectFilled(menuMin, menuMax, ImGui.ColorConvertFloat4ToU32(MenuFill));
        draw.AddRect(menuMin, menuMax, ImGui.ColorConvertFloat4ToU32(PanelBorder));

        var mouse = ImGui.GetMousePos();
        var hoveredIndex = -1;
        for (var i = 0; i < labels.Count; i++)
        {
            var itemMin = new Vector2(menuMin.X + 2f * unitScale, menuMin.Y + 2f * unitScale + i * itemHeight);
            if (mouse.X >= itemMin.X && mouse.X <= menuMax.X - 2f * unitScale &&
                mouse.Y >= itemMin.Y && mouse.Y <= itemMin.Y + itemHeight)
                hoveredIndex = i;
        }

        for (var i = 0; i < labels.Count; i++)
        {
            var itemMin = new Vector2(menuMin.X + 2f * unitScale, menuMin.Y + 2f * unitScale + i * itemHeight);
            var itemMax = new Vector2(menuMax.X - 2f * unitScale, itemMin.Y + itemHeight);
            if (i == hoveredIndex)
                draw.AddRectFilled(itemMin, itemMax, ImGui.ColorConvertFloat4ToU32(MenuItemHover));

            var selected = dataCenterId == (i == 0 ? 0u : WorldData.Groups[i - 1].DataCenterId);
            var textSize = ImGui.CalcTextSize(labels[i]);
            draw.AddText(new Vector2(itemMin.X + (itemMax.X - itemMin.X - textSize.X) * 0.5f,
                    itemMin.Y + (itemHeight - textSize.Y) * 0.5f),
                ImGui.ColorConvertFloat4ToU32(selected ? RowTextDim : RowText), labels[i]);
        }

        if (!ImGui.IsMouseClicked(ImGuiMouseButton.Left)) return;

        if (hoveredIndex >= 0)
        {
            dataCenterId = hoveredIndex == 0 ? 0u : WorldData.Groups[hoveredIndex - 1].DataCenterId;
            RebuildFiltered();
            menuOpen = false;
            return;
        }

        var inSelector = mouse.X >= selectorMin.X && mouse.X <= selectorMin.X + selectorSize.X &&
                         mouse.Y >= selectorMin.Y && mouse.Y <= selectorMin.Y + selectorSize.Y;
        if (!inSelector) menuOpen = false;
    }

    private void CycleDataCenter(int direction)
    {
        var ids = new List<uint> { 0u };
        ids.AddRange(WorldData.Groups.Select(g => g.DataCenterId));

        var index = ids.IndexOf(dataCenterId);
        if (index < 0) index = 0;

        dataCenterId = ids[(index + direction + ids.Count) % ids.Count];
        RebuildFiltered();
    }

    private string CurrentDataCenterName() =>
        dataCenterId == 0 ? "全部" : WorldData.FindGroup(dataCenterId)?.Name ?? "全部";

    /// <summary>
    /// 点击服务器：先按最可能的回调形态发一次，再用 <c>AgentLobby.WorldId</c> 回读校验，
    /// 不是目标就换形态重试。点击会同时关闭原生窗口（等同原版的确认动作）。
    /// </summary>
    private void ClickWorld(AtkUnitBase* unit, WorldRow row) => RequestSelect(unit, row, closeOnApply: true);

    /// <summary>
    /// 请求把目标服设为当前选择。
    /// <paramref name="closeOnApply"/> 为 true 时用「会关窗」的回调形态（点击），
    /// 为 false 时用「只切预览、不关窗」的形态（悬停），成功后窗口保持打开。
    /// </summary>
    private void RequestSelect(AtkUnitBase* unit, WorldRow row, bool closeOnApply)
    {
        pendingWorldId = row.WorldId;
        pendingNativeIndex = row.NativeIndex;
        pendingClose = closeOnApply;
        pendingAttempt = 0;
        pendingFrames = 0;
        menuOpen = false;

        // 悬停切换时清掉悬停计数，避免停在同一行反复触发。
        hoverFrames = 0;
        FireAttempt(unit);
    }

    private void FireAttempt(AtkUnitBase* unit)
    {
        var index = (int)pendingNativeIndex;
        Services.Log.Information($"[DCGroup] 角色选择：请求 worldId={pendingWorldId} 下标={index} " +
                                 $"形态={pendingAttempt} 关窗={pendingClose}");

        switch (pendingAttempt)
        {
            case 0:
                if (pendingClose)
                {
                    unit->FireCallbackInt(index);
                    break;
                }

                // 悬停模式优先用「不关窗」的单值回调。
                FireOneValue(unit, index, close: false);
                break;

            case 1:
                FireOneValue(unit, index, close: pendingClose);
                break;

            default:
            {
                var values = stackalloc AtkValue[2];
                values[0].Type = AtkValueType.Int;
                values[0].Int = 0;
                values[1].Type = AtkValueType.Int;
                values[1].Int = index;
                unit->FireCallback(2, values, pendingClose);
                break;
            }
        }
    }

    private static void FireOneValue(AtkUnitBase* unit, int index, bool close)
    {
        var values = stackalloc AtkValue[1];
        values[0].Type = AtkValueType.Int;
        values[0].Int = index;
        unit->FireCallback(1, values, close);
    }

    /// <summary>校验上一次请求是否生效：<c>AgentLobby.WorldId</c> 变成目标世界即成功。</summary>
    private void UpdatePending(AtkUnitBase* unit)
    {
        if (pendingWorldId == 0) return;

        pendingFrames++;
        var lobby = AgentLobby.Instance();
        var current = lobby == null ? 0u : lobby->WorldId;

        if (current == pendingWorldId)
        {
            Services.Log.Information($"[DCGroup] 角色选择：已切换 worldId={pendingWorldId}" +
                                     $"（形态 {pendingAttempt}，关窗={pendingClose}）");
            pendingWorldId = 0;
            return;
        }

        // 给游戏 30 帧反应时间，仍没生效再换下一种回调形态。
        if (pendingFrames < 30) return;

        pendingAttempt++;
        if (pendingAttempt > 2)
        {
            Services.Log.Warning($"[DCGroup] 角色选择：三种回调都没能切到 worldId={pendingWorldId}（当前 {current}）");
            pendingWorldId = 0;
            return;
        }

        pendingFrames = 0;
        FireAttempt(unit);
    }

    /// <summary>关闭原生窗口（我们的关闭按钮 / ESC 都走这里）；关窗后 PreHide 会把根节点恢复。</summary>
    private static void CloseAddon(AtkUnitBase* unit) => unit->Close(true);
}