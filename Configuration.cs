using System.Text.Json.Serialization;
using Dalamud.Configuration;
using Dalamud.Plugin;

namespace DCGroup;

public sealed class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 1;

    /// <summary>当前选中的大区（分组表下标 + 1），0 表示“全部大区”。</summary>
    public uint SelectedDataCenter { get; set; }

    /// <summary>是否已经做过初始大区选择（首次运行时自动选中自己所在大区）。</summary>
    public bool SelectionInitialized { get; set; }

    /// <summary>
    /// 列表行高的微调量（UI 单位）。基准值 24 已写进代码（<c>WorldTravelWindow.BaseRowHeight</c>），
    /// 这里默认 0 —— 也就是「不做微调，用原生观感」。
    /// </summary>
    public float RowHeightOffset { get; set; }

    /// <summary>
    /// 下拉菜单宽度的微调量（UI 单位）。基准值 120 已写进代码（<c>WorldTravelWindow.BaseComboWidth</c>），
    /// 这里默认 0。
    /// </summary>
    public float ComboWidthOffset { get; set; }

    /// <summary>下拉菜单水平微调（UI 单位）。</summary>
    public float ComboOffsetX { get; set; }

    /// <summary>下拉菜单垂直微调（UI 单位）。</summary>
    public float ComboOffsetY { get; set; }

    /// <summary>
    /// 原生 UI 坐标 → ImGui 坐标的换算系数。0 表示自动使用卫月 GlobalScale；
    /// 若不同 UI 缩放下有偏移，可用 <c>/dcgroup scale 1.4</c> 这类命令写死实测值。
    /// </summary>
    public float UiScale { get; set; }

    /// <summary>
    /// true = 列表交给原生 TreeList（只改写条目数与每行文字，外观/悬停/选中全归游戏）；
    /// false = 退回旧方案（隐藏原生列表、由插件自绘行）。
    /// </summary>
    /// <summary>
    /// true = 尝试在原生 TreeList 上做筛选（置灰）。实测该路径在国服客户端会崩
    /// （<c>SetItemDisabledState</c> 访问未创建的渲染器），因此默认关闭。
    /// </summary>
    public bool NativeList { get; set; }

    /// <summary>
    /// true = 在原生列表上把非本组行置灰（<c>SetItemDisabledState</c>）。
    /// 与 <see cref="NativeList"/> 一起构成实验开关，默认全关，插件不写任何列表内存。
    /// </summary>
    public bool FilterNativeList { get; set; }

    /// <summary>
    /// true = 用游戏字体（Axis）绘制；默认 false 用 ImGui 自带字体——
    /// 游戏字体句柄按像素设字号，在 ImGui 缩放 1.167 下会被放大采样，看起来发糊。
    /// </summary>
    public bool UseGameFont { get; set; }

    /// <summary>「返回」按钮的位置微调（UI 单位），挂在窗口左上角基准点上。</summary>
    public float ReturnOffsetX { get; set; }

    /// <summary>「返回」按钮的垂直微调（UI 单位）。</summary>
    public float ReturnOffsetY { get; set; }

    /// <summary>
    /// true = 服务器行左侧的「当前服 / 原始服」图标直接画 addon 自己的原生贴图（实验）；
    /// false = 用插件画的矢量图标。原生贴图的 UV 依赖 ULD 里的 part 坐标，取错就会画成
    /// 别的图案，因此默认关闭。
    /// </summary>
    public bool UseNativeIcons { get; set; }

    [JsonIgnore] private IDalamudPluginInterface PluginInterface { get; set; } = null!;

    public void Initialize(IDalamudPluginInterface pluginInterface) => PluginInterface = pluginInterface;

    public void Save() => PluginInterface.SavePluginConfig(this);
}