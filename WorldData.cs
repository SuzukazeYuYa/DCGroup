using Lumina.Excel.Sheets;

namespace DCGroup;

/// <summary>一个大区及其下属服务器，顺序与分组表一致。</summary>
internal sealed record DataCenterGroup(uint DataCenterId, string Name, IReadOnlyList<uint> WorldIds);

/// <summary>
/// 服务器分组数据源。
/// 国服已合并大区，<c>World.DataCenter</c> 全部指向同一个大区，无法再靠表分组，
/// 因此分组固定维护在 <see cref="GroupTable"/> 中（与客户端界面实际可传送的服务器对应）。
/// </summary>
internal static class WorldData
{
    /// <summary>国服四大区及其服务器，顺序即下拉菜单显示顺序。</summary>
    private static readonly (string Name, string[] Worlds)[] GroupTable =
    [
        ("陆行鸟", ["拉诺西亚", "幻影群岛", "神意之地", "萌芽池", "红玉海", "宇宙和音", "沃仙曦染", "晨曦王座"]),
        ("莫古力", ["潮风亭", "神拳痕", "白银乡", "白金幻象", "旅人栈桥", "拂晓之间", "龙巢神殿", "梦羽宝境"]),
        ("猫小胖", ["紫水栈桥", "延夏", "静语庄园", "摩杜纳", "海猫茶屋", "柔风海湾", "琥珀原"]),
        ("豆豆柴", ["水晶塔", "银泪湖", "太阳海岸", "伊修加德", "红茶川"]),
    ];

    private static readonly Dictionary<uint, string> NameById = [];
    private static readonly Dictionary<string, uint> IdByName = [];
    private static List<DataCenterGroup>? groups;

    /// <summary>全部大区分组。</summary>
    internal static IReadOnlyList<DataCenterGroup> Groups => groups ??= Build();

    internal static string GetName(uint worldId) => NameById.GetValueOrDefault(worldId, worldId.ToString());

    /// <summary>按服务器名反查世界 ID；名称必须完全一致。</summary>
    internal static bool TryGetId(string name, out uint worldId) => IdByName.TryGetValue(name.Trim(), out worldId);

    internal static DataCenterGroup? FindGroup(uint dataCenterId) => Groups.FirstOrDefault(x => x.DataCenterId == dataCenterId);

    /// <summary>按服务器 ID 反查它所属的大区分组。</summary>
    internal static DataCenterGroup? FindGroupByWorld(uint worldId) =>
        worldId == 0 ? null : Groups.FirstOrDefault(x => x.WorldIds.Contains(worldId));

    private static List<DataCenterGroup> Build()
    {
        foreach (var world in Services.Data.Excel.GetSheet<World>())
        {
            var name = world.Name.ToString();
            if (string.IsNullOrWhiteSpace(name)) continue;
            NameById[world.RowId] = name;
            IdByName.TryAdd(name, world.RowId);
        }

        var result = new List<DataCenterGroup>(GroupTable.Length);
        for (var i = 0; i < GroupTable.Length; i++)
        {
            var (name, worldNames) = GroupTable[i];
            var ids = new List<uint>(worldNames.Length);
            foreach (var worldName in worldNames)
            {
                if (IdByName.TryGetValue(worldName, out var id)) ids.Add(id);
                else Services.Log.Warning($"[DCGroup] 分组表里的服务器「{worldName}」在 World 表中不存在");
            }

            result.Add(new DataCenterGroup((uint)(i + 1), name, ids));
        }

        Services.Log.Information($"[DCGroup] 分组完成：{string.Join("，", result.Select(x => $"{x.Name}({x.WorldIds.Count})"))}");
        return result;
    }
}