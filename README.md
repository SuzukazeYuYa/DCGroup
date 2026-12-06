# DCGroup

在游戏原生「跨界传送」窗口（addon：`WorldTravelSelect`）上加一个大区选择条，把 28 台服务器按大区筛选后传送。

- 目标运行时：国服卫月（Dalamud 15 / API 15，.NET 10）
- 分组数据：`WorldData.GroupTable` 固定维护（国服已合并大区，`World` 表 `DataCenter` 全部指向同一行，取不到归属）
- 当前版本：0.9.10

## 分组（共 28 个服务器）

| 大区 | 服务器 |
| --- | --- |
| 莫古力（8） | 潮风亭、神拳痕、白银乡、白金幻象、旅人栈桥、拂晓之间、龙巢神殿、梦羽宝境 |
| 陆行鸟（8） | 拉诺西亚、幻影群岛、神意之地、萌芽池、红玉海、宇宙和音、沃仙曦染、晨曦王座 |
| 猫小胖（7） | 紫水栈桥、延夏、静语庄园、摩杜纳、海猫茶屋、柔风海湾、琥珀原 |
| 豆豆柴（5） | 水晶塔、银泪湖、太阳海岸、伊修加德、红茶川 |

改名单直接改 `WorldData.cs` 的 `GroupTable`（按 `World` 表的中文服务器名写）。

## 界面

- 列表左侧顶部是一条 `◀ 陆行鸟 ▶` 选择条：点两端箭头按 全部 → 莫古力 → 陆行鸟 → 猫小胖 → 豆豆柴 → 全部 循环切换，点中间展开完整菜单。
- 选择条大区名在两条箭头之间**水平居中**；下拉菜单宽度与选择条**严格等宽**、左缘对齐，展开时像从选择条下面拉出来的一块。
- 菜单项只有大区名（`全部` / `莫古力` / `陆行鸟` / `猫小胖` / `豆豆柴`），不带台数。
- 选择条与服务器行共用同一左边距（`TextInset = 箭头 18 + 8`），文字左缘对齐成一条竖线；「全部」模式下列表没有分组标题，行序按原生顺序。
- 行与底板全透明，直接透出游戏窗口自身背景；只有悬停（白 8%）与当前所在服（白 5%）有一层极淡提亮，无行分隔线。
- **状态图标**：当前所在世界的行在文字左侧空槽画一个**定位针**，原始服务器（home）的行画一个**房子**，暖金 `(0.85, 0.78, 0.55)`；图标画在空槽里，不影响文字对齐。
- **「返回」按钮**：出现在「原始服务器」名称条的右侧，点击直接把目标设成 home world 并走原生确认流程；角色就站在 home world 上时按钮不显示。
- 字体默认用 ImGui 自带字体；`/dcgroup font game` 可换回游戏 Axis 字体（在 ImGui 缩放 1.167 下会略糊，故不默认）。
- 确认框（`SelectYesno`）打开期间，插件侧所有点击（行、箭头、菜单、返回按钮）全部锁住，保证确认框独占。
- `/dcgroup config` 打开设置窗口：行高微调、选择条宽度微调、位置偏移、返回按钮偏移、缩放、字体、恢复默认（行高与条宽的滑杆只显示相对基线的微调，0 = 原生观感）。

## 实现方式

原生列表是**虚拟化** `AtkComponentTreeList`（节点 20），三条能"真删条目"的路都验证过，全不可行：

| 做法 | 结果 |
| --- | --- |
| 改写 `ItemLabels` / `ButtonTextNode` | 行节点随滚动复用，下一帧被游戏重新填充（串行、重复、跨大区残留） |
| `SetItemCount(8)` + `SetItemLabel` | 只改 `ListLength`（28→7），渲染仍读控件自己的条目数组，还把 `ItemHeight` 弄成 1、整页塌陷；且原生点击按下标取服 → 传错服 |
| `SetItemDisabledState` 置灰非本组行 | `AtkComponentTreeList` 只为可见行创建渲染器，越界下标解引用空指针 → `0xC0000005` 崩游戏；缩到可见窗口内依然崩 |

结论：**列表内存一律不写**。稳定实现是「隐藏原生列表 + 按分组自绘同等条数的行 + 发原生回调执行传送」：

1. `WorldTravelWindow` 监听 `WorldTravelSelect` 的 `PostSetup / PostOpen / PostRefresh / PreHide / PreFinalize`，按节点 `20` 取原生列表组件（取不到再扫 `ComponentType.List`）。
2. 在 `UiBuilder.Draw` 里每帧把列表节点 `ToggleVisibility(false)`，用节点自身的 `ScreenX/ScreenY + GetWidth/GetHeight` 定位，按所选大区绘制行——**行数严格等于该分组的服务器数（8 / 8 / 7 / 5）**。
3. 点击某行时给原生窗口发 `FireCallback(0, 列表下标)`，等价于玩家亲手点了那行：原生自己写 `AgentWorldTravel.DestinationWorldName`、弹 `SelectYesno`、提交申请。
   下标由 `WorldTranslate` 字符串数组推算，回读 `DestinationWorldName` 校验，不一致就换 ±1 下标重试。
4. **每次开窗**都把选择条重置到「当前所在世界所属的大区」（`WorldData.FindGroupByWorld(PlayerState.CurrentWorld.RowId)`），不沿用上次的手动选择；开窗后的临时切换只在本次有效。
5. 窗口关闭（`PreHide / PreFinalize`）或插件卸载时把原生列表恢复显示。

> **坑 1**：不要自己调 `AgentWorldTravel.SetupWorldTravelInfo`。国服实测它能写对 `DestinationWorldName`，
> 但**不会拉起确认框**；手工弹框后确认，游戏直接报「发生了意外错误，申请已被取消」（目标 worldId 为空）。
> **坑 2**：`DestinationWorldId` 不是同步写入的，调用后立刻读只会拿到上一次的值，用它做校验会一直误判。
> **坑 3**：`AtkComponentTreeList` **内嵌** 一个 `AtkComponentList`，不是继承关系。取
> `ListLength / ItemHeight / NumVisibleRows` 必须走 `unit->GetComponentListById(20)`，把 TreeList 指针强转成
> `AtkComponentList*` 会读到父结构里的无关字段（实测读出 `ListLength=7`、`ItemHeight=1`）。

### 原生列表的数据源：`WorldTranslate` 字符串数组

`RaptureAtkModule.AtkArrayDataHolder.StringArrays[StringArrayType.WorldTranslate]`（国服实测布局）：

| 下标 | 内容 |
| --- | --- |
| `[0]` | 当前大区名（合并大区后只有 1 个，如「陆行鸟」） |
| `[1]` | 原始服务器名（home） |
| `[2]` | 当前服务器名 |
| `[3..]` | 服务器列表，长度等于原生 `AtkComponentList.ListLength`（国服为 28，顺序与原生列表一致） |

换算关系：`回调值 = 数组下标 - 列表段起点 + 2`（addon 侧列表下标从 2 开始）。
列表段起点用「最后一个非空下标 − `ListLength` + 1」反推，**不依赖大区数量**——合并大区后按“开头连续非空条目数”去数会数错（实测数成 31），回调值整体错位，最后选到空槽。

### 实测几何（国服 2560×1440、界面缩放 100%）

| 项 | 值 |
| --- | --- |
| addon `scale` | 1 |
| 列表组件 | 节点 `20`，`ListLength=28` |
| 列表 rect | screen `(1046,639)`，`210×340` |
| 「服务器列表」标签 | 节点 `19`，screen `(1039,615)`，`204×20` |
| 行高 | 固定 24 UI 单位（`BaseRowHeight`，可加微调） |
| 坐标换算 | `ScreenX/ScreenY` 即屏幕像素，系数 1.0（不是 `GlobalScale`） |

> 注意：列表一旦被隐藏，`ListWidth/ListHeight/ItemHeight/NumVisibleRows/AllocatedItemRendererListLength` 全部失效（实测 `0x0`、`1x1`、`1`、`0`），
> 所以尺寸只能认节点自身的 `GetWidth/GetHeight`，行高只能固定值。

### 原生内存安全约束

这些约束都是踩过崩溃和错位后定下的，改代码时不要破坏：

- **禁止调用 `AtkComponentList.GetItemLabel`**：国服该列表的 `ItemLabels` 是空指针，调用会直接 AV 崩游戏。
- **禁止调用 `AtkComponentTreeList.SetItemDisabledState`**：泛化越界即崩（见上表第三行）。
- **禁止调用 `SetItemCount` / `SetItemLabel` 做筛选**：会改坏 `ListLength` 与 `ItemHeight`，并让原生点击错位。
- 当前版本**不读也不写任何列表条目**，只用节点几何；若将来要读，必须按 `AllocatedItemRendererListLength` 截断并做空指针/低地址校验。
- **禁止在 `RequestedUpdate` 回调里读原生内存**：那个阶段列表正在重建。
- addon pointer 变化时只丢弃旧指针，不对旧节点做 `ToggleVisibility`（旧 addon 可能已释放）。
- 任何一步拿不到数据只降级（点击时聊天框报错），不解引用猜测值。
- 自绘窗口要压掉 `ImGuiStyleVar.WindowMinSize`（默认 32）和 `WindowPadding`（默认 8），否则 24px 高的行会被撑成 33px、120 宽会被挤成 98。

## 构建

```powershell
cd D:\Projects\Dalamud\DCGroup
dotnet build -c Debug
```

`bin\Debug\` 会同时输出 `DCGroup.dll` 与 `DCGroup.json`（csproj 里配了构建后自动拷清单）。

## 安装

把 `DCGroup.dll`、`DCGroup.json`（以及 `deps.json`）放到卫月开发者插件目录：

```
F:\FF14\XIVLauncherTestPlugin\DCGroup\
```

然后 `/xlplugins` 里启用；改完代码后 `/xldev` → 插件 → 重新加载。

## 可调参数（`Configuration.cs`）

| 字段 | 说明 |
| --- | --- |
| `SelectedDataCenter` | 上次选的大区（0 = 全部），开窗时按所在世界重新覆盖 |
| `SelectionInitialized` | 兼容旧配置保留，已不参与判断 |
| `RowHeightOffset` | 行高微调，UI 单位，默认 0 —— 代码里 `BaseRowHeight = 24` 是实测基线，滑杆只做相对微调（夹在 18–32） |
| `ComboWidthOffset` | 选择条宽度微调，默认 0 —— 基线 `BaseComboWidth = 120`，下拉菜单与之等宽（夹在 80–210） |
| `ComboOffsetX/Y` | 选择条位置微调（未端到端验证，默认 0） |
| `ReturnOffsetX/Y` | 「返回」按钮偏移，默认 0 / 0 —— 代码里 `(66, -20)` 是已实测对准的基线，滑杆只做相对微调 |
| `UiScale` | 缩放比覆盖，默认 0 = 自动。自动模式用「addon 根节点宽度 ÷ 780（100% 实测值）」反推游戏 UI 缩放（60%–200% 都适用），只为插件自己画的尺寸与字号服务；节点坐标本身已含缩放，不再二次相乘 |
| `UseGameFont` | 是否用游戏 Axis 字体，默认 false |
| `NativeList` / `FilterNativeList` | 原生列表筛选实验开关，**默认全关**，开了会崩（见实现方式一节的表） |

配置版本 `Version` 当前为 5，迁移链：v1→v2 关掉实验开关，v2→v3 写入返回按钮校准值，v3→v4 把该值搬进代码基线、配置偏移归零，v4→v5 把行高 24 / 条宽 120 同样搬进代码基线、微调量归零。

## 界面缩放适配

游戏「系统设置 → 界面设置 → 缩放窗口」支持 60% / 80% / 90% / 100% / 110% / 120% / 140% / 160% / 180% / 200%。
插件按下面的规则跟随缩放：

| 项目 | 处理方式 |
| --- | --- |
| 位置 | 直接用 addon 节点的 `ScreenX/ScreenY`（已含缩放），**不再相乘** |
| 节点尺寸 | 节点的 `GetWidth/GetHeight` 是**未缩放**的本地尺寸（100% 与 140% 都是 210×340），必须乘 `uiScale` |
| 插件自绘尺寸 | 行高、文字左边距、选择条、菜单行高、图标半径、「返回」按钮……统一乘缩放比 `uiScale` |
| 缩放比来源 | 节点 `ScreenX` 与 `X`（本地）的比值，即「屏幕像素 ÷ 本地像素」；140% 档实测 `(1332.2 − 1300) ÷ 23 = 1.4`。每开一次窗口解一次，`UiScale` 配了值则以配置为准 |
| 字体 | 默认字体与 Axis 字体都按 `首帧字号(19px) × 0.85 × uiScale` 重建（半像素粒度），不靠插值拉伸，避免发糊；Axis 不支持的字号自动退回 20 号。**不要**再除以 `GlobalScale`，那会把 19 算成 16.5，文字反而变小 |
| 行内图标 | 默认用矢量图标。开启「行内图标用原生贴图」后取 addon 自身 image 节点（10 定位针 / 15 房子）的贴图，UV 用 ULD part 的 `U/V/W/H ÷ 贴图实际宽高`；取不到回退矢量 |

字号系数 0.85 写在 `WorldTravelWindow.FontScale`：按基线 1:1 画出来比原生文字略大一点，乘 0.85 后与原生观感基本一致（0.8 略小、0.9 略大，按需微调这个常量即可）。

打开窗口时会在 `%APPDATA%\XIVLauncherCN\DCGroup-scale.txt` 写一份缩放诊断（根节点尺寸、节点本地/屏幕坐标、`uiScale`、`AtkUnitBase.Scale`、`GlobalScale`、实际字体像素、图标来源、窗口分辨率），缩放对不齐时把这个文件发回来即可定位。
同时在 `%APPDATA%\XIVLauncherCN\DCGroup-icons.txt` 写一份图标探针：每个 image 节点的节点 id、尺寸、`PartId/PartCount`、当前 part 的 `U/V/W/H`、资产 id、贴图实际宽高、算出的 UV，以及该 parts 表里所有格子的坐标（`*` 标出当前用的那一格）。原生图标画错图案时，对照这张表就能挑出正确的 part 或修正 UV。

> 注意：游戏「缩放窗口」**不改变**节点本地尺寸（`GetWidth()` 恒为 780），所以早期用「根节点宽度 ÷ 780」反推的写法恒得 1.0，适配等于没做——这是 0.9.8 缩放失效的原因，0.9.9 已改为按「屏幕 ÷ 本地坐标」反推。

## 命令

- `/dcgroup dump`：把窗口节点树、列表长度/行高/屏幕坐标、`WorldTranslate` 数组（每项对应的回调值）、代理状态
  写入 `%APPDATA%\XIVLauncherCN\DCGroup-dump.txt`（打开窗口时也会自动写一份，便于远程排查）。
- `/dcgroup scale <值>`：手动校准坐标换算系数（`0` 恢复 1:1）。
- `/dcgroup config`：打开设置窗口（外观参数与恢复默认）。
- `/dcgroup font game|default`：切换字体。
- `/dcgroup list native|overlay`：切换列表实现（`native` 为实验分支，可能崩）。
- `/dcgroup filter on|off`：开关原生置灰筛选（实验，默认关）。
- `/dcgroup legacy`：探针，显示隐藏分支（原生大区下拉 + 老布局列表）。

## 排错

- 日志里报「校验失败（`/xllog` 查看）：agent 目标为 'X'，期望 'Y'」：回调下标算错了。看 `DCGroup-dump.txt` 里
  `WorldTranslate 数组` 段的「列表段起点」，确认目标服那一行的 `callback` 值，再核对 `/xllog` 里
  `FireSelect(0, N)` 实际发的 N。
- 确认框里服务器名是空的：下标落到了列表外的空槽，同样按上面的 `callback` 列对照。
- 行位置偏：`MeasureList` 用的是节点 `ScreenX/ScreenY`（屏幕像素），一般不需要动系数；确有偏移再用 `/dcgroup scale` 微调。
- 列表没被隐藏：说明 `ResolveList` 没找到组件，看 dump 里各节点的 `type`，找 `comp=<TreeList/List>` 那个的 `id`。
- 崩溃了：看 `%APPDATA%\XIVLauncherCN\dalamud_appcrash_*.log` 的调用堆栈，栈顶就是肇事函数。