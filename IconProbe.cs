using System.Text;

namespace DCGroup;

/// <summary>
/// 调试用：把 <c>WorldTravelSelect</c> 里每个 image 节点的贴图信息写到本地文件，
/// 路径 <c>%APPDATA%\XIVLauncherCN\DCGroup-icons.txt</c>（每次打开窗口覆盖写）。
/// 原生图标画错图案时，靠这里的 part 的 U/V/W/H 与贴图实际宽高对照，直接推出正确 UV。
/// </summary>
internal static class IconProbe
{
    /// <summary>图标探针文件路径。</summary>
    internal static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "XIVLauncherCN",
        "DCGroup-icons.txt");

    /// <summary>把整理好的文本落盘；失败只记日志，不影响界面。</summary>
    internal static void Write(string text)
    {
        try
        {
            File.WriteAllText(FilePath, text, Encoding.UTF8);
            Services.Log.Information($"[DCGroup] 已写出图标探针 {FilePath}");
        }
        catch (Exception ex)
        {
            Services.Log.Warning($"[DCGroup] 写图标探针失败：{ex.Message}");
        }
    }
}