# dv1.2.4 正式版

发布日期：2026-12-12

## 本次修复

这是一个纯修复版本，修复了实机测试中发现的三个问题。

### 1. 「关于」页打不开（必现）

点击导航栏「关于」后，左侧高亮会切换，但内容区纹丝不动，且没有任何错误日志。

**根因**：`AboutPage.axaml` 里写了 `ShowActionIcon="True"`，XAML 编译器生成的代码会直接调用
`SettingsCard.ShowActionIcon` 的 setter；而该属性是 `private set`。运行期抛
`MethodAccessException`，FluentAvalonia 的 `Frame.Navigate` 把异常吞掉并只返回 `false`，
所以表现为「点了没反应」。

### 2. 离开网页工具后，网页一直盖在其他页面上（必现）

进入「函数图像」等网页工具后，再点「首页」或任何别的页：导航高亮正确切换、日志也显示导航成功，
但内容区仍是那块网页。

**根因**：WebView2 装在一个原生 `WS_CHILD` 子窗口里，该子窗口创建时带 `WS_VISIBLE`，
并且始终绘制在父窗口客户区之上。`Hide()` / `SuspendAsync()` 只设置了
`CoreWebView2Controller.IsVisible = false`，从未隐藏这个宿主窗口。

### 3. 浏览器 / 文档里点 `csh://` 链接不跳转

应用已运行时，从外部点 `csh://` 链接，应用会被叫到前台但页面不跳转。

**根因**：第二个进程把链接写进队列转交后，继续走完自己的启动流程，又从命令行取了**同一条链接**
自己处理了一遍；队列文件留在原地直到 30 秒后过期，接收方永远取不到。

## 其它改进

- 网页工具加载期间不再是一片空白，改为显示转圈 + 「正在加载工具…」提示。
- AppData 管理的行控件改为分批渲染，避免慢机器上一帧构造过多控件。
- 修复 `SettingsCard.ShowActionIcon` 的同类可访问性问题（属性注释早已记载该坑，当时只改了字段）。

## 校验

| 文件 | MD5 |
| --- | --- |
| `ClassSoftwareHub-Portable-win7-dv1.2.4.zip` | `5070c748863285a3b348a19ec2a31f79` |

SHA-256：`91a6858d54ddf34d398372d22bced14bba74cc9957a5dbf068dcde79f973a7fb`

## 验证状态

- Release 构建：0 错误
- `SelfCheck` 回归：全部通过
- `--resource-check`：70/70 OK
- 实机测试：48 个页面全部覆盖，163 张截图

> ⚠️ 本地构建未注入官方签名，包内应用会被判定为**社区版**（部分在线功能需要激活）。
