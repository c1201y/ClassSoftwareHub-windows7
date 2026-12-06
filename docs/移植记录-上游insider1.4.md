# 移植记录：上游 dv1.2.3-insider1.4（2026-12-06）

> 基线：本仓库此前对齐到上游 **dv1.2.3-insider1.3**（版本号 1.2.3）。
> 本次把差异复核报告（`docs/Win7与Win10上游功能差异复核-2026-12-06.md`）里的 **A1–A12、B1–B7** 全部移植落地。
> 编译验证：`.NET 6 SDK 6.0.428`，全量重建 → **0 错误**（存量警告为 SlideSync/可空性类，无新增）。
> 冒烟：`ClassSoftwareHub.exe --page=markdown` 启动正常，页面构造无异常。
> ⭐ 前提：用户确认 **Win7 上可装 WebView2 109**（`109.0.1518.x`），网页工具路线照常走。

---

## 1. 网页工具与函数绘图（A1 / A11 / B1 / B2）

| 项 | 内容 | 落地位置 |
| --- | --- | --- |
| **WebTools 随包** | 从上游拷入 `WebTools/function-plot/`（网页版数学实验室：JSXGraph + KaTeX，2.27 MB）与 `WebTools/typedown/`（5.4 MB）；csproj 加 `<Content Include="..\WebTools\**" Exclude="..\WebTools\_superseded-handmade\**">` | `WebTools/`、`src/ClassSoftwareHub.Win7.csproj` |
| **数值分析恢复** | `RefreshAnalysis` 恢复上游 `AddNumericAnalysis`：f′(0)、当前视口定积分、当前视口零点三行读数（本地此前整条删除，`MathSolver` 成死文件）。本地增强：末尾加一句「数值观察依赖当前视口」的说明，避免与闭式结论混淆 | `Pages/FunctionPlotPage.axaml.cs` |
| **KeepsAlive 语义标记** | `ToolCarrier.KeepsAlive("function-plot")` 补上；本地 ToolHostPage 对所有 Web 工具统一「离开挂起、10 分钟闲置才关」（自 dv1.2.2 已有），比上游分档更宽容，方法作语义标记 | `Services/ToolCarrier.cs` |

> 打包断点已通：Rebuild 后 `bin\...\win-x64\WebTools\` 117 文件 10.47 MB，`EntryOf()` 的 BundledRoot 路径真正有货。

## 2. 快捷应用启动链路（A2）

| 项 | 内容 | 落地位置 |
| --- | --- | --- |
| **Pinned 模块** | `SidebarModuleKinds.Pinned` + `pinned-apps` 模块（照上游 insider1.4）；rev8 迁移自动补入老存档 | `Data/SidebarModule.cs`、`Services/SettingsStore.cs` |
| **侧边栏磁贴** | 本地自绘引擎里加磁贴渲染（`AddPinnedTiles`/`BuildPinnedTile`，图标走 `AppIconService.Get`），点击调 `PinnedAppLauncher.Launch`，失败信息经 `ShowConfirmFlyout` 显示；右键「打开 / 移除」 | `Views/ToolSidebarWindow.axaml.cs` |
| **管理页** | 每张卡片加「打开」按钮；`AfterPinnedChanged` 改为安全插入 `pinned-apps`（原「悬空 id」规避注释删除） | `Pages/SidebarAppsPage.axaml.cs` |
| **热键（本地补齐）** | 上游只存了 `SidebarAppHotkeys` 字段没接热键；本地接上：`HotkeyAction.PinnedApp` + 独立 id 段注册 + 触发启动 | `Services/HotkeyService.cs` |

## 3. 投稿预览图上传（A3）

| 项 | 内容 | 落地位置 |
| --- | --- | --- |
| **服务端契约** | `OssPurpose.Preview` + `PreviewPublicOrigin`（`https://api.classsoftwarehub.cn/api/preview?k=…` 回填）+ purpose 参数 "preview" | `Shared/Net/OssUpload.cs` |
| **预检** | `PreviewImageProbe.cs` 整文件照抄（扩展名/文件头/5 MB/8192px/4000 万像素） | `Shared/Net/PreviewImageProbe.cs`（新建） |
| **草稿与提交** | `SubmitDraft.Previews`（最多 5 张）+ `payload["previews"]` + Reset/Save/Load 全链路 | `Views/Submit/SubmitDraft.cs` |
| **UI** | 补充信息页加预览图区块（上传按钮 + 短行列表 + 删除 + 孤儿回收倒计时提示），视觉照上游特批（StackPanel + Border 短行） | `Views/Submit/Steps/SubmitExtraPage.cs` |

## 4. 更新链路三件套（A4 / A5 / A6）

| 项 | 内容 | 落地位置 |
| --- | --- | --- |
| **安装时机** | `UpdateInstallModes.cs`（manual / after-download / on-next-launch，字符串常量防重排）+ 设置字段 | `Services/Updating/UpdateInstallModes.cs`（新建）、`Services/SettingsStore.cs` |
| **启动前安装** | `TryInstallOnNextLaunchAsync()` 照上游 `:759-809`；**本地增强保留**：拉起安装器前先走 MD5/SHA256 复核，坏包删除不执行 | `Services/Updating/UpdateFlow.cs`、`App.axaml.cs` |
| **托盘重挂** | TrayRelaunchFlag 三件套；启动消费后并入 `--minimized` 通路收托盘 | `UpdateFlow.cs`、`App.axaml.cs`、`MainWindow.axaml.cs` |
| **设置 UI** | 「自动下载更新」开关 + 「安装时机」三档下拉（更新分组内） | `Pages/SettingsPage.axaml(.cs)` |
| **自动下载** | 发现新版本不弹窗、直接后台下载（`AutoDownloadUpdate=true` 时） | `MainWindow.axaml.cs` |

> 有意省略：上游的 `UpdateAutoPrefsSeeded` 种默认值迁移（本地从未发布过这两个字段的旧值，不需要记账）。

## 5. 设置页两项（A7 / A8）

| 项 | 内容 | 落地位置 |
| --- | --- | --- |
| **一键清缓存** | `CacheHome.ClearAll()` + `CacheClearResult`；设置页「清除缓存」卡（确认弹窗 → Task.Run → 结果提示） | `Services/CacheHome.cs`、`Pages/SettingsPage.axaml(.cs)` |
| **AI 助手模板** | `HubAiTemplate` + `TemplateSection` 四段预设（通用/课件/解题/代码，文案逐字照上游）；模板切换重建 system 提示并记日志；设置页 Hub AI 分组加下拉 | `Services/HubAi/AiChatService.cs`、`Services/SettingsStore.cs`、`Pages/SettingsPage.axaml(.cs)` |

## 6. Markdown 三窗口并存（A9 / A10 / A11）

| 项 | 内容 | 落地位置 |
| --- | --- | --- |
| **字体字号** | 编辑字体/字号选择（10 款字体按 Win7 自带裁剪：删等线/Cascadia Mono，补 HarmonyOS Sans SC/宋体/楷体/仿宋/新宋体）+ 设置持久化 | `Pages/Tools/MarkdownToolPage.axaml(.cs)`、`Services/SettingsStore.cs` |
| **沉浸窗** | `MarkdownStageWindow`（单例全屏、Esc 退出、PageUp/PageDown 翻页、渲染复用本地 `MarkdownText.Apply`，相对图片按 baseDirectory 补全） | `Views/MarkdownStageWindow.axaml(.cs)`（新建） |
| **Typedown** | 网页编辑器窗口：`TypedownBridge`（三种消息包协议 + diff 重组，剪贴板走 Avalonia `IClipboard`）+ `TypedownWindow`（WebSheetHost 承载，虚拟主机 `csh.typedown`，Ctrl+S 注入，未保存确认）+ 工具页「Typedown」按钮 | `Services/TypedownBridge.cs`、`Views/TypedownWindow.axaml(.cs)`（均新建） |
| **工作台** | `MarkdownPreview`（Markdig 1.6.0 解析 + 外壳只导航一次只换 innerHTML）+ `MarkdownStudioWindow`（原生 TextBox 编辑 + WebView2 预览，视图只有编辑/预览两档，⛔ 不做分栏）+ 工具页「工作台」入口 | `Services/MarkdownPreview.cs`、`Views/MarkdownStudioWindow.axaml(.cs)`（均新建）、csproj 加 Markdig 包 |
| **退出清理** | 主窗退出链路补 `TypedownWindow.CloseForExit()` / `MarkdownStudioWindow.CloseForExit()` | `MainWindow.axaml.cs` |

> 平台适配要点：PDF 导出在两个新窗口都按既有决策退化为 HTML（Win7 打印通路不可靠）；WebView2 SDK 1.0.1587.40 无 `MemoryUsageTargetLevel`，靠 `TrySuspendAsync` 等价兜底。

## 7. 文档库表格渲染（A12）

| 项 | 内容 | 落地位置 |
| --- | --- | --- |
| **四处同改** | `DocBlock`（Table 三 record + DocAlign）、`MarkdownDocParser`（分隔行判据 + TryTableAlignments/SplitTableCells/BuildTable）、`DocView.AddTable`（Avalonia Grid 渲染）、`DocReading`（表格转回竖线行给 AI）—— 上游 AGENTS.md §6.1 的「改解析要同改四处」全齐 | `Services/Docs/*`、`Controls/DocView.cs` |
| **自测** | 临时探针 5 组用例 13/13 PASS：真表格（含 `:---:` 对齐）、`A | B` 不误判、`\|` 转义、AI 阅读路径 | — |

## 8. 授权与外壳（B3 / B4 / B5）

| 项 | 内容 | 落地位置 |
| --- | --- | --- |
| **授权四态** | `LicenseStateKind`（None/DeviceMismatch/Expired/Active）+ `LicenseState` + `ExpiringSoon`（7 天）；关于页按四态显示，`ActivatedAtText` 显示激活时间的本地产品决策保留 | `Services/License/LicenseStore.cs`、`Pages/AboutPage.axaml.cs` |
| **兑换兜底** | 超时 8s → 20s（对齐上游）；服务端未给到期时间按 30 天兜底 | `Services/License/LicenseClient.cs` |
| **右键目标转交** | 新建 `ShellTargetQueue` 文件信箱（30 秒过期）；第二实例把 `--qr/--hash/--color/--md/--ghost` 目标写入队列（在敲唤醒事件**之前**）；主实例唤醒时先 TryTake 开小窗，不把主界面叫到前台 | `Services/ShellTargetQueue.cs`（新建）、`App.axaml.cs` |

## 9. 打包合规（B6 / B7）

| 项 | 内容 | 落地位置 |
| --- | --- | --- |
| **字体许可** | `HarmonyOS_LICENSE.txt` 随产物发出 | csproj `<None Include ... CopyToOutputDirectory>` |
| **版本元信息** | `VersionInfoVersion/Description/Copyright` 补齐；`ShowLanguageDialog=no` + `uilanguage` 不再弹语言选择窗 | `installer/ClassSoftwareHub-Win7.iss` |
| **过期注释** | `sync-legal.mjs` 不存在的说明改准；`DetailPage` 两条 StoreLogo 过期 TODO 清理 | `.iss`、`Pages/DetailPage.axaml(.cs)` |

## 10. 与上游的有意差异（全部有注释落地）

1. 数值分析块末尾多一句「依赖当前视口」说明（上游没有）。
2. 快捷应用热键是**本地补齐**（上游只存字段没接）。
3. `TryInstallOnNextLaunch` 走本地 MD5 复核后才执行安装；省略上游的种默认值迁移。
4. Markdown 三窗口字体清单按 Win7 自带裁剪。
5. 两个新窗口的 PDF 导出退化为 HTML（既有决策）。
6. 工作台预览外壳字体栈去掉 `Segoe UI Variable`（Win7 无）；shell-shim.js 的主站白名单本地本就多一条。
7. 侧边栏 pinned 磁贴进本地按钮流而非独立栏（本地自绘引擎是单列结构，`SidebarPinnedPosition` 三摆位不适用，注释已写取舍）。

## 11. 验证状态

- 全量重建：**0 错误**（`dotnet build -c Debug -t:Rebuild`；存量警告与本次改动无关）。
- 产物核对：`win-x64\WebTools\` 117 文件 10.47 MB；`HarmonyOS_LICENSE.txt` 在产物根。
- 冒烟：`--page=markdown` 启动正常。
- 待真机（不影响编译与启动）：
  1. WebView2 109 上 JSXGraph/KaTeX 的实际渲染效果（`--page=function-plot` 需装运行时实测）。
  2. Typedown 网页前端与桥的完整互操作（开窗 → 输入 → 保存）。
  3. 预览图上传走真实服务端（`/api/preview` 契约）。
  4. 快捷应用磁贴在不同贴边/横竖条下的手感。
