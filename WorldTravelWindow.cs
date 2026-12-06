using System.Numerics;
using System.Text;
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

    /// <summary>列表行高基准（实测原生 24）。配置里只存相对基准的微调，0 表示用基准值。</summary>
    internal const float BaseRowHeight = 24f;

    /// <summary>大区选择条宽度基准（原生 World Visit 的窄条观感）。配置里只存微调，0 表示用基准值。</summary>
    internal const float BaseComboWidth = 120f;

    /// <summary>行高允许的上下限，防止配置值把行压扁或撑爆列表区。</summary>
    private const float MinRowHeight = 18f;
    private const float MaxRowHeight = 32f;

    /// <summary>选择条宽度允许的上下限。</summary>
    private const float MinComboWidth = 80f;
    private const float MaxComboWidth = 210f;

    /// <summary>把「基准 + 微调」后的行高夹到安全区间。</summary>
    internal static float ClampRowHeight(float value) => Math.Clamp(value, MinRowHeight, MaxRowHeight);

    /// <summary>把「基准 + 微调」后的选择条宽度夹到安全区间。</summary>
    internal static float ClampComboWidth(float value) => Math.Clamp(value, MinComboWidth, MaxComboWidth);

    /// <summary>覆盖在原生窗口上的透明层：不要装饰、不要背景、不接受焦点。</summary>
    private const ImGuiWindowFlags OverlayFlags =
        ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoMove |
        ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse | ImGuiWindowFlags.NoNav |
        ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.NoBringToFrontOnFocus |
        ImGuiWindowFlags.NoBackground;

    /// <summary>原生列表组件的候选节点 ID：20 为当前布局的服务器列表，7 为带大区下拉的历史布局。</summary>
    private static readonly uint[] ListNodeCandidates = [20u, 7u];

    // 行与底板全部透明，直接透出游戏窗口自身的背景；只有悬停/当前服有一层很淡的提亮。
    private static readonly Vector4 RowFill = new(0f, 0f, 0f, 0f);
    private static readonly Vector4 RowFillHover = new(1f, 1f, 1f, 0.08f);
    private static readonly Vector4 RowFillCurrent = new(1f, 1f, 1f, 0.05f);
    private static readonly Vector4 RowBorder = new(1f, 1f, 1f, 0.10f);
    private static readonly Vector4 RowText = new(0.905f, 0.898f, 0.878f, 1f);
    private static readonly Vector4 RowTextDim = new(0.58f, 0.58f, 0.62f, 1f);
    private static readonly Vector4 HeaderText = new(0.86f, 0.74f, 0.50f, 1f);
    private static readonly Vector4 BarFill = new(0.06f, 0.06f, 0.08f, 0.72f);
    private static readonly Vector4 BarFillHover = new(0.10f, 0.10f, 0.13f, 0.86f);
    private static readonly Vector4 MenuFill = new(0.06f, 0.06f, 0.08f, 0.80f);
    private static readonly Vector4 MenuItemHover = new(1f, 1f, 1f, 0.12f);
    private static readonly Vector4 IconColor = new(0.85f, 0.78f, 0.55f, 1f);

    /// <summary>标题条与服务器行共用的文字左边距：箭头宽度 + 内缩，保证两处文字左缘对齐。</summary>
    private static float TextInset(float unit) => 18 * unit + 8 * unit;

    /// <summary>
    /// 服务器行文字在 <see cref="TextInset"/> 之上再右移半个汉字宽（按当前字体实测，
    /// 已含缩放，所以不再乘 unit）。只作用于服务器名与它左侧的图标槽位，标题条不动。
    /// </summary>
    private static float RowTextShift() => ImGui.CalcTextSize("国").X * 0.5f;

    private readonly Configuration config;
    private readonly IFontAtlas fontAtlas;

    /// <summary>游戏字体（Axis）在 100% 下的字号，实际字号 = 该值 × 缩放比。</summary>
    private const float BaseGameFontSize = 20f;

    /// <summary>
    /// 字号相对卫月默认字号的收缩系数。按基线 1:1 画出来比原生文字略大，
    /// 0.85 是实测观感最接近原生的值（可用 <c>/dcgroup fontscale</c> 写死覆盖）。
    /// </summary>
    internal const float FontScale = 0.85f;

    private IFontHandle? gameFont;
    private IFontHandle? defaultFont;

    /// <summary>当前这一帧的 UI 缩放比：1.0 = 游戏 UI 缩放 100%。</summary>
    private float uiScale = 1f;

    /// <summary>卫月默认字体在缩放 1.0 下的字号，首帧取一次，避免被自己 push 的字体带偏。</summary>
    private float baseFontPx;

    /// <summary>已建好的字体像素字号，用于判断是否需要重建（缩放变了才重建）。</summary>
    private float builtFontPx = -1f;

    /// <summary>原生图标是否已尝试解析（每个窗口只解一次）。</summary>
    private bool iconResolved;

    /// <summary>原生图标是否可用；false 时退回矢量绘制。</summary>
    private bool pinIconReady;
    private bool homeIconReady;

    /// <summary>原生图标贴图与其 UV 范围。</summary>
    private ImTextureID pinTex;
    private ImTextureID homeTex;
    private Vector2 pinUv0;
    private Vector2 pinUv1;
    private Vector2 homeUv0;
    private Vector2 homeUv1;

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

    /// <summary>缩放比是为哪个 addon 实例解出来的；换窗口就重解一次。</summary>
    private nint scaleResolvedFor;

    /// <summary>大区选择区（点一下弹出菜单），位置与尺寸每帧重算，供菜单定位。</summary>
    private Vector2 headerMin;
    private Vector2 headerSize;
    private bool menuOpen;

    /// <summary>探针开关：显示隐藏分支（节点 2）里的原生大区下拉，隐藏当前 TreeList。</summary>
    private bool legacyMode;
    private bool legacyModeApplied;
    private bool modalOpen;
    private string appliedSignature = string.Empty;

    internal WorldTravelWindow(Configuration config, IFontAtlas fontAtlas)
    {
        this.config = config;
        this.fontAtlas = fontAtlas;
        // 字体按缩放比动态重建（见 EnsureFonts）：100% 用 Axis 20 号，与原生一致且不会发糊。
    }

    /// <summary>
    /// 当前 UI 缩放比。<c>config.UiScale</c> 有值时以它为准（手动校准）。
    /// 否则用「节点的屏幕坐标 ÷ 节点本地坐标」反推：原生 addon 的 <c>GetWidth/GetHeight</c> 是**未缩放**的
    /// 本地尺寸，而 <c>ScreenX/ScreenY</c> 已经乘过游戏 UI 缩放，两者相除就是当前这一档的比例。
    /// 实测 140% 档下节点 20 本地 X=23、屏幕 X=1300+23×1.4=1332.2，比值 1.4。
    /// </summary>
    private float ResolveScale(AtkUnitBase* unit, AtkComponentList* component)
    {
        if (config.UiScale > 0f) return config.UiScale;

        var owner = (AtkResNode*)component->OwnerNode;
        var ratio = owner == null ? 0f : ScreenRatio(unit, owner);
        if (ratio <= 0.05f) ratio = unit->Scale > 0.05f ? unit->Scale : 1f;

        return Math.Clamp(ratio, 0.5f, 2.5f);
    }

    /// <summary>
    /// 单个节点的「屏幕像素 ÷ 本地像素」。本地偏移太小时除不出有效值，返回 0 让调用方换 X/Y 或退回 1。
    /// </summary>
    private static float ScreenRatio(AtkUnitBase* unit, AtkResNode* node)
    {
        var dx = node->ScreenX - unit->X;
        if (MathF.Abs(node->X) > 4f && MathF.Abs(dx) > 4f) return dx / node->X;

        var dy = node->ScreenY - unit->Y;
        if (MathF.Abs(node->Y) > 4f && MathF.Abs(dy) > 4f) return dy / node->Y;

        return 0f;
    }

    /// <summary>
    /// 按当前缩放重建字体：默认字体与 Axis 字体都建在与缩放匹配的像素字号上，
    /// 这样 140% / 80% 下文字和行高一起变大变小，也不会靠插值拉伸导致发糊。
    /// 基线字号取首帧 <c>ImGui.GetFontSize()</c>（卫月默认字号，实测 19px），
    /// **不要**再除以 GlobalScale——那会把基线从 19 算成 16.5，文字反而变小。
    /// 再乘 <see cref="FontScale"/> 收一点：按基线画出来比原生文字略大。
    /// </summary>
    private void EnsureFonts(AtkUnitBase* unit)
    {
        if (baseFontPx <= 0f)
        {
            baseFontPx = ImGui.GetFontSize();
            if (baseFontPx <= 0f) baseFontPx = 17f;
        }

        // 字号的半像素粒度：缩放变化小于 0.5px 时不重建，避免每帧重建字体。
        var target = MathF.Round(baseFontPx * FontScale * uiScale * 2f) / 2f;
        if (defaultFont != null && MathF.Abs(target - builtFontPx) < 0.26f) return;

        try
        {
            defaultFont?.Dispose();
            defaultFont = fontAtlas.NewDelegateFontHandle(e => e.OnPreBuild(
                tk => tk.AddDalamudDefaultFont(target, null)));
        }
        catch (Exception ex)
        {
            // 建字体失败就退回卫月默认字体（文字不随缩放变大，但界面仍然可用）。
            defaultFont = null;
            builtFontPx = -1f;
            Services.Log.Error(ex, "[DCGroup] 按缩放构建默认字体失败，退回卫月默认字体");
            return;
        }

        var gameTarget = BaseGameFontSize * uiScale;
        try
        {
            gameFont?.Dispose();
            gameFont = fontAtlas.NewGameFontHandle(new GameFontStyle(GameFontFamily.Axis, gameTarget));
        }
        catch (Exception ex)
        {
            // Axis 只支持固定几档字号，越界时退回 100% 的字号，保证不因缩放把功能弄崩。
            gameFont?.Dispose();
            gameFont = fontAtlas.NewGameFontHandle(new GameFontStyle(GameFontFamily.Axis, BaseGameFontSize));
            Services.Log.Debug(ex, $"[DCGroup] Axis {gameTarget:0} 号字体不可用，退回 {BaseGameFontSize}");
        }

        builtFontPx = target;
        Services.Log.Debug($"[DCGroup] 界面缩放 uiScale={uiScale:0.00} 字体={target:0.0}px");
    }

    /// <summary>缩放诊断：每次开窗写一份，缩放异常时用户可以直接把这个文件发回来。</summary>
    private void WriteScaleProbe(AtkUnitBase* unit)
    {
        try
        {
            var root = unit->RootNode;
            var label = FindNodeById(unit, 19);
            var lobby = AgentWorldTravel.Instance();
            var lines = new[]
            {
                $"time        = {DateTime.Now:yyyy-MM-dd HH:mm:ss}",
                $"root        = {(root == null ? "null" : $"{root->GetWidth():0.#}x{root->GetHeight():0.#}")}（本地尺寸，不随 UI 缩放变化）",
                $"label19     = {(label == null ? "null" : $"{label->GetWidth():0.#}x{label->GetHeight():0.#} @ local {label->X:0.#},{label->Y:0.#} screen {label->ScreenX:0.#},{label->ScreenY:0.#}")}",
                $"listRect    = {cachedSize.X:0.#}x{cachedSize.Y:0.#} @ {cachedMin.X:0.#},{cachedMin.Y:0.#}",
                $"uiScale     = {uiScale:0.000}（{(config.UiScale > 0f ? "配置写死" : "按「屏幕坐标 ÷ 本地坐标」反推")}）",
                $"addonScale  = {(unit == null ? 0f : unit->Scale):0.000}，HUDScaleIndex={(unit == null ? 0 : unit->HUDScaleTableIndex)}",
                $"node20      = {(root == null ? "null" : $"local {cachedMin.X:0.#} screen ok")}",
                $"globalScale = {ImGuiHelpers.GlobalScale:0.000}",
                $"defaultFont = {ImGui.GetFontSize():0.0}px，基线 {baseFontPx:0.0}px，目标 {builtFontPx:0.0}px",
                $"gameFont    = {(gameFont != null && gameFont.Available ? "可用" : "不可用")}，UseGameFont={config.UseGameFont}",
                $"icons       = 定位针 {(pinIconReady ? "原生" : "矢量")}，房子 {(homeIconReady ? "原生" : "矢量")}",
                $"window      = {ImGui.GetIO().DisplaySize.X:0}x{ImGui.GetIO().DisplaySize.Y:0}",
                $"agentHome   = {(lobby == null || lobby->HomeWorldId == null ? 0 : *lobby->HomeWorldId)}",
            };
            File.WriteAllLines(Path.Combine(
                Path.GetDirectoryName(AddonDump.FilePath) ?? ".",
                "DCGroup-scale.txt"), lines);
        }
        catch (Exception ex)
        {
            Services.Log.Debug(ex, "[DCGroup] 缩放诊断写入失败");
        }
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
        appliedSignature = string.Empty;

        // 重新打开窗口时玩家可能已经改过游戏 UI 缩放，缩放比要重解。
        scaleResolvedFor = 0;

        // 图标贴图属于这一份 addon 的 ULD，窗口重建后旧指针不能再用。
        iconResolved = false;
        pinIconReady = false;
        homeIconReady = false;
        pinTex = default;
        homeTex = default;

        ApplyInitialSelection();
    }

    /// <summary>
    /// 默认选中规则：每次打开窗口都把选择条指到「当前所在世界所属的大区」，
    /// 而不是沿用上次的手动选择——避免换服后一打开还停在旧大区上。
    /// </summary>
    private void ApplyInitialSelection()
    {
        config.SelectionInitialized = true;

        var currentWorld = Services.PlayerState.CurrentWorld.RowId;
        if (WorldData.FindGroupByWorld(currentWorld) is not { } group) return;
        if (config.SelectedDataCenter == group.DataCenterId) return;

        config.SelectedDataCenter = group.DataCenterId;
        appliedSignature = string.Empty;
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

        // 缩放比每个窗口只解一次（同一个窗口开着时不会中途改 UI 缩放）。
        // 必须在 MeasureList 之前解：列表尺寸要用它把本地尺寸换算成屏幕像素。
        // 首帧节点还没排版（ScreenX/Y 全 0）时解不出有效比值，先留到下一帧再解。
        if (scaleResolvedFor != (nint)unit)
        {
            var owner = (AtkResNode*)list->OwnerNode;
            if (owner != null && (owner->ScreenX != 0 || owner->ScreenY != 0))
            {
                uiScale = ResolveScale(unit, list);
                scaleResolvedFor = (nint)unit;
            }
        }

        var (min, size) = MeasureList(unit, list);
        if (size.X < 8 || size.Y < 8) return;

        EnsureFonts(unit);
        ResolveNativeIcons(unit);

        // 确认框（SelectYesno）是模态的：只要开着，标题条与所有服务器行都不再响应点击，
        // 否则会出现“确认框还在、背景条目却能点”的情况。
        modalOpen = ConfirmationOpen();
        if (modalOpen) menuOpen = false;

        // 字体已按缩放建好（Axis 20 × 缩放），选哪套只影响字形，不影响大小。
        IFontHandle? chosenFont = config.UseGameFont && gameFont != null && gameFont.Available
            ? gameFont
            : defaultFont;
        var fontScope = chosenFont != null && chosenFont.Available ? chosenFont.Push() : null;
        try
        {
            if (config.NativeList && config.FilterNativeList)
            {
                // 实验分支：原生列表保持原样，只把不属于当前分组的行置灰。
                // 国服客户端上写列表内存会崩，所以默认不走这里（两个开关都默认关）。
                try
                {
                    ApplyDisabledFilter(unit);
                }
                catch (Exception ex)
                {
                    Services.Log.Error(ex, "[DCGroup] 原生列表标记失败");
                }

                var anchor = HeaderAnchorForNativeList(unit, min);
                DrawDataCenterSelector(anchor);
                DrawDataCenterMenu();
            }
            else
            {
                // 稳定分支：隐藏原生列表，按当前分组自绘同样条数的行，点击走已验证的回调下标。
                HideNativeList(list);
                DrawDataCenterSelector(min);
                var unitScale = uiScale;
                var rowsMin = new Vector2(min.X, headerMin.Y + headerSize.Y + 2 * unitScale);
                DrawWorldRows(rowsMin, min + size);
                DrawDataCenterMenu();
            }

            DrawReturnButton(unit);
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
            WriteScaleProbe(unit);
        }
    }

    /// <summary>
    /// 取列表可视区几何。节点 <c>ScreenX/ScreenY</c> 已是屏幕像素，可直接用；
    /// 但 <c>GetWidth/GetHeight</c> 是**未缩放**的本地尺寸（实测 100% 与 140% 都是 210×340），
    /// 必须乘 <see cref="uiScale"/> 才能和屏幕坐标对齐。
    /// 隐藏状态下 <c>ListWidth/ListHeight/ItemHeight</c> 全是废值（国服实测 0x0 / 1x1），
    /// 所以尺寸只认节点自身的 <c>GetWidth/GetHeight</c>，行高由插件按缩放自己算。
    /// </summary>
    private (Vector2 Min, Vector2 Size) MeasureList(AtkUnitBase* unit, AtkComponentList* component)
    {
        var owner = (AtkResNode*)component->OwnerNode;
        var root = unit->RootNode;

        var hasScreen = owner->ScreenX != 0 || owner->ScreenY != 0;
        var absX = hasScreen ? owner->ScreenX : unit->X + (owner->ScreenX - root->ScreenX);
        var absY = hasScreen ? owner->ScreenY : unit->Y + (owner->ScreenY - root->ScreenY);

        cachedMin = new Vector2(absX, absY);
        cachedSize = new Vector2(owner->GetWidth(), owner->GetHeight()) * uiScale;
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

    /// <summary>切换列表模式后重置缓存，让下一帧重新套用。</summary>
    internal void Reload()
    {
        appliedSignature = string.Empty;
        RestoreNativeList();
    }

    /// <summary>
    /// 原生列表模式下的标题条锚点：贴着「服务器列表」文字标签（节点 19）的右边缘，
    /// 高度与标签行对齐。这样既不盖标签，也不压列表第一行。
    /// </summary>
    private Vector2 HeaderAnchorForNativeList(AtkUnitBase* unit, Vector2 listMin)
    {
        var label = FindNodeById(unit, 19);
        if (label == null || label->GetWidth() < 8f)
            return new Vector2(listMin.X + 210f * uiScale, listMin.Y - 26f * uiScale);

        return new Vector2(label->ScreenX + label->GetWidth() + 16f * uiScale, label->ScreenY - 2f * uiScale);
    }

    /// <summary>
    /// 大区选择条：<c>◀ 陆行鸟 ▶</c>，点两端的箭头切换大区，点中间展开完整菜单。
    /// 交互按游戏右键菜单做（悬停高亮、点选生效、ESC 关闭）。
    /// </summary>
    private void DrawDataCenterSelector(Vector2 anchorMin)
    {
        var unit = uiScale;
        headerSize = new Vector2(ClampComboWidth(BaseComboWidth + config.ComboWidthOffset) * unit, 24 * unit);
        headerMin = new Vector2(
            anchorMin.X + config.ComboOffsetX * unit,
            anchorMin.Y + config.ComboOffsetY * unit);

        var arrowW = 18 * unit;
        var midW = Math.Max(headerSize.X - arrowW * 2, 24 * unit);

        ImGui.SetNextWindowPos(headerMin);
        ImGui.SetNextWindowSize(headerSize);

        ImGui.PushStyleVar(ImGuiStyleVar.WindowMinSize, new Vector2(1, 1));
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(0, 0));
        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(0, 0));

        if (ImGui.Begin("###DCGroupHeader", OverlayFlags))
        {
            var hovered = ImGui.IsMouseHoveringRect(headerMin, headerMin + headerSize);

            ImGui.SetCursorScreenPos(headerMin);
            var prev = ImGui.InvisibleButton("##prev", new Vector2(arrowW, headerSize.Y));

            ImGui.SetCursorScreenPos(new Vector2(headerMin.X + headerSize.X - arrowW, headerMin.Y));
            var next = ImGui.InvisibleButton("##next", new Vector2(arrowW, headerSize.Y));

            ImGui.SetCursorScreenPos(new Vector2(headerMin.X + arrowW, headerMin.Y));
            var clicked = ImGui.InvisibleButton("##label", new Vector2(midW, headerSize.Y));

            var draw = ImGui.GetWindowDrawList();
            draw.AddRectFilled(headerMin, headerMin + headerSize,
                ImGui.ColorConvertFloat4ToU32(hovered || menuOpen ? BarFillHover : BarFill));
            draw.AddRect(headerMin, headerMin + headerSize, ImGui.ColorConvertFloat4ToU32(RowBorder));

            var label = CurrentDataCenterName();
            var textSize = ImGui.CalcTextSize(label);
            // 大区名在两个箭头之间水平居中；服务器行仍与左侧文字列对齐，两者互不影响。
            draw.AddText(new Vector2(headerMin.X + arrowW + (midW - textSize.X) * 0.5f,
                    headerMin.Y + (headerSize.Y - textSize.Y) * 0.5f),
                ImGui.ColorConvertFloat4ToU32(RowText), label);

            var cy = headerMin.Y + headerSize.Y * 0.5f;
            var leftCx = headerMin.X + arrowW * 0.5f;
            var rightCx = headerMin.X + headerSize.X - arrowW * 0.5f;
            var color = ImGui.ColorConvertFloat4ToU32(RowText);
            draw.AddTriangleFilled(new Vector2(leftCx + 3 * unit, cy - 5 * unit),
                new Vector2(leftCx + 3 * unit, cy + 5 * unit), new Vector2(leftCx - 4 * unit, cy), color);
            draw.AddTriangleFilled(new Vector2(rightCx - 3 * unit, cy - 5 * unit),
                new Vector2(rightCx - 3 * unit, cy + 5 * unit), new Vector2(rightCx + 4 * unit, cy), color);

            if (!modalOpen)
            {
                if (prev) CycleDataCenter(-1);
                else if (next) CycleDataCenter(1);
                else if (clicked) menuOpen = !menuOpen;
            }
        }

        ImGui.End();
        ImGui.PopStyleVar(3);
    }

    /// <summary>按顺序切换大区：全部 → 莫古力 → 陆行鸟 → 猫小胖 → 豆豆柴 → 全部。</summary>
    private void CycleDataCenter(int direction)
    {
        var ids = new List<uint> { 0 };
        ids.AddRange(WorldData.Groups.Select(g => g.DataCenterId));

        var index = ids.IndexOf(config.SelectedDataCenter);
        if (index < 0) index = 0;

        index = (index + direction + ids.Count) % ids.Count;
        SelectDataCenter(ids[index]);
        appliedSignature = string.Empty;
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

        var unit = uiScale;
        var itemHeight = 24 * unit;
        var labels = new List<string> { "全部" };
        labels.AddRange(WorldData.Groups.Select(g => g.Name));

        var menuMin = new Vector2(headerMin.X, headerMin.Y + headerSize.Y + 2 * unit);
        // 菜单宽度与选择条完全一致（不再放大到 150），视觉上像被选择条拉出来的。
        var menuSize = new Vector2(headerSize.X, labels.Count * itemHeight + 4 * unit);
        var menuMax = menuMin + menuSize;

        var draw = ImGui.GetForegroundDrawList();
        draw.AddRectFilled(menuMin, menuMax, ImGui.ColorConvertFloat4ToU32(MenuFill));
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
                draw.AddRectFilled(itemMin, itemMax, ImGui.ColorConvertFloat4ToU32(MenuItemHover));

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
            menuOpen = false;
            return;
        }

        // 点菜单外（且不是标题条）就关闭。
        var inHeader = mouse.X >= headerMin.X && mouse.X <= headerMin.X + headerSize.X &&
                       mouse.Y >= headerMin.Y && mouse.Y <= headerMin.Y + headerSize.Y;
        if (!inHeader) menuOpen = false;
    }

    /// <summary>原生确认框是否开着（它的存在本身就代表一次待确认的传送）。</summary>
    private static bool ConfirmationOpen()
    {
        var yesNo = (AtkUnitBase*)(nint)Services.GameGui.GetAddonByName("SelectYesno");
        return yesNo != null && yesNo->IsVisible;
    }

    private string CurrentDataCenterName() =>
        config.SelectedDataCenter == 0 ? "全部" : WorldData.FindGroup(config.SelectedDataCenter)?.Name ?? "全部";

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
        var unit = uiScale;
        var rowH = ClampRowHeight(BaseRowHeight + config.RowHeightOffset) * unit;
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
        draw.AddText(new Vector2(origin.X + TextInset(unit) - GroupHeaderShift(unit), origin.Y + 2 * unit),
            ImGui.ColorConvertFloat4ToU32(HeaderText), name);
    }

    /// <summary>「全部大区」模式下分组标题相对文字列再左移约一个汉字的位置。</summary>
    private static float GroupHeaderShift(float unit) => 14 * unit;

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
        var max = new Vector2(origin.X + width, origin.Y + rowH);
        var draw = ImGui.GetWindowDrawList();

        // 原生行没有独立边框，只有悬停/选中时整行提亮 + 每行底部一条极淡的分隔线。
        if (isCurrent) draw.AddRectFilled(min, max, ImGui.ColorConvertFloat4ToU32(RowFillCurrent));
        else if (hovered) draw.AddRectFilled(min, max, ImGui.ColorConvertFloat4ToU32(RowFillHover));
        else if (RowFill.W > 0f) draw.AddRectFilled(min, max, ImGui.ColorConvertFloat4ToU32(RowFill));

        var name = WorldData.GetName(worldId);
        var textSize = ImGui.CalcTextSize(name);
        // 与标题条同一个左边距，再右移半个汉字（<see cref="RowTextShift"/>），形成一条略内收的文字列。
        draw.AddText(new Vector2(min.X + TextInset(unit) + RowTextShift(), min.Y + (rowH - textSize.Y) * 0.5f),
            ImGui.ColorConvertFloat4ToU32(isCurrent ? RowTextDim : RowText), name);

        // 图标画在文字列左侧的槽位里，不占用文字列宽度，所以文字对齐不受影响。
        var isHome = worldId == HomeWorld();
        if (isCurrent) DrawPinIcon(draw, min, rowH, unit);
        else if (isHome) DrawHomeIcon(draw, min, rowH, unit);

        if (clicked && !isCurrent && !modalOpen)
        {
            menuOpen = false;
            ClickWorld(worldId);
        }
    }

    /// <summary>
    /// 「返回」按钮：放在「服务器信息 · 原始服务器」名称右侧。
    /// 已经在原始服务器时整颗不画；点了就走与列表行相同的原生回调链路回到 home 服。
    /// </summary>
    private void DrawReturnButton(AtkUnitBase* unit)
    {
        var home = HomeWorld();
        if (home == 0) return;
        if (Services.PlayerState.CurrentWorld.RowId == home) return;

        var scale = uiScale;
        var size = new Vector2(56 * scale, 22 * scale);

        // 锚点：节点 13 是「原始服务器」名称那一行的文字条（右对齐显示 home 服名）。
        // 按钮放在名称左侧、与名称行垂直居中，这样不会压住名字、也不会飘到上一行。
        var nameBand = FindNodeById(unit, 13);
        Vector2 min;
        if (nameBand != null)
        {
            var nameWidth = ImGui.CalcTextSize(WorldData.GetName(home)).X;
            min = new Vector2(
                nameBand->ScreenX + nameBand->GetWidth() - nameWidth - 8 * scale - size.X,
                nameBand->ScreenY + (nameBand->GetHeight() - size.Y) * 0.5f);
        }
        else
        {
            var root = unit->RootNode;
            min = new Vector2(root->ScreenX + 160 * scale, root->ScreenY + 72 * scale);
        }

        // 已实测对准的基线位置；配置里的偏移是在这个基线上做微调，所以默认值就是 0 / 0。
        min += new Vector2(66f, -20f) * scale;
        min += new Vector2(config.ReturnOffsetX, config.ReturnOffsetY) * scale;

        ImGui.SetNextWindowPos(min);
        ImGui.SetNextWindowSize(size);

        ImGui.PushStyleVar(ImGuiStyleVar.WindowMinSize, new Vector2(1, 1));
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(0, 0));

        if (ImGui.Begin("###DCGroupReturn", OverlayFlags))
        {
            var hovered = ImGui.IsMouseHoveringRect(min, min + size);
            var clicked = ImGui.InvisibleButton("##return", size);
            var draw = ImGui.GetWindowDrawList();

            draw.AddRectFilled(min, min + size, ImGui.ColorConvertFloat4ToU32(hovered ? BarFillHover : BarFill));
            draw.AddRect(min, min + size, ImGui.ColorConvertFloat4ToU32(RowBorder));

            var label = "返回";
            var textSize = ImGui.CalcTextSize(label);
            draw.AddText(new Vector2(min.X + (size.X - textSize.X) * 0.5f, min.Y + (size.Y - textSize.Y) * 0.5f),
                ImGui.ColorConvertFloat4ToU32(RowText), label);

            if (clicked && !modalOpen) SelectWorld(WorldData.GetName(home));
        }

        ImGui.End();
        ImGui.PopStyleVar(2);
    }

    /// <summary>原始服务器（角色创建时所在服）。原生窗口把它标成房子图标。</summary>
    private static uint HomeWorld()
    {
        var agent = AgentWorldTravel.Instance();
        if (agent == null || agent->HomeWorldId == null) return 0;
        return *agent->HomeWorldId;
    }

    /// <summary>
    /// 图标中心点：文字列左侧的槽位（不占文字宽度，所以文字对齐不受影响）。
    /// </summary>
    private static Vector2 IconCenter(Vector2 rowMin, float rowH, float unit) =>
        new(rowMin.X + TextInset(unit) + RowTextShift() - 9 * unit, rowMin.Y + rowH * 0.5f);

    /// <summary>
    /// 原生图标只解一次：从 addon 自己的 image 节点 10（定位针）/ 15（房子）取出贴图。
    /// 配置里关掉时直接走矢量；取不到也退回矢量，所以这里失败不影响功能。
    /// </summary>
    private void ResolveNativeIcons(AtkUnitBase* unit)
    {
        if (iconResolved) return;
        iconResolved = true;

        // 不管开不开原生图标都写一份贴图探针：UV 取错时只能靠它对照 ULD 里的真实坐标。
        WriteIconProbe(unit);

        if (!Plugin.Config.UseNativeIcons)
        {
            pinIconReady = false;
            homeIconReady = false;
            Services.Log.Information("[DCGroup] 原生图标已关闭，使用矢量图标（设置里可开启实验项）。");
            return;
        }

        pinIconReady = TryGetNodeImage(unit, 10, out pinTex, out pinUv0, out pinUv1);
        homeIconReady = TryGetNodeImage(unit, 15, out homeTex, out homeUv0, out homeUv1);
        Services.Log.Information(
            $"[DCGroup] 原生图标：定位针={(pinIconReady ? "已取到" : "取不到，用矢量代替")}，房子={(homeIconReady ? "已取到" : "取不到，用矢量代替")}");
    }

    /// <summary>
    /// 把所有 image 节点的贴图信息写到 <c>%APPDATA%\XIVLauncherCN\DCGroup-icons.txt</c>：
    /// 节点 id、尺寸、part 序号、part 的 U/V/W/H、资产 id、贴图实际宽高，以及按当前算法算出的 UV。
    /// 坐标对不上时直接改这里的数字即可推出正确 UV，不用反复试。
    /// </summary>
    private static void WriteIconProbe(AtkUnitBase* unit)
    {
        try
        {
            var manager = &unit->UldManager;
            var sb = new StringBuilder();
            sb.AppendLine($"addon=WorldTravelSelect scale={unit->Scale:0.###} nodes={manager->NodeListCount}");
            sb.AppendLine("id  size  partId/partCount  part(U,V,W,H)  asset  texWxH  uv0  uv1");

            for (var i = 0; i < manager->NodeListCount; i++)
            {
                var node = manager->NodeList[i];
                if (node == null || node->Type != NodeType.Image) continue;

                var image = (AtkImageNode*)node;
                var parts = image->PartsList;
                var size = $"{node->Width:0}x{node->Height:0}";

                if (parts == null || parts->Parts == null)
                {
                    sb.AppendLine($"{node->NodeId,-4}{size,-7}parts=null");
                    continue;
                }

                var partId = image->PartId;
                if (partId >= parts->PartCount)
                {
                    sb.AppendLine($"{node->NodeId,-4}{size,-7}partId={partId} 越界({parts->PartCount})");
                    continue;
                }

                var part = parts->Parts[partId];
                var asset = part.UldAsset;
                var assetId = asset == null ? 0u : asset->Id;
                var kernel = asset == null ? null : asset->AtkTexture.GetKernelTexture();
                var texW = kernel == null ? 0f : kernel->ActualWidth;
                var texH = kernel == null ? 0f : kernel->ActualHeight;

                var uv0 = texW > 0f && texH > 0f
                    ? new Vector2(part.U / texW, part.V / texH)
                    : Vector2.Zero;
                var uv1 = texW > 0f && texH > 0f
                    ? new Vector2((part.U + part.Width) / texW, (part.V + part.Height) / texH)
                    : Vector2.One;

                sb.AppendLine(
                    $"{node->NodeId,-4}{size,-7}{partId}/{parts->PartCount,-4} " +
                    $"({part.U},{part.V},{part.Width},{part.Height})  {assetId}  {texW:0}x{texH:0}  " +
                    $"uv0=({uv0.X:0.####},{uv0.Y:0.####}) uv1=({uv1.X:0.####},{uv1.Y:0.####})");

                // 同一张贴图里常排着整排图标：把该 parts 表里的每一项都列出来，
                // 这样即使 PartId 指错了，也能按坐标挑出真正的那一格。
                if (parts->PartCount <= 64)
                {
                    sb.Append("      parts:");
                    for (uint p = 0; p < parts->PartCount; p++)
                    {
                        var item = parts->Parts[p];
                        var tag = p == partId ? "*" : string.Empty;
                        sb.Append($" [{p}{tag}]{item.U},{item.V},{item.Width},{item.Height}");
                    }

                    sb.AppendLine();
                }
            }

            IconProbe.Write(sb.ToString());
        }
        catch (Exception ex)
        {
            Services.Log.Warning($"[DCGroup] 写图标探针失败：{ex.Message}");
        }
    }

    /// <summary>
    /// 从 image 节点取出「贴图 + UV」。UV 用 ULD part 的 U/V/W/H 除以贴图实际宽高得到，
    /// 因为一张 ULD 贴图里通常排着好几个图标，直接用 (0,0)-(1,1) 会画出整张图。
    /// </summary>
    private static bool TryGetNodeImage(AtkUnitBase* unit, uint nodeId, out ImTextureID texture,
        out Vector2 uv0, out Vector2 uv1)
    {
        texture = default;
        uv0 = Vector2.Zero;
        uv1 = Vector2.One;

        var node = FindNodeById(unit, nodeId);
        if (node == null || node->Type != NodeType.Image) return false;

        var image = (AtkImageNode*)node;
        var parts = image->PartsList;
        if (parts == null || parts->Parts == null || image->PartId >= parts->PartCount) return false;

        var part = parts->Parts[image->PartId];
        var asset = part.UldAsset;
        if (asset == null) return false;

        var kernel = asset->AtkTexture.GetKernelTexture();
        if (kernel == null || kernel->D3D11ShaderResourceView == null) return false;

        var width = (float)kernel->ActualWidth;
        var height = (float)kernel->ActualHeight;
        if (width <= 0f || height <= 0f) return false;

        texture = new ImTextureID(kernel->D3D11ShaderResourceView);
        uv0 = new Vector2(part.U / width, part.V / height);
        uv1 = new Vector2((part.U + part.Width) / width, (part.V + part.Height) / height);
        return true;
    }

    /// <summary>把原生贴图按正方框画到中心点上（正方形，避免按 ULD 里的非等比宽高拉变形）。</summary>
    private static void DrawNativeIcon(ImDrawListPtr draw, ImTextureID texture, Vector2 uv0, Vector2 uv1,
        Vector2 center, float unit)
    {
        var half = 10f * unit;
        draw.AddImage(texture, center - new Vector2(half, half), center + new Vector2(half, half),
            uv0, uv1, uint.MaxValue);
    }

    /// <summary>当前所在服：优先用原生定位针贴图，取不到时退回矢量水滴。</summary>
    private void DrawPinIcon(ImDrawListPtr draw, Vector2 rowMin, float rowH, float unit)
    {
        var center = IconCenter(rowMin, rowH, unit);
        if (pinIconReady)
        {
            DrawNativeIcon(draw, pinTex, pinUv0, pinUv1, center, unit);
            return;
        }

        var color = ImGui.ColorConvertFloat4ToU32(IconColor);
        var r = 3.6f * unit;

        // 水滴：上方圆 + 下方收尖。
        draw.AddCircleFilled(new Vector2(center.X, center.Y - 1.2f * unit), r, color, 14);
        draw.AddTriangleFilled(
            new Vector2(center.X - r * 0.72f, center.Y + 1.6f * unit),
            new Vector2(center.X + r * 0.72f, center.Y + 1.6f * unit),
            new Vector2(center.X, center.Y + 6f * unit), color);

        // 中心镂空不做挖空（背景透明、无法擦除），改用暗点模拟针孔。
        draw.AddCircleFilled(new Vector2(center.X, center.Y - 1.2f * unit), r * 0.42f,
            ImGui.ColorConvertFloat4ToU32(new Vector4(0.10f, 0.10f, 0.12f, 0.85f)), 10);
    }

    /// <summary>原始服务器：优先用原生房子贴图，取不到时退回矢量线稿。</summary>
    private void DrawHomeIcon(ImDrawListPtr draw, Vector2 rowMin, float rowH, float unit)
    {
        var center = IconCenter(rowMin, rowH, unit);
        if (homeIconReady)
        {
            DrawNativeIcon(draw, homeTex, homeUv0, homeUv1, center, unit);
            return;
        }

        var color = ImGui.ColorConvertFloat4ToU32(IconColor);
        var half = 5f * unit;
        var thickness = 1.4f * unit;

        var apex = new Vector2(center.X, center.Y - 5f * unit);
        var left = new Vector2(center.X - half, center.Y - 0.6f * unit);
        var right = new Vector2(center.X + half, center.Y - 0.6f * unit);
        draw.AddTriangle(apex, left, right, color, thickness);

        var bodyMin = new Vector2(center.X - half * 0.72f, center.Y - 0.6f * unit);
        var bodyMax = new Vector2(center.X + half * 0.72f, center.Y + 5f * unit);
        draw.PathLineTo(bodyMin);
        draw.PathLineTo(new Vector2(bodyMax.X, bodyMin.Y));
        draw.PathLineTo(bodyMax);
        draw.PathLineTo(new Vector2(bodyMin.X, bodyMax.Y));
        draw.PathStroke(color, ImDrawFlags.None, thickness);

        // 门：底部中间一个小竖口。
        draw.AddLine(new Vector2(center.X, bodyMax.Y - 3f * unit),
            new Vector2(center.X, bodyMax.Y), color, thickness);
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
            Services.Log.Information($"[DCGroup] 已选中 {pendingName}，等待原生确认框");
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
        Services.Log.Warning($"[DCGroup] 传送目标校验失败：agent 目标为 '{destination}'，期望 '{pendingName}'，请执行 /xllog 查看或反馈");
        pendingWorld = 0;
    }

    private void SelectDataCenter(uint dataCenterId)
    {
        config.SelectedDataCenter = dataCenterId;
        config.SelectionInitialized = true;
        config.Save();
    }

    /// <summary>
    /// 原生列表筛选（置灰式）：列表本身一行不改——条数、顺序、行高、点击全归游戏，
    /// 只对不属于当前分组的行调 <c>SetItemDisabledState</c> 置灰，点不动也就传不过去。
    /// </summary>
    /// <remarks>
    /// 为什么不用 <c>SetItemCount</c> 真删条目：实测它只改 <c>ListLength</c>（28→7），
    /// 渲染仍走控件自己的条目数组，且会把 <c>ItemHeight</c> 弄成 1，整页行全部塌陷；
    /// 同时原生点击按下标取服，删条目后点击会落到别的服。置灰是唯一不破坏原生状态的做法。
    /// </remarks>
    private void ApplyDisabledFilter(AtkUnitBase* unit)
    {
        if (!config.FilterNativeList) return;

        var node = FindNodeById(unit, 20);
        var component = node == null ? null : ((AtkComponentNode*)node)->Component;
        if (component == null || component->GetComponentType() != ComponentType.TreeList) return;
        if (!node->IsVisible()) return;

        var list = unit->GetComponentListById(20);
        if (list == null || list->ListLength <= 0) return;

        var tree = (AtkComponentTreeList*)component;

        // 列表正在重建时任何写入都可能落到还没创建的渲染器上 → 直接跳过，下一帧再来。
        if (tree->IsUpdatePending || list->IsUpdatePending) return;

        var entries = WorldTranslate.ReadAll();
        if (!WorldTranslate.TryGetWorldRange(entries, 28, out var start, out var last)) return;

        var group = WorldData.FindGroup(config.SelectedDataCenter);
        var rows = Math.Min(last - start + 1, list->ListLength);
        if (rows <= 0) return;

        // 虚拟化列表只为可见行建渲染器，超出这个范围的行碰一下就崩，所以只处理可见窗口内的行。
        var first = Math.Max(list->FirstVisibleItemIndex, 0);
        var visible = Math.Max((int)list->NumVisibleRows, 1);
        var lastVisible = Math.Min(first + visible, rows);

        var signature = $"{(group == null ? 0 : group.DataCenterId)}|{rows}|{first}";
        var force = signature != appliedSignature;
        appliedSignature = signature;

        for (var i = first; i < lastVisible; i++)
        {
            var name = entries[start + i];
            var worldId = name.Length > 0 && WorldData.TryGetId(name, out var id) ? id : 0;
            var disabled = group != null && worldId != 0 && !group.WorldIds.Contains(worldId);

            if (!force && tree->GetItemDisabledState(i) == disabled) continue;
            tree->SetItemDisabledState(i, disabled);
        }
    }

    /// <summary>按服务器名发原生点击回调（下标由数组布局换算，已实测可用）。</summary>
    private void SelectWorld(string worldName)
    {
        var unit = (AtkUnitBase*)(nint)Services.GameGui.GetAddonByName(AddonName);
        if (unit == null || !unit->IsVisible)
        {
            Services.Log.Warning("[DCGroup] 跨界传送窗口已关闭，无法发起传送");
            return;
        }

        var entries = WorldTranslate.ReadAll();
        var list = unit->GetComponentListById(20);
        var listLength = list != null ? (int)list->ListLength : 0;

        if (!WorldTranslate.TryGetSelectIndex(entries, worldName, listLength, out var selectIndex))
        {
            Services.Log.Warning($"[DCGroup] 原生列表里找不到 {worldName}，请执行 /dcgroup dump");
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