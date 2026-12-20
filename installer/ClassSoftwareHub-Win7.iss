; ══════════════════════════════════════════════════════════════════════
;  ClassSoftwareHub · Windows 7 移植版 — Inno Setup 6 安装脚本
;
;  编译（在工程根目录）：
;    & "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe" installer\ClassSoftwareHub-Win7.iss
;    （版本号默认取下面的 DesktopVersion；临时覆盖就加 /DDesktopVersion=1.0.0-insider1.1）
;
;  产物：dist\installer\ClassSoftwareHub-Setup-win7-dv<DesktopVersion>.exe
;
;  与 WinUI 版（另一个仓库 ClassSoftwareHub-Desktop 的 installer\ClassSoftwareHub.iss）的关系
;  —— 两版是**同机可共存**的两个产品：
;   · 安装形状不同：本版装的是「启动器 + app 子目录」两层（和便携版同构），
;     所以以后换版本只覆盖 app\ 就行，启动器和快捷方式永远有效。
;   · AppId 不同：Inno 靠 AppId 认亲，两版用不同的 GUID，才不会把对方当成"自己的旧版本"。
;   · 目录不同：默认装到 ...\Programs\ClassSoftwareHub-Win7，避免在同机上跟 WinUI 版抢文件。
;   · 系统底线不同：本版要求 Windows 7 SP1（.NET 6 在 Win7 上就要求 SP1），
;     而 WinUI 版要求 Windows 10 1809。检查逻辑见下面 [Code] 段。
;
;  ⚠️ 更新器按「文件名里含 setup」来认包：文件名必须含 Setup（本脚本的 OutputBaseFilename 已满足）。
;     本仓库是 Win7 版自己的独立仓库，tag 形如 dv1.0.0，不带任何前缀。
; ══════════════════════════════════════════════════════════════════════

; ⚠️ 唯一的版本号来源，必须和 Core/ShellConfig.cs 的 ShellVersion 一字不差（写在这里时**不带** dv 前缀）
#ifndef DesktopVersion
  #define DesktopVersion "1.2.5"
#endif

; ── 双轨打包（自上游 insider1.5 移植，2026-12-07）──────────────────────
; 同一个版本可出两份安装包：
;   · 含运行时（默认）  —— 自包含 .NET 6 桌面运行时，新机器直接能跑，体积大
;   · 不含运行时（slim）—— 依赖机器上已装的 .NET 6 桌面运行时，
;                          给老用户升级用，体积小得多
; 用法：
;   ISCC installer\ClassSoftwareHub-Win7.iss
;   ISCC installer\ClassSoftwareHub-Win7.iss /DPayloadDir=..\dist\win7\app-slim /DSlim=1
; 产物名按 OutputSuffix 区分；更新器按文件名里的 -slim 识别（SlimPackageGate / IsSlim）。
#ifndef PayloadDir
   #ifdef Slim
      #define PayloadDir "..\dist\win7\app-slim"
   #else
      #define PayloadDir "..\dist\win7\app"
   #endif
#endif
#ifndef OutputSuffix
   #ifdef Slim
      #define OutputSuffix "-slim"
   #else
      #define OutputSuffix ""
   #endif
#endif

#define AppName "ClassSoftwareHub"
#define AppExeName "ClassSoftwareHub.exe"
#define AppSite "https://classsoftwarehub.us.ci"

[Setup]
; ⚠️ 这个 GUID 是「同一款软件」的标识，升级/回滚靠它认亲。
;    **本版有自己的 GUID，刻意与 WinUI 版不同** —— 两版是不同的产品线，不能互认。
AppId={{C4E7B2A1-6D38-4F5C-9A17-0E8B3D5C7F42}
AppName={#AppName}
AppVersion={#DesktopVersion}
AppVerName={#AppName} dv{#DesktopVersion} (Windows 7)
AppPublisher={#AppName}
AppPublisherURL={#AppSite}
AppSupportURL={#AppSite}
; 版本元信息随包（自上游 insider1.4 对齐，2026-12-06）：exe 属性页不再是空白
VersionInfoVersion={#DesktopVersion}.0
VersionInfoDescription={#AppName} 桌面客户端（Windows 7 移植版）
VersionInfoCopyright=Copyright © 2026 椰汁. All rights reserved.
; 不弹语言选择窗：直接按系统 UI 语言选（上游同款，中文环境不会再多一步）
ShowLanguageDialog=no
LanguageDetectionMethod=uilanguage
DefaultDirName={localappdata}\Programs\{#AppName}-Win7
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
DisableDirPage=no
AllowNoIcons=yes
PrivilegesRequired=lowest
OutputDir=..\dist\installer
OutputBaseFilename=ClassSoftwareHub-Setup-win7-dv{#DesktopVersion}{#OutputSuffix}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
SetupIconFile=..\Assets\AppIcon.ico
UninstallDisplayIcon={app}\{#AppExeName}
UninstallDisplayName={#AppName} dv{#DesktopVersion} (Windows 7)
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible

; ── 安装时展示三份条款（用户协议 / 隐私政策 / 免责声明）────────────────────
; 内容与站点同源：站点仓库根目录 `法律文本.ts` ⇒ 桌面端设置页「条款与声明」用的
; Data/LegalDocs.cs、以及**这一页**用的 installer/Legal.rtf，都源自同一份站点文本。
;   ⇒ 要改条款：改站点那份 TS 后重新导出 Legal.rtf（本仓库没有上游的
;     tools/sync-legal.mjs，导出脚本在站点侧）。⛔ 别手改 Legal.rtf。
;
; ⚠️ 用 RTF 而不是 txt：Inno 的**纯文本**许可文件「不会自动换行」，得自己按列硬换行，
;    中文按字符算宽度更是一团糟；RTF 交给 RichEdit 排版，自带换行与字体。
;    （生成物里的中文全走 \uNNNN? 转义 ⇒ 文件本身是纯 ASCII，没有编码问题。）
; ⚠️ 静默安装（更新器用的 /SP- /SILENT …）会**跳过许可页并视为已接受**，
;    所以升级流程不会被这一页打断。
LicenseFile=Legal.rtf
; ⚠️ 这里**故意不设 AppMutex**（理由与 WinUI 版一致）：Inno 一启动就查 Mutex，
;    查到应用还在跑就直接拒装，而那个框会被 /SUPPRESSMSGBOXES 自动按「取消」
;    → 静默更新变成"什么都没发生"。改由 [Code] PrepareToInstall 自己 taskkill。
CloseApplications=yes
RestartApplications=no
; ⚠️ MinVersion 故意留 6.1：系统版本由 [Code] 自己判，这样不够格时能弹出「打开网页版」的按钮
MinVersion=6.1sp1

[Languages]
Name: "chinese"; MessagesFile: "ChineseSimplified.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"

[Files]
; ── 两层结构：根目录只有启动器，应用本体在 app\ 下（与便携版一致）──
Source: "..\dist\win7\ClassSoftwareHub.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#PayloadDir}\*"; DestDir: "{app}\app"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
; 快捷方式指向**启动器**：路径永远不变，以后更新只换 app\ 子目录
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\{#AppExeName}"; AppUserModelID: "c1201y.ClassSoftwareHub.Desktop"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExeName}"; Tasks: desktopicon; AppUserModelID: "c1201y.ClassSoftwareHub.Desktop"

[Run]
; 装完自动拉起应用（交互安装、应用内更新的静默安装都算）。
Filename: "{app}\{#AppExeName}"; Description: "{cm:LaunchProgram,{#AppName}}"; Flags: nowait

; ══════════════════════════════════════════════════════════════════════
;  兜底逻辑（[Code]）
;   · 系统低于 Windows 7 SP1 → 不给装，并给一个「打开网页版」的去处
;     （.NET 6 在 Win7 上要求 SP1，这是硬门槛，没法绕）
;   · 缺 WebView2 运行时 → 只**提示**，不自动下载：
;     Win7 上 WebView2 运行时止于 109.x，官方 bootstrapper 拉的是新版、装了也用不了
;     → 自动装反而制造"装完了还是不行"的困惑。给下载页链接，让用户自己判断。
;   · .NET 6：我们是**自包含**发布（self-contained），目标机不用另装，无需兜底。
; ══════════════════════════════════════════════════════════════════════

[Code]

const
  WebUrl = '{#AppSite}';
  WebView2Page = 'https://developer.microsoft.com/microsoft-edge/webview2/#download-section';
  // .NET 6 在 Windows 7 上的硬前提补丁。
  //   KB3063858 是微软官方文档列给 .NET 6 / Win7 的那一项；它提供 kernel32 的
  //   SetDefaultDllDirectories / AddDllDirectory 等 API，早期版本号是 KB2533623
  //   （该补丁已并入后续累积更新，单独下载已下架）。
  //   两个都指向微软更新目录，用搜索页而不是直链 —— 直链随月度汇总包失效。
  KbUpdatePage = 'https://www.catalog.update.microsoft.com/Search.aspx?q=KB3063858';
  // WebView2 运行时在注册表里的固定 GUID
  WebView2Client = '{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}';
  // 本应用 AppId（与 [Setup] 里的 AppId 一字不差；用于判断是不是升级、找卸载键）
  AppIdGuid = '{C4E7B2A1-6D38-4F5C-9A17-0E8B3D5C7F42}';

/// <summary>应用的单实例 Mutex 还在不在（在 = 旧版本还跑着）。</summary>
function AppIsRunning(): Boolean;
begin
  Result := CheckForMutexes('{#AppName}.Desktop.SingleInstance');
end;

/// <summary>递归清空目录内容（保留目录本身）。删除失败返回 False。</summary>
/// <remarks>
/// 边枚举边删除时，FindNext 在部分系统上可能跳过条目 —— 所以外层按「本轮删掉过就再扫一遍」循环，
/// 直到一轮里没有任何改动为止（失败时 RemovedAny=False 自然结束，不会空转）。
/// 自上游 main（2026-12-15）移植：瘦包覆盖完整包时清掉旧的自包含运行时残留，见 PrepareToInstall。
/// </remarks>
function DeleteDirContents(const Dir: String): Boolean;
var
  FindRec: TFindRec;
  Item: String;
  RemovedAny: Boolean;
begin
  Result := True;
  repeat
    RemovedAny := False;
    if not FindFirst(AddBackslash(Dir) + '*', FindRec) then
      Exit;
    try
      repeat
        if (FindRec.Name <> '.') and (FindRec.Name <> '..') then
        begin
          Item := AddBackslash(Dir) + FindRec.Name;
          if (FindRec.Attributes and FILE_ATTRIBUTE_DIRECTORY) <> 0 then
          begin
            if DeleteDirContents(Item) then
            begin
              if RemoveDir(Item) then
                RemovedAny := True
              else
                Result := False;
            end
            else
              Result := False;
          end
          else if DeleteFile(Item) then
            RemovedAny := True
          else
            Result := False;
        end;
      until not FindNext(FindRec);
    finally
      FindClose(FindRec);
    end;
  until not RemovedAny;
end;

/// <summary>
/// 安装前把还在运行的旧版本关掉；瘦包覆盖完整包时顺带清掉旧的自包含运行时残留。
///
/// 为什么非自己动手不可（与 WinUI 版同因，2026-10-01 实测）：
///   ① 客户端的"关闭窗口"默认是收进托盘，进程不退；
///   ② 这段客户端代码早就发到用户机器上了、改不了，能改的只有这份安装脚本；
///   ③ 原先靠 AppMutex 拦（已从 [Setup] 移除）→ 弹框被 /SUPPRESSMSGBOXES 自动取消 → 静默失败；
///   ④ 也不能指望 /CLOSEAPPLICATIONS：它走 Restart Manager 发 WM_CLOSE，
///      而本应用把 WM_CLOSE 吞去收托盘了 → RM 永远关不掉它。
///   所以：先 `taskkill`（不带 /F）礼貌请一次，还不退就强杀。
///   应用无未保存状态、设置即时落盘，被杀不丢数据；[Run] 段随后会把它拉起来。
///
/// 瘦包覆盖完整包（自上游 main 2026-12-15 移植）：完整包是自包含的，目录里有 coreclr.dll 等一套运行时；
/// 瘦包不带这些文件，而 Inno 的 [Files] 只覆盖同名文件、不删除旧文件 —— 不清理就会变成
/// "自称依赖全局 .NET、却躺着一套自包含运行时"的混装目录，启动直接失败（apphost 弹英文报错）。
/// 所以先记下"原目录是完整包"，杀掉旧进程后清空本应用目录再复制瘦包。
/// ⚠️ Win7 版同为「启动器（根目录）+ app 子目录」两层：根目录只有启动器，旧运行时都在 app\ 下，
///    所以这里清的是 {app}\app，根目录的启动器不删（它就是 {app}\{#AppExeName}，清掉会连
///    自己的文件/快捷方式目标一起没了；且瘦包与完整包的启动器是同一个，不需要换）。
/// </summary>
function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  R: Integer;
  #ifdef Slim
  OldWasFull: Boolean;
  #endif
begin
  Result := '';

  // 瘦包不能装进「已经装了完整包」的目录（2026-12-11）—— 2026-12-15 按上游 main 改为"清掉再装"。
  // ⚠️ 上游记的是 {app}\coreclr.dll；本版两层结构，运行时在 {app}\app 下。
  #ifdef Slim
  OldWasFull := FileExists(AddBackslash(WizardDirValue) + 'app\coreclr.dll');
  #endif

  if AppIsRunning() then
  begin
    if not WizardSilent() then
    begin
      if MsgBox('检测到 {#AppName} 正在运行，安装前需要先关闭它。' + #13#10 + #13#10 +
                '是否继续？', mbConfirmation, MB_YESNO) = IDNO then
      begin
        Result := '安装已取消：请先关闭 {#AppName} 再运行安装程序。';
        Exit;
      end;
    end;

    // ① 先好好请一次
    Exec('cmd.exe', '/c taskkill /IM {#AppExeName}', '', SW_HIDE, ewWaitUntilTerminated, R);
    Sleep(1500);

    // ② 还不退就强杀
    if AppIsRunning() then
    begin
      Exec('cmd.exe', '/c taskkill /F /IM {#AppExeName}', '', SW_HIDE, ewWaitUntilTerminated, R);
      Sleep(600);
    end;
  end;

  #ifdef Slim
  // 仅当 app 目录里确实躺着本应用（有主程序）时才清，避免用户把安装目录指到别处时误删其他文件。
  // 用户数据（设置、缓存、安装包）在 %LOCALAPPDATA%\ClassSoftwareHub，不在安装目录里，不受影响。
  if OldWasFull and FileExists(AddBackslash(WizardDirValue) + 'app\{#AppExeName}') then
  begin
    DeleteDirContents(AddBackslash(WizardDirValue) + 'app');
    if FileExists(AddBackslash(WizardDirValue) + 'app\coreclr.dll') then
    begin
      Result := '未能清理旧版本留下的运行时文件，请关闭占用安装目录的程序后重试。';
      Exit;
    end;
  end;
  #endif
end;

/// <summary>NT 内核号 → 用户认识的商品名。</summary>
function WindowsName(V: TWindowsVersion): String;
begin
  if (V.Major = 10) and (V.Build >= 22000) then
    Result := 'Windows 11'
  else if V.Major = 10 then
    Result := 'Windows 10'
  else if (V.Major = 6) and (V.Minor = 3) then
    Result := 'Windows 8.1'
  else if (V.Major = 6) and (V.Minor = 2) then
    Result := 'Windows 8'
  else if (V.Major = 6) and (V.Minor = 1) then
    Result := 'Windows 7'
  else if (V.Major = 6) and (V.Minor = 0) then
    Result := 'Windows Vista'
  else
    Result := Format('Windows %d.%d', [V.Major, V.Minor]);

  if V.ServicePackMajor > 0 then
    Result := Result + Format(' SP%d', [V.ServicePackMajor]);
end;

/// <summary>
/// 系统够不够跑 .NET 6 + Avalonia：要求 **Windows 7 SP1** 及以上。
/// （.NET 6 是最后一个官方支持 Win7 的 .NET 版本，且它在 Win7 上要求 SP1 —— 硬门槛。）
/// </summary>
function SystemVersionOk(var Why: String): Boolean;
var
  V: TWindowsVersion;
begin
  GetWindowsVersionEx(V);
  Why := Format('%s（Build %d）', [WindowsName(V), V.Build]);

  // Vista 及以下：没戏
  if V.Major < 6 then
  begin
    Result := False;
    Exit;
  end;

  // Vista（6.0）
  if (V.Major = 6) and (V.Minor = 0) then
  begin
    Result := False;
    Exit;
  end;

  // Windows 7 但没打 SP1
  if (V.Major = 6) and (V.Minor = 1) and (V.ServicePackMajor < 1) then
  begin
    Result := False;
    Exit;
  end;

  Result := True;
end;

// ── 检查系统有没有 .NET 6 依赖的那组 DLL 目录 API ─────────────────────
// ⚠️ 为什么必须查、而且**只能**查 API：
//   .NET 6 的宿主（apphost / hostfxr）用 LoadLibraryEx 的 LOAD_LIBRARY_SEARCH_* 标志
//   加载 hostfxr.dll / coreclr.dll。这几个标志是 Windows 8 才有的；Windows 7 要靠
//   KB2533623（已并入 KB3063858 及后续累积更新）给 kernel32 补上
//   SetDefaultDllDirectories / AddDllDirectory，标志才会被识别。
//   缺这个补丁时 LoadLibraryEx 返回 ERROR_INVALID_PARAMETER(87)，宿主就抛
//   「Failed to load the dll from [...hostfxr.dll], HRESULT: 0x80070057」并退出 ——
//   用户在界面上看到的就是「双击，闪一下，什么都没发生」。
//   ⇒ 这不是安装包的问题，应用本体（含便携版的启动器）全都跑在这个前提上，
//     换打包方式绕不过去；能做的只有在装之前把它讲清楚。
//
// 为什么查 SetDefaultDllDirectories 而不是 GetProcAddress 探导出表：
//   Inno 的 Pascal Script 对“函数指针”支持很弱，GetProcAddress 的声明容易编译不过；
//   而 delayload 是 Inno 文档明确给出的「函数可能不存在」的检测姿势 ——
//   加载库里没有这个导出时，调用会抛异常，用 try/except 接住即可。
//   这个 API 一旦调用会改掉**本安装进程**的 DLL 搜索目录（限定为
//   System32 + 应用目录 + 用户目录），所以放在 InitializeSetup 的**最后**再调，
//   此时 Setup 自己要用的库都已加载完，不会影响后续解压与建快捷方式。
function SetDefaultDllDirectories(dwFlags: DWORD): BOOL;
  external 'SetDefaultDllDirectories@kernel32.dll stdcall delayload';

/// <summary>
/// kernel32 有没有导出 <c>SetDefaultDllDirectories</c>（= KB2533623 / KB3063858 装没装），
/// 也就是 .NET 6 在 Windows 7 上能不能启动。
/// 检测本身出异常时**按「有」处理**：宁可放过，也不要因为检查器自己出错把安装挡下来。
/// </summary>
function HasDllDirectoryApi(): Boolean;
begin
  Result := True;
  try
    // 参数取 LOAD_LIBRARY_SEARCH_DEFAULT_DIRS($1000)：调用能成立就说明补丁在。
    SetDefaultDllDirectories($00001000);
  except
    Result := False;
  end;
end;

/// <summary>系统里有没有 Evergreen WebView2 运行时（按机器装 / 按用户装都认）。</summary>
function HasWebView2(): Boolean;
var
  Ver: String;
begin
  Result :=
    RegQueryStringValue(HKLM, 'SOFTWARE\WOW6432Node\Microsoft\EdgeUpdate\Clients\' + WebView2Client, 'pv', Ver) or
    RegQueryStringValue(HKLM, 'SOFTWARE\Microsoft\EdgeUpdate\Clients\' + WebView2Client, 'pv', Ver) or
    RegQueryStringValue(HKCU, 'SOFTWARE\Microsoft\EdgeUpdate\Clients\' + WebView2Client, 'pv', Ver);
end;

/// <summary>
/// 机器上有没有 .NET 6 桌面运行时（自上游 insider1.5 移植，2026-12-07，瘦包用）。
/// 上游查的是 .NET 10；本版是 .NET 6，运行时目录同名规则一致：
///   · 机器级 {sd}\Program Files\dotnet\shared\Microsoft.WindowsDesktop.App\6.x
///   · 用户级 %LOCALAPPDATA%\Microsoft\dotnet\shared\...
/// ⚠️ 不查注册表：.NET 5+ 的 sharedfx 在部分机器上根本不写 SSE 键（上游实测），查键会误判。
/// </summary>
function HasDotNet6Desktop(): Boolean;
var
  Roots: array[0..1] of String;
  I: Integer;
  FindRec: TFindRec;
begin
  Result := False;

  Roots[0] := ExpandConstant('{sd}\Program Files\dotnet\shared\Microsoft.WindowsDesktop.App');
  Roots[1] := ExpandConstant('{localappdata}\Microsoft\dotnet\shared\Microsoft.WindowsDesktop.App');

  for I := 0 to 1 do
  begin
    if FindFirst(Roots[I] + '\6.*', FindRec) then
    begin
      try
        repeat
          if (FindRec.Attributes and FILE_ATTRIBUTE_DIRECTORY) <> 0 then
          begin
            Result := True;
            Exit;
          end;
        until not FindNext(FindRec);
      finally
        FindClose(FindRec);
      end;
    end;
  end;
end;

function OpenUrl(const Url: String): Boolean;
var
  Err: Integer;
begin
  Result := ShellExec('open', Url, '', '', SW_SHOWNORMAL, ewNoWait, Err);
end;

/// <summary>
/// 有没有 VC++ 2015-2022 x64 运行库（自上游 RuntimeProbe / HasVcRuntime 移植，2026-12-18）。
/// .NET 6 的宿主与 WebView2 原生组件依赖 VCRUNTIME140；缺了连中文报错都没有。
/// 三个 DLL 都在才认（半套 VC++ 同样会失败）；文件不在再查注册表键兜底。
/// ⚠️ 本版安装包只出 win-x64（ArchitecturesAllowed=x64compatible），所以只查 x64。
/// </summary>
function HasVcRuntime(): Boolean;
var
  Installed: Cardinal;
begin
  Result :=
    FileExists(ExpandConstant('{sys}\VCRUNTIME140.dll')) and
    FileExists(ExpandConstant('{sys}\VCRUNTIME140_1.dll')) and
    FileExists(ExpandConstant('{sys}\msvcp140.dll'));

  if Result then Exit;

  Result := RegQueryDWordValue(HKLM64,
    'SOFTWARE\Microsoft\VisualStudio\14.0\VC\Runtimes\X64', 'Installed', Installed)
    and (Installed = 1);
end;

/// <summary>
/// 把文件名里的数字补成四位，得到一个能按字典序比较的版本键：
/// "…-dv1.2.10.exe" → "…-dv000100020010.exe"，于是 1.2.10 &gt; 1.2.9（直接用字符串比会反过来）。
/// ⛔ 不要改用 FileAge/FileSize 排序：Pascal Script 里没有 FileAge，Int64 比较会报 Type mismatch。
/// （自上游 main 移植，2026-12-18。）
/// </summary>
function VersionSortKey(const Text: String): String;
var
  i: Integer;
  Num, Ch: String;
begin
  Result := '';
  Num := '';

  for i := 1 to Length(Text) do
  begin
    Ch := Copy(Text, i, 1);
    if (Ch >= '0') and (Ch <= '9') then
      Num := Num + Ch
    else
    begin
      if Num <> '' then
      begin
        while Length(Num) < 4 do Num := '0' + Num;
        Result := Result + Num;
        Num := '';
      end;
      if Ch <> '.' then Result := Result + Ch;
    end;
  end;

  if Num <> '' then
  begin
    while Length(Num) < 4 do Num := '0' + Num;
    Result := Result + Num;
  end;
end;

/// <summary>
/// 本地缓存的回滚包（自上游 main 移植，2026-12-18）。
/// ⛔ 只在本机 updates 目录里找，**绝不联网下载**：找不到就走"无法回滚"的分支。
/// 只认完整包 —— 名字带 -slim 的是瘦包，而机器缺运行库时它正是装不起来的那个，拿它回滚等于原地踏步。
/// 也没必要拿自己（正在运行的这个安装包）当回滚目标。
/// ⚠️ Win7 版安装包名形如 ClassSoftwareHub-Setup-win7-dv1.2.4.exe（setup 关键词与 -slim 约定都一致）。
/// </summary>
function FindRollbackInstaller(): String;
var
  FindRec: TFindRec;
  Dir, Name, Lower, Best, SelfName, Key, BestKey: String;
begin
  Result := '';
  Dir := ExpandConstant('{localappdata}\ClassSoftwareHub\updates');
  if not DirExists(Dir) then Exit;

  SelfName := Lowercase(ExtractFileName(ExpandConstant('{srcexe}')));
  Best := '';
  BestKey := '';

  if FindFirst(AddBackslash(Dir) + '*.exe', FindRec) then
  begin
    try
      repeat
        Name := FindRec.Name;
        Lower := Lowercase(Name);

        if (Pos('-slim', Lower) = 0) and (Pos('setup', Lower) > 0) and (Lower <> SelfName) then
        begin
          Key := VersionSortKey(Lower);
          if (Best = '') or (Key > BestKey) then
          begin
            BestKey := Key;
            Best := Name;
          end;
        end;
      until not FindNext(FindRec);
    finally
      FindClose(FindRec);
    end;
  end;

  if Best <> '' then
    Result := AddBackslash(Dir) + Best;
end;

/// <summary>
/// 记一笔「这个版本在本机装不起来/跑不起来，已回滚」（自上游 main 移植，2026-12-18）。
/// 与桌面版的 RollbackCache 读同一份 %LOCALAPPDATA%\ClassSoftwareHub\rollback.txt：
/// 桌面版检查更新时据此跳过该版本，否则旧版启动后会自动下载并再次安装坏包，形成死循环。
/// 写不进去只是少一层保护，不拦回滚本身。
/// </summary>
function WriteRollbackMarker(const BlockedVersion, Reason: String): Boolean;
var
  Path, Dir: String;
begin
  Result := False;
  try
    Path := ExpandConstant('{localappdata}\ClassSoftwareHub\rollback.txt');
    Dir := ExtractFileDir(Path);
    if not DirExists(Dir) then
      if not ForceDirectories(Dir) then
        Exit;
    Result := SaveStringToFile(Path,
      'blocked=' + BlockedVersion + #13#10 +
      'at=' + GetDateTimeString('yyyy-mm-dd hh:nn:ss', '-', ':') + #13#10 +
      'reason=' + Reason + #13#10, False);
  except
    Result := False;
  end;
end;

function InitializeSetup(): Boolean;
var
  Why: String;
  Choice: Integer;
  // 只有瘦包才会用到（完整包里运行库是自带的，不需要检查）；不包 #ifdef 会报 Hint 未使用
  #ifdef Slim
  Missing: String;
  RollbackPath: String;
  R: Integer;
  #endif
begin
  Result := True;

  // ── 1. 系统版本 ──────────────────────────────────────────────────
  if not SystemVersionOk(Why) then
  begin
    Choice := MsgBox(
      '这个应用跑不起来：它需要 Windows 7 SP1 或更高版本。' + #13#10 +
      '你现在的系统是：' + Why + #13#10 + #13#10 +
      '如果是因为没打 SP1 —— 装上 Windows 7 Service Pack 1 之后就能用了。' + #13#10 + #13#10 +
      '另外别着急：网页版在浏览器里（浏览器、手机都行）功能是一样的。' + #13#10 + #13#10 +
      '现在就打开网页版看看？',
      mbCriticalError, MB_YESNO);
    if Choice = IDYES then
      OpenUrl(WebUrl);
    Result := False;
    Exit;
  end;

  // ── 1.5 瘦包前置检查（自上游 insider1.5 移植，2026-12-07；2026-12-18 按 main 补齐检测项与回滚）──
  // 不含运行时的包要靠机器上已有的 .NET 6 桌面运行时 + VC++ 运行库；缺一样装完就是打不开。
  // 与其装完弹一个英文的 .NET 报错（用户看不懂，还以为软件坏了），不如在这里一次说全。
  // ⚠️ Win7 版不查 Windows App Runtime：Win7 没有 MSIX 体系、也装不上它（上游那项在 Win7 不适用）。
  #ifdef Slim
  Missing := '';
  if not HasDotNet6Desktop() then
    Missing := Missing + #13#10 + '· .NET 6 桌面运行时';
  if not HasVcRuntime() then
    Missing := Missing + #13#10 + '· Microsoft Visual C++ 运行库（x64）';

  if Missing <> '' then
  begin
    // ① 本地有缓存包 —— 优先回滚，而不是把用户推到网上去（上游 2026-12-13 定）。
    //    应用内更新是静默装的，没人可问：直接装回旧版，否则用户看到的是「更新完打不开」。
    RollbackPath := FindRollbackInstaller();
    if RollbackPath <> '' then
    begin
      if WizardSilent()
         or (MsgBox(
               '这个安装包不含运行库，而这台电脑缺少下面这些组件：' + #13#10 + Missing + #13#10 + #13#10 +
               '不过本地缓存着上一个版本的完整安装包：' + #13#10 +
               '· ' + ExtractFileName(RollbackPath) + #13#10 + #13#10 +
               '要现在用它回滚安装吗？（旧版本是自带运行库的，装完即可使用）',
               mbConfirmation, MB_YESNO) = IDYES) then
      begin
        // 先记下"这一版在这台机器上跑不起来"，再拉起旧包回滚 —— 旧版启动后的自动更新检查
        // 会跳过它，避免"更新 → 缺运行库 → 回滚 → 旧版又自动装回来"的死循环。
        WriteRollbackMarker('{#DesktopVersion}', '缺少运行库，已回滚');
        Exec(RollbackPath, '/SILENT /SP- /NORESTART', '', SW_SHOW, ewNoWait, R);
        Result := False;
        Exit;
      end;

      Result := False;
      Exit;
    end;

    // ② 本地也没有 —— 如实说清「无法自动重装」，⛔ 不从网络下载安装包
    Missing :=
      '这个安装包不含运行库，需要机器上已经装好下面这些组件：' + #13#10 + Missing + #13#10 + #13#10 +
      '缺少这些组件时装上去是打不开的。本地也没有留着可用的旧版本安装包，无法自动回滚重装。';

    if WizardSilent() then
    begin
      MsgBox(Missing + #13#10 + #13#10 +
             '请改用「含运行时」的完整安装包。', mbCriticalError, MB_OK);
      Result := False;
      Exit;
    end;

    Choice := MsgBox(
      Missing + #13#10 + #13#10 +
      '可以改用「含运行时」的完整安装包（体积更大，装完即可使用）。' + #13#10 + #13#10 +
      '现在手动打开下载页？',
      mbCriticalError, MB_YESNO);
    if Choice = IDYES then
      OpenUrl(WebUrl);
    Result := False;
    Exit;
  end;
  #endif

  // ── 2. WebView2 运行时（可选组件，只提示不自动装）────────────────
  if not HasWebView2() then
  begin
    Choice := MsgBox(
      '没检测到 WebView2 运行时。' + #13#10 +
      '它不是必须的：界面全是原生实现的，只有在应用内显示网页时才会用到' +
      '（例如从软件详情页打开官网）。' + #13#10 + #13#10 +
      '⚠️ 注意：Windows 7 上只能装到 109.x 版的 WebView2 运行时，装不上是正常的。' + #13#10 + #13#10 +
      '要现在打开下载页看看吗？（选「否」会直接继续安装，不影响主要功能）',
      mbConfirmation, MB_YESNO);
    if Choice = IDYES then
      OpenUrl(WebView2Page);
  end;

  // ── 3. .NET 6 在 Windows 7 上的前提补丁（KB2533623 / KB3063858）──────
  //    ⚠️ 静默安装直接跳过：更新器走的静默流程，弹框会被 /SUPPRESSMSGBOXES 吞掉；
  //       而且更新场景下应用本来就已经在运行（能跑 = 补丁早就装了），没必要再拦。
  //    ⚠️ 这里**只提示、不中止**：补丁要管理员权限装，先让文件到位，
  //       用户（或管理员）打完补丁开机就能用，不用再装一遍。
  //    ⚠️ 故意排在最后：HasDllDirectoryApi 会调用 SetDefaultDllDirectories，
  //       那会改掉本进程的 DLL 搜索目录。放到这个位置，Setup 自己需要的库都已就位。
  if (not WizardSilent) and (not HasDllDirectoryApi()) then
  begin
    Choice := MsgBox(
      '这台电脑缺少一个 Windows 更新，装上之前应用打不开。' + #13#10 + #13#10 +
      'ClassSoftwareHub 用的是 .NET 6 运行时，它在 Windows 7 上依赖 KB3063858' +
      '（早期版本号是 KB2533623，现已并入后续累积更新）。' + #13#10 +
      '没装这个更新时，双击程序会「闪一下就退出」，事件查看器里能看到' +
      '「Failed to load the dll from [...hostfxr.dll]」。' + #13#10 + #13#10 +
      '⚠️ 这不是安装包的问题：重装、换版本、改用便携版都绕不过去，必须先打这个补丁。' + #13#10 +
      '补丁装完如果提示重启，重启之后再打开本应用。' + #13#10 +
      '（教室里的机器一般由管理员统一打补丁，可以把这个编号告诉老师。）' + #13#10 + #13#10 +
      '要现在打开微软更新目录去找这个补丁吗？' + #13#10 +
      '选「否」仍会继续安装，但装完也打不开。',
      mbConfirmation, MB_YESNO);
    if Choice = IDYES then
      OpenUrl(KbUpdatePage);
  end;
end;

// 「附加任务」页里「创建桌面快捷方式」的默认勾选状态：
//   · 首次安装 → 默认勾上（用户可自行取消）；
//   · 升级 → 尊重用户当前选择：桌面上还留着旧图标就勾上保留它，
//            用户之前删了就别再自动建回来（Nick 2026-10-17 反馈的 bug）。
// ⚠️ 静默升级（更新器）的 /TASKS 由 UpdateService 按同一逻辑给出，这里主要管交互式重跑时的预填；
//    WizardSelectTasks 在向导起始阶段调用，对静默安装同样生效（静默不显示该页，以程序设定为准）。
procedure InitializeWizard();
var
  IsUpdate, WantIcon: Boolean;
  UninstKey: String;
begin
  UninstKey := AppIdGuid + '_is1';
  IsUpdate :=
    RegKeyExists(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Uninstall\' + UninstKey) or
    RegKeyExists(HKLM, 'Software\Microsoft\Windows\CurrentVersion\Uninstall\' + UninstKey);

  if not IsUpdate then
    WantIcon := True   // 首次安装：默认创建桌面图标（用户可取消）
  else
    WantIcon := FileExists(ExpandConstant('{autodesktop}\{#AppName}.lnk')); // 升级：按现状保留

  if WantIcon then
    WizardSelectTasks('desktopicon');
end;