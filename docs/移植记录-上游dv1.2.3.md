# 移植记录：上游 dv1.2.3-insider1.1 / 1.2 / 1.3

> 基线：本仓库此前已移植到上游 **dv1.2.2**（提交 `657411b`）。
> 本次对齐到上游 **dv1.2.3-insider1.3**（上游 `main`，2026-11-30）。
> 编译验证：`.NET 6 SDK 6.0.428`，干净全量重建 → **0 错误**，新增文件**零警告**。
> 发布产物：`dist/ClassSoftwareHub-Portable-win7-dv1.2.3.zip`（89.8 MB，已实测启动）。

---

## 0. 关于「目录 Low 完整性级别导致托盘挂不上」

**已定位并修复根因。**

排查发现 `D:\classsoftwarehub-Windows7` 整个目录树带着
`Mandatory Label\Low Mandatory Level:(OI)(CI)(NW)` —— 新文件全部继承 **Low IL**。

Windows 的 UIPI 规则：Low 完整性进程**不能**向 Medium 进程（`explorer.exe`）发窗口消息、
也不能注册 Shell_NotifyIcon。表现就是「应用能跑，但系统托盘里什么都没有」，
且 `Shell_NotifyIcon` 返回失败却不会在界面上报错。

**修复**：

```powershell
icacls "D:\classsoftwarehub-Windows7" /setintegritylevel Medium /T /C
```

1335 个对象已全部改为 Medium。修复后复查：

- 源码树目录 → Medium
- `dist` 下发布包 exe / dll → 默认 Medium（无 Low 标签）
- 新建文件 / 新建目录 → 自动继承 Medium

> ⚠️ 换机器或重克隆仓库后如果又出现托盘挂不上，**先跑一次上面那条命令**，
> 用 `icacls <目录>` 看有没有 `Mandatory Label\Low` 那一行。

---

## 1. 新增功能（全部可用）

| 功能 | 上游版本 | 落地位置 |
| --- | --- | --- |
| **Markdown 写作** | insider1.1 / 1.2 | `Pages/Tools/MarkdownToolPage.axaml(.cs)`、`Views/MarkdownWindow.axaml(.cs)`、`Core/MarkdownExport.cs` |
| **二维码分享** | insider1.1 | `Pages/Tools/QrCodeToolPage.axaml(.cs)`、`Views/QrShareWindow.axaml(.cs)`、`Services/QrCodeImage.cs`、`Services/QrFileShareServer.cs` |
| **.NET 环境** | insider1.1 | `Pages/Tools/DotNetPage.axaml(.cs)`、`Services/DotNetEnvironment.cs` |
| **自由视角** | insider1.2 | `Views/FreeViewWindow.axaml(.cs)` |
| **全局快捷键** | insider1.2 | `Services/HotkeyService.cs` + `MainWindow.InitHotkeys/ApplyHotkeys` + 设置页「全局快捷键」组 |
| **资源管理器右键菜单** | insider1.1 / 1.2 | `Services/ShellMenu.cs` + `App.ScheduleShellMenuEntry` + 设置页开关 + `--qr/--hash/--color/--md/--ghost` 命令行入口 |
| **应用直接添加** | insider1.1 | `Services/InstalledAppScanner.cs`、`Services/PinnedAppLauncher.cs`、`Views/AppPickerWindow.axaml(.cs)` |
| **应用扩展（快捷应用管理）** | insider1.1 | `Pages/SidebarLayoutPage` 新增「应用扩展」分区（真实图标 + 编辑参数 + 移除） |
| **CNEL 电教委员指南源** | insider1.2 | `Services/Docs/CnelDocs.cs`、`Services/Docs/HtmlMarkdown.cs`、`DocLibrary.SyncCnelAsync/EnsureCnelArticleAsync`、`DocLibraryPage` 来源切换 |
| **星海窗** | insider1.1 | `Views/AboutAmbientWindow.axaml(.cs)` + 关于页「星海」入口（分层星点 + 流星 + 连点星球看版本） |
| **设置迁移** | insider1.1 | `Services/ConfigMigration.cs`、`Views/MigrationWindow.axaml(.cs)` + 设置页「诊断 → 设置迁移」 |
| **电教指南库改名** | insider1.2 | 页面标题 / 导航项 / 搜索索引 / 首页卡片 |
| **首页改版** | insider1.2 | 撤下「教室喊话」「实验性功能」卡片，新增「电教指南库」「实用工具」 |
| **导航面板收窄** | insider1.1 | `ShellPage.axaml` `OpenPaneLength` 296 → 272 |
| **Markdown 图片渲染** | insider1.1 | `Core/MarkdownText.cs` 新增 `TryImage` / `BuildImage` |
| **托盘菜单扩展** | insider1.3 | `MainWindow.InitTray` + `OnTrayCommand`：Markdown 写作 / 文件快搜 / 截屏贴图 / 自由视角 / 放大镜 / 二维码直接可从托盘打开 |
| **.md 文件关联** | insider1.3 | `Services/ShellMenu.RegisterMarkdownAssociation`：注册 ProgID + OpenWithProgids + Capabilities，双击与「打开方式」都能用本应用打开 .md |
| **显示器信息** | insider1.3 | `Services/DisplayCapabilities.cs` + 设置页「显示器」一行（缩放 / 分辨率 / 色域） |
| **自由视角触屏工具栏** | insider1.3 | `Views/FreeViewWindow`：放大 / 缩小 / 还原 / 退出四颗大按钮，检测到触屏才显示 |

## 2. 修复项

| 修复（用户能感知的症状） | 上游版本 | 落地位置 |
| --- | --- | --- |
| 电脑睡眠 / 卡顿后错过时间点，专杀当天不再执行 | insider1.2 | `Data/TimePointMatcher.cs`、`ProcessGuard`、`EasiNoteGuard` |
| 倒计时切到别的页面后到点不响 | insider1.2 | `Services/ClassroomTimer.cs`、`TimerToolPage` |
| 设置文件损坏后全部设置丢失 | insider1.2 | `SettingsStore.TryRestoreFromBackup()` 从 `.bak` 恢复 |
| 改计算机名 / 系统更新后授权失效 | insider1.2 | `DeviceFingerprint` 去掉易变信号 + `Matches()` 新旧值都认 |
| 清单里单个文件 404 导致整轮同步失败 | insider1.2 | `GithubContentSync` 跳过并继续 |
| 同步中断留下半截 JSON，清单读不出来 | insider1.2 | 同上，改 `.part` 原子替换 |

## 3. 核对后确认本地已有等价实现（无需移植）

文件快搜、存储线路换票、下载空闲看门狗（45 秒切线路）、托盘 explorer 重启重挂、
初次配置三态可中断、关于页授权状态、下载多路测速。

## 4. 与上游的差异（有意为之，不是欠账）

### 4.1 Markdown 编辑区不做语法着色

上游用 `RichEditBox` 做写作面并靠 RichEdit 字符格式逐行着色。Avalonia 的 `TextBox` 是纯文本、
没有字符格式能力，所以本移植用等宽字体 + 右侧预览呈现代替。
硬用 TextBox 模拟着色会搅坏撤销栈。**其余功能全部保留**：分栏拖动、三种视图、
查找替换、格式工具条、导出文本 / HTML / PDF。

PDF 导出在 Win7 上退化为 HTML 导出并在界面明说（WebView2 运行时止于 109.x，打印通路不可靠）。

### 4.2 侧边布局保留单页结构

上游把 `SidebarLayoutPage`（5628 行）拆成「侧边布局 / 应用扩展 / 个性化选项 / 侧边栏工具」四页。
本移植保留单页，把「应用扩展」作为新分区加进去 —— **功能一致**，不冒险重构 2243 行稳定代码。

### 4.3 「任务进行」仍在导航栏

上游把它移进标题栏并加角标。本地导航项工作正常，属纯结构调整，本次未改。

### 4.4 工具版式统一

二维码页已按新版式（设置卡 + 顶部模式切换）实现；选号 / 时钟 / 图片取色三页仍是旧版式。
纯视觉差异，功能不受影响。

### 4.5 Markdown 编辑区光标（insider1.3 未移植）

上游把编辑栏包进 `ProtectedCursor = IBeam` 的 Grid 子类，修的是 WinUI `RichEditBox`
用 Margin 留白后「鼠标移到留白上变箭头」的问题。Avalonia 的 `TextBox` 光标由控件自身管理、
不存在这个边界问题，**这项改动在本地没有对应症状，故未移植**。

### 4.6 侧边栏反射启动器（insider1.3 未移植）

上游修了一个反射 bug：查 `Show()` 时用 `types: Type.EmptyTypes` 不认可选参数，
导致 `Show(string? path = null)` 这类窗口点不开。本地侧边栏走的是
`WindowTool` 字符串硬编码分支（不是反射），**不存在这个缺陷**，故不引入那套启动器。

### 4.7 Win11 经典右键菜单开关（insider1.3 未移植）

上游加了 `ClassicShellMenu` 开关，改 `HKCU\Software\Classes\CLSID\{86ca1aa0-…}\InprocServer32`
让 Win11 恢复 Win10 样式右键菜单。**这是 Win11 专有行为**：Win7 与 Win10 的资源管理器
本来就是经典菜单，改了反而异常。本仓库的目标平台是 Win7，故不移植。

## 5. 移植契约遵循与踩坑表

全部按 `src/PORTING.md`：`Page` → `Platform.PageBase`；`DispatcherQueue` → `Dispatcher.UIThread`；
`ThemeResource` → `DynamicResource`；图标码位原样照抄；命名空间 `ClassSoftwareHub.Desktop.*`。

### 5.1 C# 语言版本（`LangVersion` 固定 10）

| C# 11 特性 | 症状 | 改写方式 |
| --- | --- | --- |
| 原始字符串 `"""…"""` | `CS8652` | 常规字符串 + `string.Join` 逐行拼接 |
| 必需成员 `required` | `CS8652` / `CS0656` | 普通 `init` 属性 + 默认值 |
| `JsonNode.DeepClone()` | `CS1061` | `JsonNode.Parse(node.ToJsonString())` |

### 5.2 Avalonia API 差异

| WinUI | Avalonia | 症状 |
| --- | --- | --- |
| `AllowDrop` / `DragOver` / `Drop` 直挂控件 | `DragDrop.*` 附加属性 | `AVLN2000` |
| `TextBox.PlaceholderText` | `Watermark` | `AVLN2000` |
| `TextBox.ScrollViewer.*ScrollBarVisibility` | 不适用 | `AVLN2000` |
| `Grid.Padding` | 用 `Margin` | `AVLN2000` |
| `<ColumnDefinition x:Name>` | **不生成字段**，用 `Grid.ColumnDefinitions[i]` | `CS0103` |
| `<TransformGroup>` 子项 `x:Name` | **不生成字段**，变换对象代码里建 | `CS0103` |
| `MenuFlyout` 里 `<RadioMenuItem>` | 用 `<MenuItem ToggleType="Radio">`，且**不生成字段** | `CS0246` / `CS0103` |
| `Border.PointerCaptureLost` | 无此事件，靠 `PointerReleased` 收尾 | `AVLN3000` |
| `PointerPressed` 处理器参数 | 必须 `PointerPressedEventArgs`（`PointerEventArgs` 不行） | `AVLN3000` |
| `IPointer.PointerId`（uint） | `IPointer.Id`（int） | `CS1503` |
| `Ellipse` / `Line` 命名空间 | `Avalonia.Controls.Shapes` | `CS0234` |
| 静态 `Show()` 遮蔽 `Window.Show()` | 需 `public static new void Show()`；实例显示走内部转发 | `CS0176` / `CS0114` |

## 6. 怎么验证

```powershell
# 编译
$env:DOTNET_ROOT="C:\Users\Administrator\.dotnet6"
& "$env:DOTNET_ROOT\dotnet.exe" build src\ClassSoftwareHub.Win7.csproj -c Debug

# 直接落到某个新页面（工具 id 反查）
.\src\bin\Debug\net6.0-windows7.0\win-x64\ClassSoftwareHub.exe --page=qrcode
.\src\bin\Debug\net6.0-windows7.0\win-x64\ClassSoftwareHub.exe --page=markdown
.\src\bin\Debug\net6.0-windows7.0\win-x64\ClassSoftwareHub.exe --page=dotnet-env

# 右键菜单入口（需先在 设置 → 窗口 → 资源管理器右键菜单 打开）
.\src\bin\Debug\net6.0-windows7.0\win-x64\ClassSoftwareHub.exe --qr "C:\some\file.zip"
```

## 7. 发布包说明

产物：`dist\ClassSoftwareHub-Portable-win7-dv1.2.3.zip`（89.8 MB）

- 解压即用，双击根目录 `ClassSoftwareHub.exe`。
- **本包未带构建签名**（`-SkipLicenseStamp`），会被判定为社区版、在线服务要求激活。
  正式发版需要 `$env:CSH_BUILD_SECRET` 后用 `tools\make-build-stamp.ps1` 生成签名再打包。
- 解压到任何正常目录即可（C:\ / D:\ 根目录、桌面、Program Files）。
  如果解压到某个体检后被标成 Low 完整性级别的目录，托盘会挂不上 —— 见 §0。

## 8. 自检工程的已知环境限制

`tests/ClassSoftwareHub.SelfCheck` 的全部**逻辑断言均通过**；末尾 `CheckElevatedArtifact` 一项失败，
原因是当前环境的 .NET 子进程被拒绝写 `%TEMP%`（同一最小复现程序同样失败，PowerShell 则可读写同一目录）。
与本次移植无关（`Services/ElevatedArtifact.cs` 未被改动）。
