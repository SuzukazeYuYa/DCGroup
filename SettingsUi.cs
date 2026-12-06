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

        ImGui.TextUnformatted("启用功能（两个可以只开一个）");
        var worldTravel = config.EnableWorldTravel;
        if (ImGui.Checkbox("游戏内跨大区（跨界传送窗口）", ref worldTravel))
        {
            config.EnableWorldTravel = worldTravel;
            changed = true;
        }

        var charaSelect = config.EnableCharaSelect;
        if (ImGui.Checkbox("角色列表（选择服务器窗口）", ref charaSelect))
        {
            config.EnableCharaSelect = charaSelect;
            changed = true;
        }

        ImGui.Separator();

        // 属性不能直接 ref，先取到局部变量，改完再写回。
        var rowHeight = config.RowHeight;
        ImGui.SetNextItemWidth(180);
        if (ImGui.SliderFloat("行高", ref rowHeight, 18f, 32f, "%.0f"))
        {
            config.RowHeight = rowHeight;
            changed = true;
        }

        var comboWidth = config.ComboWidth;
        ImGui.SetNextItemWidth(180);
        if (ImGui.SliderFloat("大区选择条宽度", ref comboWidth, 80f, 210f, "%.0f"))
        {
            config.ComboWidth = comboWidth;
            changed = true;
        }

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
            config.RowHeight = 24f;
            config.ComboWidth = 120f;
            config.UiScale = 0f;
            config.UseGameFont = false;
            config.ReturnOffsetX = 0f;
            config.ReturnOffsetY = 0f;
            config.EnableWorldTravel = true;
            config.EnableCharaSelect = true;
            changed = true;
        }

        if (changed) config.Save();

        ImGui.End();
    }
}