<div align="center">
  <img src="assets/Tokra.png" width="92" alt="Tokra Logo" />
  <h1>Tokra</h1>
  <p><strong>轻量、零依赖、本地统计的 Windows AI 编程工具 Token 消耗与 Prompt Cache 实时统计面板</strong></p>
  <p>
    <img src="https://img.shields.io/badge/.NET-8.0%20WinForms-512BD4?style=flat-square&logo=dotnet" alt=".NET 8.0 WinForms" />
    <img src="https://img.shields.io/badge/Platform-Windows%2010%2F11%20x64-0078D6?style=flat-square&logo=windows" alt="Windows x64" />
    <img src="https://img.shields.io/badge/Dependencies-Zero%20NuGet-10B981?style=flat-square" alt="Zero NuGet Dependencies" />
    <img src="https://img.shields.io/badge/Telemetry-0%20%7C%20100%25%20Local-0EA5E9?style=flat-square" alt="Local Only" />
  </p>
</div>

<p align="center">
  <img src="docs/screenshots/overview-obsidian.png" alt="Tokra 主看板（曜石赛博默认暗夜主题）" width="100%" />
</p>

## 为什么做 Tokra？

在日常 AI 辅助编程中，如果你同时使用 **Antigravity**、**Codex**、**Claude Code**（含连接国产/自定义模型）以及 **dsh（含 Magpie 路由）**，消耗数据往往分散在不同的本地数据库与 JSONL 日志里：

- 看不清今天到底烧了多少 Token、哪个模型是主力、思考推理（Reasoning）占了多大比例；
- 不知道 **Prompt Cache 命中率** 与缓存复用到底帮你省了多少等效 API 费用；
- 想要一个常驻桌面的迷你浮窗随手扫一眼，又不希望后台多一个吃掉几百 MB 内存的 Electron 应用。

**Tokra** 基于原生 `.NET 8.0 WinForms` 与 GDI+ 全自绘构建，零第三方 NuGet 依赖，默认框架依赖单文件约 **1.9 MB**。日常统计只读本机日志，手动模型体检会调用 Codex CLI 联网，可能消耗额度。

---

## 核心特性

### 1. 桌面三态悬浮 HUD（迷你挂件）
- **三态平滑切换**：默认极简圆角胶囊（今日总量 + 缓存命中率 + 底部 Prompt Cache TTL 倒计时条） -> 悬停平滑展开详情卡（当前活跃模型、等效 API 费用、缓存节省额与 TTL 倒计时、实时速率波形） -> 贴边自动收起为细光条。
- **双层窗口守护**：支持 **贴在桌面（桌面挂件）** 与 **全局置顶（抗 `Win+D` 显示桌面）** 两种模式，并自动应对 Explorer 重启与高 DPI 显示变更。
- **无打扰体验**：支持 **鼠标穿透（按住 `Alt` 临时拖拽）**、滚轮调节透明度（`30% - 100%`）、锁定位置与 **全屏自动避让**（看视频或游戏时自动隐身）。

<p align="center">
  <img src="docs/screenshots/hud-capsule-showcase.png" alt="桌面三态悬浮窗多皮肤预览" width="100%" />
</p>

### 2. 五个主视图
- **总览（Overview）**：
  - 4 张响应式 Bento KPI 卡片（宽屏 4 列 / 窄屏自动折行 2×2）：总消耗与趋势微图、缓存命中率径向环与复用倍数、总输出与深度思考占比、等效 API 账单与缓存节省金额。
  - 24 小时 / 周期趋势监控（支持 **按小时折线面积图** 与 **按来源四色堆叠柱状图** 一键切换）+ 来源占比环形图与日预算 / 近 5 小时窗口进度。
  - 7 列可搜索、可排序的模型消耗明细表，点击任意行瞬时展开 **4 段 Token 构成解剖抽屉**（缓存命中 / 新输入 / 深度思考 / 常规输出 + 单次均值与性价比）。
- **热力图（Heatmap）**：52 周 AI 算力贡献矩阵（可切换总 Token / 缓存命中率 / 调用次数）、24 小时编码高峰分布以及个人算力纪录卡（最长连续编码天数、单日最高峰值、最省钱主力模型）。
- **项目与会话（Projects & Sessions）**：跨工具自动归并本地工作区目录的算力归因卡片（点击卡片即可联动筛选下方会话），实时展示活跃与近期 Agent 会话的单轮上下文窗口占用与 **上下文膨胀预警**。
- **算力战绩卡（Share Card）**：内置 **赛博霓虹 / 极简黑金 / 晨纸清新** 三套海报风格，支持鼠标悬停 **3D 透视倾角 + 全息扫光** 交互预览，支持一键复制文本战绩摘要或导出 2 倍高清 PNG 海报。

- **模型体检**：本地分析近期 Codex 日志，支持手动检测、历史回看和个人基线。未报告的推理量按数据不足处理，默认窗口不会作为日志实测值锁定。

### 3. 五套深浅主题 & 双单位实时联动
- 内置 5 套精细调校的主题皮肤：**曜石赛博（默认暗夜）**、**极客终端（HUD 网格）**、**晨纸（极简浅白）**、**青雾（松石柔暗）**、**暖沙（燕麦暖浅）**，切换时主窗口、悬浮窗、托盘菜单与自绘 Tooltip 实时同步换色。
- 支持 **中文单位（`万` / `亿`）** 与 **英文单位（`K` / `M` / `B`）** 一键切换并持久化保存。

### 4. 极低内存与秒级增量刷新
- **实时文件监听**：通过 `FileSystemWatcher` + `1.2s` 防抖自动感知 Antigravity / Codex / Claude Code / dsh / Magpie 日志写入并触发增量刷新。
- **增量读取**：采用固定 64 KB 字节流扫描与 BLOB 缓冲复用，并将按文件预聚合的日桶与会话元数据索引持久化至 `%LOCALAPPDATA%\Tokra\collector-index-v5.json`，避免重复全量扫描历史大文件。
- **克制内存占用**：详情看板按需懒加载、关闭即销毁并温和修剪冷页工作集；配合 Workstation GC 与 `RetainVMGarbageCollection=false`，长期驻留系统托盘依然轻盈。

---

## 界面预览

### 多皮肤与双图表模式

<table>
  <tr>
    <td width="50%" align="center">
      <img src="docs/screenshots/overview-terminal-stacked.png" alt="极客终端主题与按来源堆叠柱图" /><br />
      <sub><strong>极客终端 · HUD 网格</strong>（按来源四色堆叠柱状图）</sub>
    </td>
    <td width="50%" align="center">
      <img src="docs/screenshots/overview-paper.png" alt="晨纸 Pro 极简浅白主题" /><br />
      <sub><strong>晨纸 · 极简浅白</strong>（浅色日间高对比度配色）</sub>
    </td>
  </tr>
</table>

### 52 周算力热力图 & 模型构成解剖抽屉

<table>
  <tr>
    <td width="50%" align="center">
      <img src="docs/screenshots/heatmap-obsidian.png" alt="52周算力贡献热力图与24小时高峰分布" /><br />
      <sub><strong>52 周算力贡献热力图</strong>与 24 小时编码高峰、个人算力纪录</sub>
    </td>
    <td width="50%" align="center">
      <img src="docs/screenshots/overview-model-drawer.png" alt="模型明细表与4段Token构成抽屉" /><br />
      <sub><strong>模型明细手风琴抽屉</strong>（缓存复用倍数、省钱统计与 4 段构成条）</sub>
    </td>
  </tr>
</table>

### 3D 全息算力战绩海报

<p align="center">
  <img src="docs/screenshots/share-card-3d.png" alt="3D 全息算力战绩海报预览" width="90%" />
</p>

> 注：「项目与会话归因」页因实时展示本机工作区路径与会话标题，为保护隐私未将本机实拍图直接上传至公开仓库；克隆或运行程序后切换至顶栏「项目与会话」页签即可体验完整工作区归因与上下文膨胀预警功能。

---

## 本机数据源与防重复统计口径

Tokra 全程以 **100% 本地只读** 方式采集各工具落盘记录，并针对不同工具的记账差异做统一归一化与去重：

| 工具 | 本机数据路径 | 核心解析与统计口径 |
| --- | --- | --- |
| **Antigravity** | `%USERPROFILE%\.gemini\antigravity\conversations\*.db` | 通过系统原生 `winsqlite3.dll`（`SQLITE_OPEN_READONLY \| SQLITE_OPEN_NOMUTEX` + `PRAGMA query_only=ON`）只读解析 `gen_metadata` 与 `steps` 的 Protobuf Wire 数据，并读取 `conversation_summaries` 完成标题与工作区归因。`uncached_input` 与 `cache_read` 独立计数；自动归一化历史版本号别名。 |
| **Codex** | `%USERPROFILE%\.codex\sessions\**\*.jsonl`<br>`%USERPROFILE%\.codex\archived_sessions\**\*.jsonl` | 逐行流式解析，结合 `session_meta`、`turn_context` 追踪工作区、模型与上下文窗口。因 Codex 的 `input_tokens` 已包含 `cached_input_tokens`，严格拆分为 `新输入 = max(0, input_tokens - cached_input_tokens)`，并基于 `total_token_usage` 差分去重，避免重复上报或会话恢复重置导致的重复统计。 |
| **dsh + Magpie** | `%USERPROFILE%\.dsh\storages\cost-meter\ledger.json`<br>`%USERPROFILE%\.config\magpie\usage.jsonl` | **协同防重复机制**：当某自然日内 Magpie `usage.jsonl` 存在 `agent == "dsh"` 调用记录时，自动跳过 `ledger.json` 当日所有 `magpie:*` 与 `magpie-*`（如 `magpie-responses:*`）虚拟路由项，直接采用 Magpie 的真实 `served` 模型明细替代；同日直连供应商条目完整保留，早期无 Magpie 日志日期自动平滑回退 `ledger.json`。 |
| **Claude Code** | `%USERPROFILE%\.claude\projects\**\*.jsonl`（支持 `CLAUDE_CONFIG_DIR`）<br>`%USERPROFILE%\.config\magpie\usage.jsonl`（`agent == "claude"`）<br>`%USERPROFILE%\.claude\stats-cache.json` | **三源协同与国产模型深度适配**：流式解析主会话与 `subagents/*.jsonl`，按 `message.id` 合并多块流式回复防重复；若走 Magpie 代理则以 `response_id == message.id` 精准去重，同时补全代理端捕获的内部辅助调用与 0-usage 轮次；直连国产模型（GLM / DeepSeek / Kimi / MiniMax / Qwen / 百灵 Ling / 豆包等）时通过 `cost-state` 补齐隐藏调用差额，并自动回退读取 `stats-cache.json` 还原被 30 天清理的历史日期。 |

### 统一指标公式

- **总输入（Total Input）**：`UncachedInput + CacheRead + CacheWrite`
- **总消耗（Total Tokens）**：`TotalInput + Output`（`Reasoning` 属于输出中的思考推理部分，展示占比但不重复叠加至总消耗）
- **Prompt Cache 命中率（Cache Hit Rate）**：`CacheRead / TotalInput`（当 `TotalInput == 0` 时安全返回 `0%`）
- **等效 API 费用与缓存节省**：由本地静态公开费率表 [`ModelPricingService.cs`](src/Services/ModelPricingService.cs) 纯离线估算，支持主流 Claude / Gemini / OpenAI / DeepSeek / 智谱 GLM / Kimi / MiniMax / 通义千问 Qwen / 蚂蚁百灵 Ling / 豆包等国产模型及免费档位识别。dsh 的 `deepseek-v4.1-flash-free` 沿用旧规则，归并到标准模型计算等效费用，实际付费以服务商为准。

---

## 报表与偏好设置

- [命令行报表与配置说明](docs/报表与配置.md) 提供自定义日期、昨日和上周对比、项目趋势、体检历史、CSV 和 Excel 导出、预算提醒、费率和日志路径设置。
- [界面开发交接](docs/Gemini-UI开发交接.md) 说明待接入的桌面控件和验收方式。
- 历史预算按最早记录至今天的自然日数计算。近五个时段为当前小时与前四个小时，并受日期筛选限制。缓存剩余时间基于最近活动估算。
- 同一 Codex 会话的多个文件会按时间、模型、用量记录去重。明确的分支、恢复或计数重置优先使用单轮值，普通首条累计保留原口径。首次启动将生成 v5 索引，原 v4 文件保留。

## 快速开始与构建

### 环境要求
- **操作系统**：Windows 10 / Windows 11（x64）
- **运行成品**：直接运行 [`dist/Tokra.exe`](dist/Tokra.exe) 需本机已安装 [.NET 8 Windows Desktop Runtime (x64)](https://dotnet.microsoft.com/download/dotnet/8.0)（或使用 `-SelfContained` 构建无依赖自包含版）
- **从源码构建**：需要 [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)

Tokra 每次启动时会在后台检查 [GitHub Releases](https://github.com/zhang33565417/Tokra/releases)。有更新时，可从弹窗打开发布页下载。版本检查只请求发布信息，离线时仍可正常使用。

发布新版时，先更新 `Tokra.csproj` 里的 `<Version>`，例如 `1.1.0`。构建后，用对应的 `v1.1.0` 标签发布正式 Release，标记为 Latest，并上传 `Tokra.exe`。

### 一键发布构建（含单元测试与冒烟验证）

在项目根目录打开 PowerShell 执行：

```powershell
# 构建框架依赖极轻单文件（默认，体积约 1.5 MB）
.\build.ps1

# 构建自包含单文件（无需目标机器预装 .NET 8 Runtime）
.\build.ps1 -SelfContained

# 快速调试构建（跳过单元测试与冒烟验证）
.\build.ps1 -SkipTests
```

`build.ps1` 会自动完成以下流程：
1. 以 `Release` / `win-x64` 单文件模式发布到临时隔离目录 `obj\publish-<guid>`；
2. 运行零依赖单元测试套件：`dotnet run --project tests\Tokra.Tests\Tokra.Tests.csproj -c Release`；
3. 对临时成品执行 `--smoke-test` 冒烟校验（校验非负约束、缓存命中率边界及聚合一致性）；
4. 全部通过后原子替换成品至 `dist\Tokra.exe`，并清理临时构建目录。

单独运行单元测试：

```powershell
dotnet run --project tests\Tokra.Tests\Tokra.Tests.csproj -c Release
```

---

## 命令行诊断与截图工具

所有 CLI 参数均在单实例互斥锁之前优先执行，即使桌面托盘实例正在运行也可随时调用：

| 参数 | 说明 |
| --- | --- |
| `--smoke-test` | 对本机真实数据执行 `Today` 与 `AllTime` 聚合校验，验证非负约束与缓存命中率边界（`[0, 1]`）；通过返回退出码 `0`，失败返回 `1`。 |
| `--dump-json` | 将 `Today` 与 `AllTime` 完整统计快照以 UTF-8 JSON 输出至标准输出后退出，便于脚本对账或二次分析。 |
| `--capture-dir <目录>` | 离屏渲染并导出覆盖三态悬浮窗、5 套皮肤总览、堆叠柱图、模型抽屉、窄屏自适应、热力图、项目归因、3D 战绩卡与自绘 Tooltip 的全套高清 PNG 截图至指定目录。 |

---

## 项目结构

```text
Tokra/
├── assets/                   # 应用图标源文件与嵌入资源（.ico / .png）
├── dist/                     # 发布输出目录（保留框架依赖单文件 Tokra.exe）
├── docs/screenshots/         # README 展示截图
├── scripts/                  # 图标生成等辅助构建脚本
├── src/
│   ├── Collectors/           # Antigravity / Codex / dsh + Magpie 本地只读采集器
│   ├── Data/                 # 原生 winsqlite3 P/Invoke 与零依赖 Protobuf Wire 解析器
│   ├── Models/               # 统计快照、会话归因、主题与配置模型
│   ├── Services/             # 聚合引擎、v5 增量索引缓存、费率估算、文件监听与内存修剪
│   ├── Theme/                # 5 套深浅皮肤色板、高 DPI 缩放与绘制工具
│   └── UI/                   # 悬浮窗、托盘、主看板、5 大视图与 Win32 桌面守护
├── tests/                    # 零第三方依赖单元测试套件
├── build.ps1                 # 一键构建、测试、冒烟验证与原子发布脚本
└── Tokra.csproj     # .NET 8 WinForms 工程配置
```

---

## 隐私与安全声明

- **本地统计**只读日志和 SQLite 数据库。日常采集、缓存分析、报表和费用估算均在本机进行。
- **手动体检及复测**会通过本机 Codex CLI 向配置的服务发送测试题，可能消耗额度。不会自动发起复测。检测表现无法单独证明模型身份。
- **本地存储**位于 %LOCALAPPDATA%\Tokra，包括 settings.json、可选的 analysis.json、collector-index-v5.json、codex-health-state.json。索引和历史可能包含项目路径、会话标题、探测结果等。导出前请检查隐私信息。开机自启沿用当前用户注册表设置。
