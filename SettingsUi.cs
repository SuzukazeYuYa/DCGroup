using System.Numerics;
using Dalamud.Bindings.ImGui;

namespace DCGroup;

/// <summary>
/// 插件设置窗口：卫月插件列表里的「设置」「打开」按钮，以及 <c>/dcgroup config</c> 都打开它。
/// 只暴露会影响表现、又不需要改代码的参数，改动即时写回配置。
/// </summary>
internal sealed class SettingsUi
{
    private readonly Configuration config;
    private bool open;

    internal SettingsUi(Configuration config) => this.config = config;

    /// <summary>切换窗口显示（外部按钮与命令都走这里）。</summary>
    internal void Toggle() => open = !open;

    internal void Draw()
    {
        if (!open) return;

        ImGui.SetNextWindowSize(new Vector2(340, 0), ImGuiCond.FirstUseEver);
        if (!ImGui.Begin("DCGroup 设置", ref open))
        {
            ImGui.End();
            return;
        }

        ImGui.TextWrapped("在原生「跨界传送」窗口里按大区筛选服务器；列表由插件按分组重绘，点击仍走游戏原生回调。");
        ImGui.Separator();

        var changed = false;

        // 属性不能直接 ref，先取到局部变量，改完再写回。
        // 这两个是「相对基准的微调」：0 就是原生观感（行高 24、条宽 120），不再让用户看到绝对值。
        var rowHeightOffset = config.RowHeightOffset;
        ImGui.SetNextItemWidth(180);
        if (ImGui.SliderFloat("行高", ref rowHeightOffset, -6f, 8f, "%.0f"))
        {
            config.RowHeightOffset = rowHeightOffset;
            changed = true;
        }

        if (ImGui.IsItemHovered())
            ImGui.SetTooltip($"相对基准 24 的微调，0 = 24（当前 {WorldTravelWindow.ClampRowHeight(WorldTravelWindow.BaseRowHeight + config.RowHeightOffset):0}）");

        var comboWidthOffset = config.ComboWidthOffset;
        ImGui.SetNextItemWidth(180);
        if (ImGui.SliderFloat("大区选择条宽度", ref comboWidthOffset, -40f, 90f, "%.0f"))
        {
            config.ComboWidthOffset = comboWidthOffset;
            changed = true;
        }

        if (ImGui.IsItemHovered())
            ImGui.SetTooltip($"相对基准 120 的微调，0 = 120（当前 {WorldTravelWindow.ClampComboWidth(WorldTravelWindow.BaseComboWidth + config.ComboWidthOffset):0}）");

        var uiScale = config.UiScale;
        ImGui.SetNextItemWidth(180);
        if (ImGui.SliderFloat("坐标换算系数（0=自动）", ref uiScale, 0f, 2f, "%.2f"))
        {
            config.UiScale = uiScale;
            changed = true;
        }

        var useGameFont = config.UseGameFont;
        if (ImGui.Checkbox("使用游戏字体（Axis）", ref useGameFont))
        {
            config.UseGameFont = useGameFont;
            changed = true;
        }

        var useNativeIcons = config.UseNativeIcons;
        if (ImGui.Checkbox("行内图标用原生贴图", ref useNativeIcons))
        {
            config.UseNativeIcons = useNativeIcons;
            changed = true;
        }

        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("关掉时用插件画的矢量图标。原生贴图的 UV 取自 addon 的 ULD part，\n取错会画成别的图案；贴图信息见 %APPDATA%\\XIVLauncherCN\\DCGroup-icons.txt");

        ImGui.Separator();
        ImGui.TextUnformatted("「返回」按钮微调");

        var offsetX = config.ReturnOffsetX;
        ImGui.SetNextItemWidth(180);
        if (ImGui.SliderFloat("水平偏移", ref offsetX, -60f, 60f, "%.0f"))
        {
            config.ReturnOffsetX = offsetX;
            changed = true;
        }

        var offsetY = config.ReturnOffsetY;
        ImGui.SetNextItemWidth(180);
        if (ImGui.SliderFloat("垂直偏移", ref offsetY, -40f, 40f, "%.0f"))
        {
            config.ReturnOffsetY = offsetY;
            changed = true;
        }

        ImGui.Separator();
        ImGui.TextUnformatted("实验性（写原生列表内存，可能崩游戏，默认关闭）");

        var native = config.NativeList && config.FilterNativeList;
        if (ImGui.Checkbox("原生列表置灰筛选", ref native))
        {
            config.NativeList = native;
            config.FilterNativeList = native;
            changed = true;
        }

        if (ImGui.Button("恢复默认外观"))
        {
            config.RowHeightOffset = 0f;
            config.ComboWidthOffset = 0f;
            config.UiScale = 0f;
            config.UseGameFont = false;
            config.UseNativeIcons = false;
            config.ReturnOffsetX = 0f;
            config.ReturnOffsetY = 0f;
            changed = true;
        }

        if (changed) config.Save();

        ImGui.End();
    }
}