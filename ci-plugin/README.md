# 课件续页（精简）· ClassIsland 插件

ClassSoftwareHub 自带的 **CI 精简版** 课件续页。整份只做一件事：

> 在 ClassIsland 主界面上挂一块小组件，显示 **CSH 当前的课件页码 / 剩余时间 / 放映状态**。

- ❌ 不开独立窗口、不弹窗、不做屏幕边的悬浮卡
- ❌ 不读 PPT、不解析课件、不写台账 —— 这些全在 **ClassSoftwareHub 本体**里
- ✅ 全部数据来自 CSH 的本机 HTTP 接口（`127.0.0.1` 回环，带令牌）

完整版（悬浮卡 + 进度条 + 控制面板）永远只在 CSH 里，两边不会出现"两份同样的卡"。

---

## 一、它是怎么拿到数据的

1. 读 CSH 写在下面的设置文件，拿端口和令牌：

   ```
   %LOCALAPPDATA%\ClassSoftwareHub\slidesync\SyncSettings.json
     ApiPort   （默认 47822，1024~65535 之外会退回默认）
     ApiToken  （CSH 首次启动时随机的 32 位十六进制）
   ```

2. 每 **900ms** 请求一次：

   ```
   GET http://127.0.0.1:{ApiPort}/api/slidesync/status
   X-Api-Token: {ApiToken}
   ```

3. 用到返回里的这几个字段：

   | 字段 | 用途 |
   |---|---|
   | `ok` | CSH 是否在跑；`false` 时组件显示「CSH 未运行」 |
   | `subject` | 科目（CI 课表给的） |
   | `file` | 课件路径；没有科目时用文件名当标题 |
   | `slide` / `total` | 当前页 / 总页数 |
   | `playing` | 是否正在放映 |
   | `lesson.time` | 课次时间（如 `11:45-14:00`） |

CSH 的接口只绑 `127.0.0.1`，且必须带令牌 —— 组件不联网、不外传，别的机器读不到。

---

## 二、安装

### 方式 A：跟着 ClassSoftwareHub 一起装（推荐）

CSH 启动时会自己检查：

1. 找得到 ClassIsland（注册表 / 常见安装路径 / 手动指定过的目录）
2. `data\Plugins\ClassSoftwareHub.CiWidget\` 不存在 → 把随包带的
   `ci-widget\ClassSoftwareHub.CiWidget.cipx` 解进去
3. 日志里能看到：`[classisland] 精简版插件已安装｜...`

> 装了 CSH 但没装 CI 的机器，这一步直接跳过，不会报错。

### 方式 B：手动装

1. 把 `ClassSoftwareHub.CiWidget.cipx` 后缀改成 `.zip` 解开
2. 整个文件夹放进 ClassIsland 的 `data\Plugins\ClassSoftwareHub.CiWidget\`
3. 重启 ClassIsland

### 装完还需要一步：把它加到主界面

CI 重启后在 **主界面 → 编辑模式 → 组件** 里能找到「课件续页」，拖到任意一行即可。

---

## 三、运行环境

| 项 | 要求 |
|---|---|
| ClassIsland | 2.1.x（插件声明 `apiVersion: 2.0.0.0`，SDK 2.1.0.1 编译） |
| .NET | 需要 **Microsoft.WindowsDesktop / .NET 8** 桌面运行时（CI 自己也是 net8，一般已经具备） |
| CSH | 需要 CSH 正在运行，否则组件显示「CSH 未运行」 |

如果 CI 起不来这个插件，先看 CI 日志：

```
data\Logs\log-*.log
  搜 "ClassSoftwareHub.CiWidget" 或 "插件加载失败"
```

常见原因：

- `Unrecognized Guid format` —— `manifest.yml` 的 `id` 被改坏了（必须是纯 ASCII，大小写敏感）
- `FileNotFoundException: System.Text.Json` —— 插件包混进了宿主自带的程序集，重新用 `ci-plugin\` 里的工程编译打包即可（工程刻意不引 `System.Text.Json`）
- 组件显示「CSH 未运行」—— CSH 没开，或 `SyncSettings.json` 里的端口/令牌对不上（重启 CSH 会重写）

---

## 四、和完整版的关系

| | CSH 本体 | 这个精简版 |
|---|---|---|
| 悬浮卡 / 进度条 | ✅ | ❌ |
| 控制面板（课件库、历史、台账） | ✅ | ❌ |
| 页码来源 | 自己扫 PPT（PptBridge / WPS / Seewo） | 问 CSH |
| 台账存储 | `data\Config\Plugins\ClassSlideSync.Plugin` | 不写 |

同一台机器上**只装精简版**就够了；完整版 `ClassSlideSync.Plugin` 如果也想留着看历史，
把它从 `data\Plugins\` 挪到 `data\Plugins-disabled\`（程序停用、台账目录不动），CSH 依然能读到历史。

---

## 五、目录结构

```
ci-plugin/
  ClassSoftwareHub.CiWidget.csproj   net8.0-windows 类库（Avalonia 组件，无 WPF）
  manifest.yml                       CI 插件清单：id / name / entranceAssembly / version / apiVersion
  Plugin.cs                          入口：services.AddComponent<ResumeComponent>()
  ResumeComponent.cs                 组件本体：Avalonia 控件，900ms 轮询 CSH 接口
  CshClient.cs                       读 SyncSettings.json + 调 /api/slidesync/status
  README.md                          本文
```

---

## 六、自己打包

```powershell
cd ci-plugin
dotnet build ClassSoftwareHub.CiWidget.csproj -c Release

# 组包：dll + deps.json + runtimeconfig.json + manifest.yml + icon.png
$out = "bin/Release/net8.0-windows"
Compress-Archive -Path "$out/*.dll","$out/*.json","manifest.yml","icon.png" `
                 -DestinationPath ClassSoftwareHub.CiWidget.cipx -Force
```

产物放进 CSH 的 `assets\ci-widget\`，CSH 下次启动就会用它装机。

---

## 七、可调项（想改的话都在 `ResumeComponent.cs` 里）

| 项 | 位置 |
|---|---|
| 轮询间隔 | `_timer.Interval`（默认 900ms） |
| 卡片内边距 / 圆角 | `new Border { Padding = ..., CornerRadius = ... }` |
| 字号 | `_title.FontSize` / `_page.FontSize` / `_state.FontSize` |
| 标题回退顺序 | `CshClient.Snapshot.Title`（科目 → 文件名 → 「课件续页」） |

许可证：与 ClassSoftwareHub 一致（GPL-3.0）。
