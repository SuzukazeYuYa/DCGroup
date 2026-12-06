using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace DCGroup;

/// <summary>
/// 原生「跨界传送」窗口的数据源：<c>RaptureAtkModule.AtkArrayDataHolder.StringArrays[WorldTranslate]</c>。
/// </summary>
/// <remarks>
/// 原生 addon 从这个字符串数组取大区名与服务器名，数组下标与回调值一一对应。
/// 因此「点击某台服务器」可以完全走原生：
/// <c>addon-&gt;FireCallback(0, 下标)</c> 等价于玩家在该行点了一下，
/// 原生会自己调用 <c>AgentWorldTravel.SetupWorldTravelInfo</c> 并拉起 <c>SelectYesno</c> 确认框。
/// 这条路径不需要读列表条目、不需要隐藏/恢复任何节点，也不会传错服。
/// </remarks>
internal static unsafe class WorldTranslate
{
    /// <summary>数组扫描上限。国服合并大区后当前大区最多 8 台，这里留足余量。</summary>
    private const int MaxEntries = 64;

    /// <summary>读取整个 <c>WorldTranslate</c> 字符串数组，空位返回空串。</summary>
    internal static string[] ReadAll()
    {
        var entries = new string[MaxEntries];
        var array = GetArray();
        if (array == null) return entries;

        var strings = array->StringArray;
        if (strings == null) return entries;

        for (var i = 0; i < MaxEntries; i++)
            entries[i] = strings[i].ToString()?.Trim() ?? string.Empty;

        return entries;
    }

    /// <summary>
    /// 把服务器名换算成原生列表的回调值。
    /// </summary>
    /// <remarks>
    /// 国服实测布局：<c>[0]</c> 大区名、<c>[1]</c> 原始服务器、<c>[2]</c> 当前服务器，
    /// 之后才是服务器列表本体，长度等于原生列表的 <c>ListLength</c>。
    /// 服务器列表是数组的最后一段，所以用「最后一个非空下标 - 列表长度 + 1」反推它的起点，
    /// 不依赖大区数量（合并大区后这个数量不可靠）。
    /// addon 侧列表下标从 2 开始，故 <c>回调值 = 段内偏移 + 2</c>。
    /// </remarks>
    internal static bool TryGetSelectIndex(string[] entries, string worldName, int listLength, out int selectIndex)
    {
        selectIndex = 0;
        if (!TryGetWorldRange(entries, listLength, out var start, out var last)) return false;

        for (var i = start; i <= last; i++)
        {
            if (!string.Equals(entries[i], worldName, StringComparison.Ordinal)) continue;
            selectIndex = i - start + 2;
            return true;
        }

        return false;
    }

    private static StringArrayData* GetArray()
    {
        var module = RaptureAtkModule.Instance();
        if (module == null) return null;

        return module->AtkArrayDataHolder.StringArrays[(int)StringArrayType.WorldTranslate];
    }

    /// <summary>给原生窗口发「选中列表第 N 项」的回调，N 即 addon 侧的列表下标。</summary>
    internal static void FireSelect(AtkUnitBase* addon, int listIndex)
    {
        var values = stackalloc AtkValue[2];
        values[0].Type = AtkValueType.Int;
        values[0].Int = 0;
        values[1].Type = AtkValueType.Int;
        values[1].Int = listIndex;

        addon->FireCallback(2, values, true);
    }

    /// <summary>取消当前 <c>SelectYesno</c>（回调值 1 = 「否」），用于换下标重试前清掉旧弹窗。</summary>
    internal static void CancelYesNo()
    {
        var yesNo = (AtkUnitBase*)(nint)Services.GameGui.GetAddonByName("SelectYesno");
        if (yesNo == null || !yesNo->IsVisible) return;

        yesNo->FireCallbackInt(1);
        Services.Log.Information("[DCGroup] 已取消上一次的确认框");
    }

    /// <summary>
    /// 实验用：把服务器列表段改写成指定名字，其余槽位清空，用于验证原生列表是否以该数组为数据源。
    /// </summary>
    /// <returns>实际写入的槽位数；-1 表示取不到数组。</returns>
    internal static int ApplyWorldFilter(int startIndex, IReadOnlyList<string> worldNames, int lastIndex)
    {
        var array = GetArray();
        if (array == null) return -1;

        for (var i = startIndex; i <= lastIndex; i++)
        {
            var offset = i - startIndex;
            var value = offset < worldNames.Count ? worldNames[offset] : string.Empty;
            array->SetValueAndUpdate(i, value, false, false);
        }

        return lastIndex - startIndex + 1;
    }

    /// <summary>服务器列表段在数组里的 [起点, 最后一个非空下标]，取不到返回 false。</summary>
    internal static bool TryGetWorldRange(string[] entries, int listLength, out int start, out int last)
    {
        start = 0;
        last = -1;

        for (var i = 0; i < entries.Length; i++)
            if (entries[i].Length > 0) last = i;

        if (last < 0) return false;

        start = Math.Max(last + 1 - Math.Max(listLength, 1), 0);
        return true;
    }
}