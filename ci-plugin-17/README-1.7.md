# 课件续页（精简）· ClassIsland **1.7** 专用版

这是 `ci-plugin/` 那份的 **1.7 移植**。

## 为什么要有两份

| | ClassIsland 1.x（1.5 / 1.6 / 1.7） | ClassIsland 2.x（2.1.x） |
|---|---|---|
| UI 框架 | **WPF**（`MaterialDesignThemes` 4.8、`H.NotifyIcon.Wpf`） | **Avalonia** 11.3 |
| 插件 SDK | `ClassIsland.PluginSdk` **1.7.0.1** | `ClassIsland.PluginSdk` **2.1.0.1** |
| `apiVersion` | `1.0.0.0` | `2.0.0.0` |
| 目标框架 | `net8.0-windows` + `UseWPF` | `net8.0-windows`（Avalonia） |

两边的 `ComponentBase` 一个是 WPF `UserControl`、一个是 Avalonia `UserControl`，
所以界面必须各写一份；**`CshClient.cs`（HTTP + 解析）两边共用同一份源码**。

## 功能（和 2.x 版一模一样）

- 只在 ClassIsland 主界面挂一个组件：强调竖条（用 CSH 接口返回的 `appearance.accent`）+ 大页码 + 科目 + `共 N 页 · 课次时间 · 放映中/等待放映`
- 不开窗口、不弹窗、不做悬浮卡；不读 PPT、不写台账
- 900ms 轮询 CSH：

```
%LOCALAPPDATA%\ClassSoftwareHub\slidesync\SyncSettings.json → ApiPort / ApiToken
GET http://127.0.0.1:{ApiPort}/api/slidesync/status   X-Api-Token: {ApiToken}
```

## 安装

**随 CSH 自动装（推荐）**：CSH 检测到 CI 主版本是 **1.** 时，会优先用
`ci-widget\ClassSoftwareHub.CiWidget.1.7.cipx` 装进 `data\Plugins\ClassSoftwareHub.CiWidget\`
（2.x 则用不带后缀的那个包）。

**手动装**：把 `.cipx` 改名 `.zip` 解开，整个文件夹放到 ClassIsland 的
`data\Plugins\ClassSoftwareHub.CiWidget\`，重启 CI。

装完在 **主界面 → 编辑模式 → 组件** 里把「课件续页」拖到任意一行。

## 运行环境

| 项 | 要求 |
|---|---|
| ClassIsland | 1.5 ~ 1.7（`apiVersion: 1.0.0.0`） |
| .NET | .NET 8 桌面运行时（CI 1.7 本身就跑在 net8 上） |
| CSH | 需要正在运行，否则组件显示「CSH 未运行」 |

## 已知差异（同 2.x 版）

- 主题跟随：1.7 没有统一的主题枚举可读，深/浅色是**看主窗口背景亮度猜的**，深色主题下如果颜色不对，改 `ResumeComponent.IsDark()`
- 组件宽度由 CI 1.7 的布局决定；卡片本身透明无描边，底色交给 CI

## 打包

```powershell
cd ci-plugin-17
dotnet build ClassSoftwareHub.CiWidget.csproj -c Release
# 产物：dll + deps.json + runtimeconfig.json + manifest.yml(+icon.png)
# 压成 zip 后改名 .cipx，放到 CSH 的 assets\ci-widget\ClassSoftwareHub.CiWidget.1.7.cipx
```

许可证：GPL-3.0（与 ClassSoftwareHub 一致）
