# Tokra 界面开发交接

## 给 Gemini 的任务

在现有 .NET 8 WinForms 工程上完善桌面交互。主要工作是把已实现的查询、报表和偏好设置接入主窗口。保留现有五套主题、托盘、悬浮窗、模型详情抽屉、分享海报和快捷键。沿用 DarkPalette、ThemedToolTip 和现有自绘控件，不需要重写框架。

**用户明确要求保留 free 模型当前计费逻辑。** 特别是 dsh 的 deepseek-v4.1-flash-free 仍与标准模型合并计算等效费用。界面直接读取结果，不根据名称猜测是否免费。

### 已完成和待接入

| 位置 | 已有行为 | Gemini 要补的交互 |
|---|---|---|
| 顶栏 | 840 宽度下四个时间按钮可点。旧刷新结果不会覆盖新选择 | 简化外观、日期弹层、设置和导出入口 |
| 总览 | 预算按自然日计算、费用来源提示、全命中提示、预计缓存时间 | 环比、详情中的精确金额、未识别日志的引导 |
| 数据源 | 可配置目录、命令行诊断、刷新异常托盘提醒 | 数据源设置、重新扫描、常驻错误提示 |
| 项目 | 会话筛选与项目每日数据接口 | 选中项目后的趋势图 |
| 模型体检 | 缺少 CLI 时主按钮禁用，缺失推理字段显示未报告，已有历史与趋势接口 | 检测前提示、重复检测趋势、基线来源、历史复测状态 |
| 偏好 | 费率、缓存秒数、悬浮窗主指标、预算提醒可通过 JSON 设置 | 表单编辑、验证和保存 |
| 报表 | CSV、XLSX、JSON 已可经命令行生成 | 保存对话框、导出范围说明、完成反馈 |

## 1. 顶栏与日期

从 `src/UI/Controls/AppHeaderBar.cs`、`ThemeControls.cs` 和 `src/UI/DetailDashboardForm.cs` 开始。宽屏建议保留两行。

```text
Tokra   当前速率 · 刷新状态                   主题   悬浮窗   设置   窗口控制
总览  热力图  项目与会话  战绩卡  模型体检      时间范围 ▾  工具 ▾  单位  导出  刷新
```

- 把五种皮肤收进主题菜单，保留当前颜色预览。把遥测说明移到关于页。
- 两个「全部」分别写为「全部时间」「全部工具」。窄屏优先将筛选和次要操作收进下拉菜单，禁止缩到文字无法辨认。保留当前选中项提示和鼠标悬停全称。
- 日期选项覆盖今日、昨日、近 7 天、近 30 天、本月、上月、全部和自定义。自定义提供起止日期、应用、取消，使用本地自然日且两端都计入。结束日不得晚于今天。取消时还原原选择。
- 体检页继续隐藏统计日期和工具选择。热力图本体固定近 52 周，日期只影响下方时段分布，给出范围说明。自定义日期应同步到趋势图、分享预览、复制文本和保存图片，不能显示为「全部」。
- 保留 Ctrl+1 至 Ctrl+5、F5、Esc、标题区域拖动、边缘缩放、双击最大化等现有操作。实际快捷键以 DetailDashboardForm 的按键处理为准。

### 接线时最容易踩的坑

`TimeRangePreset.Custom` 是查询结果标记。**不能只把 Custom 传入 RefreshAsync 或 QueryCached。** 这两个方法没有起止日期。先刷新原有 Today 数据集，再使用以下接口。切换筛选只读缓存，不需要每次扫磁盘。

```csharp
TokenSnapshot selected = service.QueryPeriod(from, to, tool);
PeriodComparison comparison = service.Compare(from, to, tool);
var days = service.ProjectTrend(from, to, workspacePath, tool);
```

- `from`、`to` 是 DateOnly，`tool` 是 ToolSource?，null 表示全部。快照有 From、To 和 BudgetDays。
- 把日期和工具作为同一次选择保存在窗体状态中。修改 Program 中 ApplyCachedRangeImmediately、RefreshDataAsync、SelectSnapshot、打开看板时的首次绑定以及 DetailDashboardForm.UpdateSnapshot。后台任务结束时，依据当前选择重新取数，过期任务不得覆盖新选择。
- 自定义起止日期当前没有写入 AppSettings。若需恢复，成对持久化并校验有效性。现有 AppSettingsStore 对单独的 Custom 会回退今日。悬浮窗、托盘和预算始终用未按工具筛选的今日数据。

## 2. 总览、空状态和项目

- 总量卡第二行显示「较昨日 +12.4%」及绝对变化。近 7 天对比前 7 天，自定义 N 天对比前 N 天。Compare 返回 Current、Previous、TokenDelta、TokenChange、CostDeltaUsd、CostChange。变化率为小数，0.12 显示 12%。上期为零时变化率为空，显示「上期无消耗」。全部时间没有自然的上一期，可隐藏对比。今日对比的是昨天整天，注明今天尚未结束。
- 金额用「预估 API 费用」。ModelUsageRow.PriceSource 包括 Custom 自定义、Family 模型系列估价、Fallback 默认估价、Free 免费、Mixed 混合。小于一美分的非零费用可显示为小于 $0.01，悬停给出更多小数。实际是否免费依据 IsFreeModel。
- 缓存命中率和复用文字直接用 CacheHitRate、CacheReuseText。倒计时根据最近活动和 CacheTtlSeconds 估算，提示随模型配置变化，不能保证服务器缓存仍在。近期窗口按当前小时及之前四个小时取数，并与选择日期取交集。
- 顶栏展示刷新中、最后成功时间、失败或部分数据。异常时保留上一次有效数据及错误入口。区分尚未加载、所有来源都没有安装、当前范围无记录、读取失败。无记录提供「扩大日期范围」，无来源提供「设置数据源」。
- 在 ProjectsPageView 中点击项目后，保留原有会话联动，在卡片与会话间加入可收起的趋势区。用 WorkspacePath 过滤，相同目录名不能混在一起。ProjectTrend 返回有记录的日期，绘图前补零；未归属项目不提供虚构的趋势。日期、总量、输出、费用及来源分布都可从 ProjectDay.Usage 读取。

## 3. 设置面板

建议四个分区。复用 `src/Services/AnalysisOptions.cs`，文件路径为 `%LOCALAPPDATA%\Tokra\analysis.json`。完整样例见 [analysis.example.json](analysis.example.json)。

1. **数据源**。显示每个工具的实际路径、文件数量、调用数、耗时、状态和错误原因。使用 AnalysisOptions.ResolvePaths() 及 TokenSnapshot.Diagnostics、Warnings。CodexHome、ClaudeHome、AntigravityHome 选根目录，DshLedger 和 MagpieLog 选文件。清空后保存 null，恢复自动识别。CodexHome 同时决定日志、体检配置与手动 CLI 的登录环境，切换前提示用户。禁止显示或复制认证文件内容。
2. **模型费率**。按统计明细中的归一化模型名编辑。四项 Input、Read、Write、Output 均为每百万 Token 的美元价，范围 0 至 1,000,000。允许删除覆盖恢复内置值。给出一条示例费用预览。避免因输入框为空而写入 0。
3. **预算及缓存**。日预算沿用 AppSettings.DailyBudgetUsd。BudgetAlerts 默认为关，打开后托盘在达到 80%、100% 时提醒。同一次运行中同日同额度不重复通知。默认和逐模型缓存时间分别用 DefaultCacheSeconds、CacheSeconds，1 至 86400 秒。
4. **悬浮窗**。HudMetric 可选 Tokens 今日总量、Cost 预估费用、Output 今日输出、Rate 每分钟速率，控制紧凑态主数值。其余位置、主题、穿透、全屏避让继续沿用 AppSettings。

读取时调用 AnalysisOptions.Load()，Warning 非空要显示错误，避免用默认值静默覆盖用户原文件。新对象保留未编辑字段，调用 Save() 验证并落盘。**当前配置在启动时加载**。第一版可明确提示重启生效；若实现即时生效，须在刷新停止后一起更新聚合器、文件监听、CodexConfigInspector、探测服务和悬浮窗，解除旧事件并释放旧监听。正在主动体检时暂缓切换目录。

## 4. 模型体检

- 顶部标注「本地分析免费，手动体检会联网并可能消耗额度」。主按钮、失败重试、历史复测都检查 CLI 是否可用。无 CLI 时提供重新检测，保留浏览历史与被动数据。
- 建议显示「正常、存在波动、疑似异常、数据不足」。Unknown 与执行失败分开，Succeeded 为 false 时显示失败原因。三题全对但没有推理数据时，显示「3/3 通过，未报告推理用量」。缺失不能画成零，明确报告的 0 仍是有效数值。
- `ProbePoint.History(state.Probes)` 返回按时间升序排列的历史，当前最多保留 24 条。按模型、档位、通道分组，展示通过数、推理量、响应时间和窗口。Reasoning 或 Window 为空时折线断开。ConsecutiveAlerts 统计同组 45 分钟内连续异常。禁止为了画趋势自动发送检测请求。
- 日志实测窗口、模型目录标称值和默认估计值要分开。SessionSummary.ContextWindowObserved 表示 Codex 会话是否确有窗口数据。历史遗留基线来源可能不完整，允许查看、清除、重新锁定，不自动删除。
- 保留检测取消、历史回看、手动锁定及清除基线。界面不得因主题切换释放系统共享字体。

## 5. 导出

通过 SaveFileDialog 选择目标，后台调用 `UsageExport.Save(path, snapshot, projects, probes, comparison)`。这些对象必须来自同一个日期范围和工具筛选。体检记录按本地日期筛选，只在全部工具或 Codex 下加入。可参考 `src/Services/ReportCommand.cs`，不要从窗口启动另一个 Tokra 进程。

- CSV 是 UTF-8 带 BOM 的每日汇总。Excel 含周期对比、每日用量、模型、项目每日用量和体检记录。
- 导出 Excel 前提示包含本地项目路径与体检信息。现有方法拒绝覆盖同名文件，提示改名。取消或失败不应留下半份文件。
- 报表是本地文件，保留原有战绩卡图片与文本分享入口，不能自动上传。

## 6. 验收

- 840×540、900×600、1050×700、1200×800，测试系统缩放 100%、125%、150%、200%。检查所有按钮的实际点击区域，含体检告警点。切换全部五套主题，验证深浅色文字、悬停和禁用状态。
- 刷新中快速切换今日、近 7 天、自定义日期、Codex 及全部工具，最后一次选择必须保持。跨午夜时今日不能包含昨天。昨天有量、今天无量时，近五个时段不能显示占今日 100%。
- 测试无日志、无 CLI、路径错误、只有缓存命中、缺少推理计数、上期为零、跨年自定义日期和同名不同路径项目。
- 确认预算提醒不受当前工具选择影响，悬浮窗与托盘只展示今日总览。
- 检查导出文件打开、行数及合计。已有文件不可静默覆盖。关闭再打开主窗三次，切主题后输入框、提示、滚轮和快捷键均正常。
- 运行 `dotnet run --project tests/Tokra.Tests/Tokra.Tests.csproj -c Release`，保留现有回归断言。窄窗测试目前会查找 _headerBar 和 _rangeSelector，替换控件时同步改为等价的可操作性检查。可用 `--capture-dir` 做截图检查，使用合成数据，避免公开本机项目名或会话标题。
