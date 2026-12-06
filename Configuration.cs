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

    /// <summary>列表行高（UI 单位）。原生列表隐藏后 ItemHeight 是废值，用实测值 24。</summary>
    public float RowHeight { get; set; } = 24f;

    /// <summary>下拉菜单宽度（UI 单位）。参考原生 World Visit 的窄条，约为列表宽度的 0.8。</summary>
    public float ComboWidth { get; set; } = 120f;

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

    /// <summary>总开关：游戏内「跨界传送」窗口（<c>WorldTravelSelect</c>）的大区筛选。</summary>
    public bool EnableWorldTravel { get; set; } = true;

    /// <summary>总开关：角色选择界面「选择服务器」窗口（<c>CharaSelectWorldServer</c>）的大区筛选。</summary>
    public bool EnableCharaSelect { get; set; } = true;

    [JsonIgnore] private IDalamudPluginInterface PluginInterface { get; set; } = null!;

    public void Initialize(IDalamudPluginInterface pluginInterface) => PluginInterface = pluginInterface;

    public void Save() => PluginInterface.SavePluginConfig(this);
}