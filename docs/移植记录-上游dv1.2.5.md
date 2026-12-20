# 移植记录：对齐上游 dv1.2.5-insider1.1（含 main 标签后 5 个提交）

> 日期：2026-12-19
> 依据：`docs/Win7与Win10上游功能差异复核-2026-12-18.md`（Win7 1.2.4 ↔ 上游 dv1.2.5-insider1.1 + main）
> 本地版本：`ShellConfig.ShellVersion` / csproj / 安装器 `DesktopVersion` 统一升到 **1.2.5**（首页代号 **Sirius**）
> 做法：由 lead 派 9 个专项实施 agent（更新 / 教室喊话 / 程序专杀+磁盘空间 / Markdown / 文档库+AI / 投稿+授权+清理安全 / 安全加固+下载校验+详情页 / 外壳导航设置关于 / 侧边栏摆位），各改互不重叠的文件；lead 负责中心文件接线（App / MainWindow / ShellPage / ToolDef / ContentStore 等）、其余小项（OOBE 断点、截屏窄窗、浮窗全屏隐藏、导航角标、.md 图标、AUMID 等）以及统一构建/回归/落盘。

---

## 一、已完成的对齐项（按模块）

### 1. 更新链路与更新日志（A/B/F → 已对齐）
- **`Shared/Updating/RollbackCache.cs`（新建）**：上游完整移植 + main 的 `install-attempt.txt`（`WriteAttempt / ReadAttemptVersion / ClearAttempt`）；`Find` 只认完整包、比当前旧、MD5 校验、≥5 MB；`-slim` 不参与回滚；不联网；适配 Win7 `-dv` 包名。
- **`Shared/Updating/RuntimeProbe.cs`（新建）**：`MinDesktopMajor=6`（.NET 6 桌面运行时）；检查 VC++ 运行库（按 `IntPtr.Size` 区分 x86/x64）；**Windows App Runtime 字段保留但不参与 Ready**（Win7 无 MSIX/AppRuntime，注释写清）；目录枚举 3 次重试（main）。
- **`SlimPackageGate`**：`Explain()` 可诊断 + `CanRunSlim()` 只看 `RuntimeProbe`；删除 MSIX `WindowsAppRuntime.2_*` 恒 false 门槛；去掉「完整包不能装瘦包」拦截（改由安装器清旧负载，跟 main）。
- **`UpdateService`**：`RunInstaller(path, quiet)` → `/VERYSILENT`；`ConsumeInstallOutcome` 消费 attempt，失败写 block 标记；`CheckAsync` 跳过被 block 版本并在当前版本匹配时清标记。
- **`UpdateFlow`**：4 处安装入口 + 任务页入口写 `WriteAttempt`；`SummarizeNotes` 提炼更新说明（前言优先 / 清洗 / 最多 4 条）；自动安装与启动时安装走 quiet；**保留本地**安装前 MD5/SHA256 复核、目录约束、`EnsureInsideUpdatesDir`、`IsSafeAssetName`。
- **安装器 `.iss`**：`DeleteDirContents`、`#ifdef Slim` 的 `OldWasFull` 清 `{app}\app`（两层结构只清负载、不动启动器）、`WriteRollbackMarker`、缺 VC++ 回滚时写 marker、`HasVcRuntime` 检查；`VersionInfo` 等不变；`DesktopVersion` 升 1.2.5。
- **CI/发版脚本**：`win7-release.yml` 出 slim 应用负载（`--self-contained false`，校验无 `coreclr.dll`）与 `/DSlim=1` 安装包；`publish-release-win7.mjs` 新增 slim 资产改名规则（完整包字典序在前）并上传。
- **`Views/ChangelogWindow.axaml(.cs)`（新建）**：单例、1040×780 夹屏、Frame 内嵌 `ChangelogPage`、Esc 关闭、`CloseForExit()`；`ChangelogGate.cs`（helper）；`LocalRollback.cs`。
- **更新日志自动弹出**（lead 接线）：`App.axaml.cs` 启动判断（新装 / OOBE 未完成只写 `LastChangelogVersion`，老用户升级置 `PendingChangelog`）；`MainWindow.Opened`（排除最小化/调色板/托盘重启启动）与 `ShowFromTray()` 里 `FlushPendingChangelogNow()`；`FinishExit` 关窗。
- **失败清待装标记**（lead 接线）：`MainWindow.CheckUpdateOnStartupAsync` 退出码非 0 时清 `UpdatePendingPath/Tag`，文案改为「该版本已自动跳过」。

### 2. 教室喊话（B/A → 已对齐）
- **配对码默认遮盖**：默认等长 `*` + 显示/隐藏按钮，`_myCode` 存真值，复制走真值；星号随真实码长。
- **`Services/AnnounceHistory.cs`（新建）**：JSON 存 `announce-history.json`，≤200 条，只记收到、预览不记；`AnnounceWindow.Show(msg, quiet, speak, record = true, channel = "")` 默认兼容旧调用；`Replace` 成功才记录；接收页新增「喊话记录」卡片 + 弹窗（时间/来源/正文/通道）+ 二次确认清空。
- **`Views/AnnounceStickyWindow.axaml(.cs)`（新建）**：单例、默认右上、置顶、可拖动/缩放/贴边隐藏/关闭、`CloseForExit()`；Win7 用本地 `SelfDrawnFrame` 拖动/缩放（不依赖 WinUI AppWindow/亚克力）。全屏喊话窗底部加「固定到桌面」。
- **保留本地 D**：再次到达就地 `Replace` 换内容不退化；Win7 无 WinRT，文本不可选中不算缺失（复制按钮取真值）。

### 3. 程序专杀 + 磁盘空间（A/B → 已对齐）
- **`Data/ProcessGuard.cs`**：`ScanCandidates()`（候选进程：SessionId=0/系统名/Windows 目录剔除、按名去重、有窗口优先）+ `Candidate`；`Kill(entireProcessTree: true)` + `WaitForExit(1500)` 核实，失败记 Errors。
- **`Pages/ProcessGuardPage.axaml(.cs)`**：主从式（左列表 + 右设置行）、添加程序弹窗（候选进程下拉 / 手动输入 / 复用配置）、检测命中弹窗（仅检测 / 立即结束 / 关闭）、时间点弹窗、删除二次确认；保留本地 `SkipWhenRunning` 等逻辑。
- **`Services/DiskUsage.cs`**：上游 `DiskNode` + `DirectFiles`（每层 ≤2000、超出「其他 N 个文件」、0 字节剔除）+ `ToEntries` + 内存 `Find`；保留本地时间预算/取消语义与既有调用方兼容。
- **`Pages/Tools/DiskMapPage.axaml(.cs)`**：容量条（已用/共/可用 + 进度条）、左侧占用列表（占比条/大小）+ 单击文件夹下钻 / 单击文件在资源管理器定位、右键（打开此文件夹 / 在资源管理器中打开 / 复制路径）、顶部「打开此文件夹」、右树图保留（MaxTiles=90、内存树下钻不重扫、删除交资源管理器）。
- **转正**（lead/al-shell 接线）：`ToolCatalog` 新增 `procguard`（System、E711）；`ExperimentalFeatureCatalog.All` 清空；导航「实验性功能」整组收起；搜索索引同步。

### 4. 电教指南库 + AI 读文档（B/A → 已对齐）
- **`DocLibraryPage`**：页宽 1240、页头合并搜索/来源/刷新/投稿、CNEL 下 300 宽章节树（全部/章/小节/文章，组排序同上游、保留展开/选中）、官方来源保留投稿按钮。
- **`DocArticlePage`**：CNEL 下左侧文档导航（300 宽）、来源/章节/作者元信息、按钮「查看原文」、CNEL 隐藏投稿、未找到调 `EnsureCnelArticleAsync` 单篇补拉；正文取消 960 限宽。
- **任务列表与删除线四处**：`DocRun.Strike` / `DocListItem.Checked`；解析、`DocView` 绘制（勾选框 E73A/E739、删除线）、`DocReading` 回写 `- [ ]` / `~~`。
- **AI**：`ToolRunner` 读不到时补拉 CNEL 文章；`BuiltinTools` / `AiChatService` 文案「文档库」→「电教指南库」（lead 补改）。
- **main 加固**：`HtmlMarkdown` 剥离 `<style>/<script>`；`DocView` 远程图片 8 MB 上限并提示。
- 跳过：WinRT PDF 正文渲染（保持系统阅读器，E）；NavTransitions（本地无此机制）。

### 5. Markdown 写作（入口 + 缺口 → 已对齐）
- **`Data/ToolDef.cs`**：新增 `WindowType` 字段；`markdown` 指向 `MarkdownStudioWindow`（工具即窗口）；lead 在 `ShellPage.NavigateTagCore` 加独立窗口分支（不切当前页、修正 CurrentTag）；侧边栏 / 托盘 / `--md` 统一走工作台（lead 已切，保留旧页作退路）。
- **工作台 / Typedown**：拖放打开（.md/.markdown/.txt，根 `DragDrop` 附加事件）；无 WebView2 时不再空白：占位说明 + 提示框（安装 WebView2 / 打开旧写作页 / 取消）；Typedown「更多」补「导出 PDF（本机为 HTML）」；`AllowExternalDrop` 控制预览宿主。
- **`Core/MarkdownText.cs`**：补围栏代码块（```/~~~、语言标签、等宽、背景、横向滚动）、引用块、分割线、行内 `[文字](http/https)` 链接（非 http(s) 只画蓝色下划线）、`baseDirectory` 相对图片；`MarkdownExport` 同步 `~~~`；舞台/旧页预览/工作台预览行为一致。
- 跳过/说明：拖入内容在当前位置插入（上游无此逻辑）；`MarkdownPreview` / `MarkdownWindow` 无需改。

### 6. 投稿上传反馈 + 授权 + 清理/巡检小改（B/A/F → 已对齐）
- **`Views/Submit/UploadFeedback.cs`（新建）**：`Meter`（≥0.3s 采样、0.7/0.3 平滑、速度/剩余时间）。
- **`Shared/Net/OssUpload.cs`**：`UploadAsync(..., Action<string,bool>? stage = null)` 两阶段回调 + `HostOf`；旧调用兼容。
- **`SubmitUpload / SubmitExtraPage / SubmitPackagePage / SubmitInfoPage`**：进度/速度/阶段/取消上传（预览图与安装包；图标按上游无取消）；取消提示；成功回填体积 `HumanSize(totalBytes)`；图标 8 MB 预检 + `IconResize.ShrinkToTempAsync` 压缩（失败用原图）+ 临时文件清理；删除上传中的项取消其上传；重建卡片延迟避开上传。
- **授权**：`LicenseStore.Save` 续签同令牌保留 `ActivatedAt`；`ClientAuthHandler.Capture` 缺 `X-CSH-Lic-Exp` 按 30 天兜底，并移除同令牌提前 return 以刷新到期时间。
- **`AppDataScan`**：整条删除 `Packages\*\LocalCache`（上游 2026-11-29 决定，授权/数据库）；`IsCleanable` 逐级检查重解析点。
- **`DotNetEnvironment`**：`CleanInstallerName` + `IsInsideTempDir` + 越界拒绝。
- **`AutoShutdown` / `EasiNoteGuard`**：Tick 改 `Interlocked.Exchange` 防重入 + `Task.Run` 离 UI 线程。

### 7. 安全加固 + 下载完整性 + 详情页（P0/P1 → 已对齐）
- **`Core/UrlGuard.cs`（新建）**：`IsPublicHttp` / `IsLoopbackHttp`；`MirrorSign.Parse` 用 `IsPublicHttp`；`HubAi/AiClient` 拒绝非回环明文 http（main 项）；**保留本地 `HubAi/WebTools.cs` 逐跳 DNS 内网守卫（D，不替换）**。
- **`Core/ElevationGuard.cs`（新建）**：HMAC-SHA256 + 10 分钟时效；`StartupItems / SystemRepair / PageFileService / LeftoverCleaner` 写清单后 `Sign`；lead 在 `App.axaml.cs` 4 个提权入口（残留清理 / 系统修复 / 启动项 / 页面文件）加 `Verify`；**保留本地 `ElevatedArtifact` 只读句柄/目录白名单作为第二道防线**。
- **`ToolHostPage`**：`Allow` → `DenyCors`；`WebSheetHost` 暴露 Core 后挂 `NavigationStarting`，仅放行 `https://csh.tools`（ToolHostPage 自己设 `nav.Cancel`）。
- **`SystemRepair`**：`RepairVerdict{Unknown,Succeeded,FoundButUnrepaired,Failed}` + 按 **Win7 中英文** chkdsk/sfc 输出判 `AssessVerdict`；`RepairOutcome` 末尾加 `Verdict/VerdictText`（旧 JSON 兼容，默认 Unknown）；**lead** 在 `SystemRepairPage.Finish` 按 Verdict 三态显示结果条与标题。
- **下载完整性**：`DownloadService` / `DownloadManager` / `DownloadTask` 贯通 `expectedHash`（含 Retry 传递）；不符抛错丢弃该线路；**lead** 在 `MainWindow.DownloadFile` / `DownloadFileCoreAsync` 加可选参数并传给 `Start`；`DetailPage` 传 `item.Hash`。
- **软件详情页**：`SoftwareApp.Previews` + `ContentStore.LoadApps` 解析 `previews`（http(s)、去重、≤5，**lead** 补）；详情页截图条（翻页/计数/悬停放大角标/无图隐藏）、灯箱、分享卡 + 二维码弹窗（复制链接 / 保存 PNG）；图片走 `AppIconCache` 缓存按哈希命名。
- 跳过：Win11 经典右键菜单、Mica/Acrylic、HDR、LightSensor 等 E 项（不移植）。

### 8. 外壳 / 导航 / 首页 / 搜索 / 关于 / 设置（B/F/A → 已对齐）
- **工具分组**：`ToolGroup.Utility` + 导航 `UtilityToolsNav` + `tools-utility` 路由 + `ToolsPage` utility 参数；`image-color / qrcode / markdown` 归 Utility；`procguard`、`autoshutdown` 移入系统工具；`VirtualKeyboardNav` 提升独立一级项（Win7 独有保留）；`ExperimentalNav` 默认隐藏、catalog 非空自动恢复；`VerifyToolNavItems` 三组校验 + 容纳提到一级的工具。
- **首页**：4 行 8 卡（apps/课堂工具、侧边布局/电教指南库、Hub AI/实用工具、系统工具/函数图像、提交/反馈、设置）；「实用工具」卡改 `tools-utility`；代号 Sirius。
- **全局搜索**：Ctrl+K 隧道 KeyDown 聚焦；搜索框宽度 460/360/260/150 自适应并扣左右占用；结果行 Padding 0,7；`SearchHit.AppIcon` 真实图标（无则首字母）；Doc 组名「电教指南库」；撤 `experimental` / `machinecheck` / `uninstall` / `startup` 搜索条目；procguard 改 E711/系统描述；新增 about、tools-utility 条目。
- **标题栏**：加反馈中心按钮（E939）与任务进行按钮/角标并加入 `CaptionInteractiveControls`；撤底部 DownloadsNav（路由保留）。
- **关于页**：应用信息卡真实 App 图标；补作者主页 / 加入群聊；版权卡内开源许可/隐私政策；「文档站点」→「官网」；非官方包 `LicenseInputButton` 始终可见，Active 文案「更换激活码」并直接打开 `ActivationDialog` 刷新状态。
- **设置页**：侧边栏导航组加「快捷应用的位置」下拉（left/top，写 `SidebarPinnedPosition`）；已激活路径改为打开 `ActivationDialog`（可更换激活码）；导航自定义对话框列三组；**lead** 在该下拉变更后调 `ToolSidebarWindow.ApplyModules()` 立即重建侧边栏。
- **导航角标**（lead）：`NavBadges` 表清空（上游 2026-11-20 整套撤下），机制/存档字段保留。
- **版本**：`ShellConfig.ShellVersion="1.2.5"`、csproj Version/AssemblyVersion/FileVersion/InformationalVersion、Launcher csproj、`.iss` DesktopVersion 同步；代号 Sirius。

### 9. 侧边栏：快捷应用独立栏与摆位（B → 已对齐）
- **`ToolSidebarWindow.axaml(.cs)`**：`ExpandedStack` 改两行；工具区改 `BodyArea` Grid + `SoftwarePane/SoftwareScroll/SoftwareStack`；`BuildToolButtons` 把快捷应用磁贴填入 `SoftwareStack`（不再混入 `ToolStack`）；`ApplyBodyLayout()` 由 `ApplyEdgeLayout()` 调用：竖排 left = 应用栏占左列贯穿，竖排 top = 排在工具上方，flat（上下边）= 夹在工具与底排之间；`PlannedSize/ExpandedHeight/ExpandedLimits/ApplyScrollLimit` 适配独立栏；`_toolButtons` 仍统一显隐/尺寸，`ModuleButtonCount` 扣 `pinapp:` 磁贴；网格样式 `BuildGridButtons` 不动。
- **`SidebarLookPage`**：加「快捷应用的位置」下拉，保存后 `ToolSidebarWindow.ApplyModules()` 立即重建。
- **`SidebarAppsPage`**：每张快捷应用卡加「全局热键」TextBox + 保存 / Enter；`HotkeyCombo.TryParse` 校验、应用间查重、清空即清除；保存后 `App.MainWindow?.ApplyHotkeys()` 重新注册并显示冲突。
- 跳过：旧「悬浮窗置顶方式」三档（本地主窗/浮窗仍在使用 `SidebarTopMostMode`，删除影响行为，保留）；上游「工具排列模式 3 列/1 列」（本地网格自定义覆盖）；`SidebarModule.cs` 不改。

### 10. 其他 lead 直做的小项
- **OOBE 草稿 / 断点**：`SettingsStore` 加 `OobeDraftJson` / `OobePendingStep`（ConfigMigration 已列）；`OobeSession.GoTo` 每步翻页存草稿+步骤；`WelcomeWindow` 启动 `LoadDraftOrRestore()` 并按 `OobePendingStep` 直接 `Restore(index)`；用户中途 Close（`!_finished`）保存草稿/步骤、`OobeState` 保持 Pending、亮主窗下次续接；`FinishOobe` 清空草稿断点。
- **截屏编辑窗窄窗收拢**：`SnipEditorWindow` `<820` 隐藏 `TxtCopy/TxtSave/TxtPin/ThicknessText`（`RootGrid.Bounds.Width`，`SizeChanged`/`Loaded` 触发）。
- **MiniTimer / MiniStopwatch 全屏后隐藏调色板**：`Fullscreen_Click` 后 `ToolPaletteWindow.HidePalette()`。
- **WebView2 缺失「不再提示」记忆**：`MainWindow.ShowRuntimeMissingDialogAsync` 读/写 `WebView2MissingChoice`（install/browser 直接按上次选择处理，弹窗内 CheckBox 记住）。
- **`.md` 图标**：复制上游 `Assets/MarkdownFile.ico`（55 KB）；csproj `Content ... CopyToOutputDirectory=PreserveNewest` 到 `app\Assets\`；`ShellMenu` 的 `.md` ProgID `DefaultIcon` 指向它（不存在回退 exe 图标）。
- **AUMID 同步**：`.iss` 快捷方式加 `AppUserModelID: "c1201y.ClassSoftwareHub.Desktop"`（与进程 AUMID 一致）。
- **配置迁移**：`MachineLocalKeys` 加 `LastChangelogVersion`（`WebView2MissingChoice` / `OobeDraftJson` / `OobePendingStep` 原已列）；`SettingsStore` 加 `SidebarPinnedPosition`、`LastChangelogVersion`、`WebView2MissingChoice`、`OobeDraftJson`、`OobePendingStep`。

---

## 二、明确未做 / 保留（平台不可行或有意取舍）

| 项 | 结论 | 原因 |
| --- | --- | --- |
| Bootstrapper（net48 运行时预检壳） | 不移植 | Win7 完整包自包含 .NET 6，无「缺运行时」场景；缺 VC++ 由安装器 `HasVcRuntime` 兜底；不另写启动壳 |
| WinAppRuntime 探测 / MSIX 仓库 | 保留字段不参与 Ready | Win7 无 MSIX/App Runtime（E） |
| Win11 经典右键菜单 / Mica / Acrylic / HDR / LightSensor 自动亮度 | 不动 | Win10/11 专属 API（E） |
| WinRT PDF 正文渲染 / WinRT SpeechSynthesis / WinRT MediaPlayer 发音 | 保持本地替代 | 平台限制（E） |
| 导航 New/Beta 角标 | 表清空，机制保留 | 对齐上游撤下；字段保留免得旧存档报错 |
| 旧「悬浮窗置顶方式」三档 | 保留 | 本地行为仍依赖 `SidebarTopMostMode` |
| 上游「工具排列模式 3 列/1 列」 | 未加 | 本地 `SidebarGridColumns` 自定义已覆盖 |
| 旧工具页 / 旧 Markdown 写作窗 | 保留作退路 | 默认入口已切到工作台；深链/旧页仍在 |
| 窗口布局动画（NavTransitions / DrillIn） | 不补 | 本地无此机制、纯观感（E/F） |
| 窄窗导航面板背景（main） | 不照搬 | Avalonia/FluentAvalonia 主题机制不同，需真机看是否漏底 |
| `Packages\*\LocalCache` | 已删 | 上游撤销（数据安全） |

---

## 三、验证状态

- `dotnet build src\ClassSoftwareHub.Win7.csproj -c Debug`：**0 错误 / 262 警告**（与基线 260 警告同量级，新增多为可空性存量）。
- `dotnet build src\ClassSoftwareHub.Win7.csproj -c Release`：**0 错误 / 2 警告**（`SlideSync/PptBridge.cs` 存量 CS8618）。
- `tests\ClassSoftwareHub.SelfCheck`：Debug/Release 构建 0 错 0 警，运行输出「全部通过。」（exit 0）。
- `ClassSoftwareHub.exe --resource-check --simulate-win7`：**70/70 OK，0 MISSING**。
- 启动烟雾测试（`--simulate-win7 --page=home`、`--page=procguard`，Release + Debug）：主窗口首帧正常、日志无异常；一次旧样例的 6s UI 卡顿与首次启动的 OOBE 停止（当时已跑过 `--oobe-preview`）为环境因素，重启后不复现。0 字面错误。
- 产物 `Assets\MarkdownFile.ico` 已随构建复制到 `bin\...\Assets\`。
- 未做：Win7 SP1 真机运行验证（本机为 Win10/11 内核，无法声称 Win7 已跑通）；`ISCC` 安装包实际编译与 slim 出包验证（本机无 Inno Setup，仅静态核对 `.iss` 语法）；WebView2 109 下 JSXGraph/KaTeX 渲染；截图条/灯箱、便签、侧边栏摆位、OOBE 续接等 UI 交互的实机目测。

---

## 四、后续待办 / 风险提示

- 程序专杀页在首次 `--page=procguard` 启动时曾出现 6.8s UI 卡顿（`ScanCandidates` 只在添加弹窗调用，构造期不调；疑为冷启动 JIT+截图任务导致，重启后不复现，需真机确认）。
- 安装器 slim 清理分支（`DeleteDirContents` / `OldWasFull`）与 CI `-slim` 出包未在本机实测；首次发版前请用 `ISCC /DSlim=1` 跑一次完整包目录覆盖瘦包场景。
- 详情页截图条复用 `AppIconCache` 目录按哈希缓存（8s 超时、与图标缓存共用去重）——如需独立缓存可改 `AppIconCache`。
- 风险清单同实施 agent 回报：侧边栏独立栏在紧凑档 / 横条 / 网格样式下的宽度高度需真机目测；上传取消在卡片重建场景需实测；`MarkdownText` 行内 `HyperlinkButton` 在 Win7 下点击行为需验收。
- 上游 `ToolHostPage` 的 `DenyCors` 与 `NavigationStarting` 已补；`WebSheetHost.CreateAsync` 新增可选 `allowExternalDrop` 参数（默认 true，兼容旧调用）。
