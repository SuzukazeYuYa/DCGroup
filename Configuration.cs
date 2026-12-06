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
    /// 实验开关：为 true 时停用「隐藏 + 自绘」，改成直接改写原生 <c>WorldTranslate</c> 数组，
    /// 让原生列表自己只显示该分组的服务器（验证数组到底是数据源还是渲染缓存）。
    /// </summary>
    public bool NativeFilterTest { get; set; }

    /// <summary>
    /// 原生 UI 坐标 → ImGui 坐标的换算系数。0 表示自动使用卫月 GlobalScale；
    /// 若不同 UI 缩放下有偏移，可用 <c>/dcgroup scale 1.4</c> 这类命令写死实测值。
    /// </summary>
    public float UiScale { get; set; }

    [JsonIgnore] private IDalamudPluginInterface PluginInterface { get; set; } = null!;

    public void Initialize(IDalamudPluginInterface pluginInterface) => PluginInterface = pluginInterface;

    public void Save() => PluginInterface.SavePluginConfig(this);
}