using System;
using System.IO;
using System.Linq;
using System.Text;
using ClassSoftwareHub.Desktop.Services;

namespace ClassSoftwareHub.SelfCheck;

/// <summary>
/// 纯计算逻辑回归自检。断言失败返回非零退出码，供本地与 CI 直接判定。
/// </summary>
internal static class Program
{
    private static int _failed;

    private static void Check(string name, bool ok, string detail = "")
    {
        Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {name}{(detail.Length > 0 ? "  -> " + detail : "")}");
        if (!ok) _failed++;
    }

    private static int Main()
    {
        Console.WriteLine("ClassSoftwareHub · 纯计算逻辑回归自检");
        Console.WriteLine(new string('-', 60));

        // ── 审计 P0-1（第一轮）：剥电荷不得吞掉化学式下标数字 ────────
        // 二轮修正：旧断言写成 `!r.Ok || ...`，**只要报错就算通过**，
        // 于是「一价离子全被拒」这个回归被完美放过。现在改成两条独立断言：
        //   ① 歧义写法（Cr2O7- 这种）允许报错，但绝不能输出被截肢的式子；
        //   ② 出厂预置的 8 个离子根**必须全部可用**（这才是用户真实路径）。
        foreach (var (input, token) in new[]
        {
            ("Cr2O7- + Fe2+ + H+ = Cr3+ + Fe3+ + H2O", "Cr2O7"),
            ("NO3- + H+ = NO + H2O", "NO3"),
            ("SO4- + H+ = SO2 + H2O", "SO4"),
            ("MnO4- + Fe2+ + H+ = Mn2+ + Fe3+ + H2O", "MnO4"),
        })
        {
            var r = ChemistryBalancer.Balance(input);
            var normalized = r.Equation.Replace(" ", "");
            var safe = !r.Ok || normalized.Contains(token, StringComparison.Ordinal);
            Check($"化学歧义电荷不吞下标 [{token}]", safe,
                $"Ok={r.Ok} Eq={r.Equation} Err={r.Error}");
        }

        // ② 出厂预置的离子根必须逐个通过校验（ChemicalFavorites.DefaultIons）
        //    这 8 个是编辑器「常用离子根」面板的默认按钮，用户会直接点。
        foreach (var ion in new[] { "H^+", "OH^-", "SO4^2-", "CO3^2-", "NO3^-", "NH4^+", "Cl^-", "Fe^3+" })
        {
            Check($"出厂离子根可用 [{ion}]", ChemistryBalancer.ValidateFormula(ion, out var ionErr),
                ionErr ?? "");
        }

        // ③ 一价离子 / 多价离子的离子方程式必须真的配平出正确系数
        foreach (var (input, expected) in new[]
        {
            ("H^+ + OH^- = H2O", "H^+ + OH^- = H2O"),
            ("Cr2O7^2- + Fe^2+ + H^+ = Cr^3+ + Fe^3+ + H2O",
             "Cr2O7^2- + 6Fe^2+ + 14H^+ = 2Cr^3+ + 6Fe^3+ + 7H2O"),
            ("Fe^3+ + OH^- = Fe(OH)3", "Fe^3+ + 3OH^- = Fe(OH)3"),
        })
        {
            var r = ChemistryBalancer.Balance(input);
            Check($"离子方程式配平 [{input[..Math.Min(input.Length, 22)]}]",
                r.Ok && r.Equation == expected, $"实际={r.Equation} 期望={expected} Err={r.Error}");
        }

        // ④ 电荷守恒必须参与判定：Fe^2+ = Fe^3+ 电荷不平，绝不能报"配平成功"
        foreach (var bad in new[] { "Fe^2+ = Fe^3+", "Cu^2+ = Cu^+", "Cr^3+ = Cr^6+" })
        {
            var r = ChemistryBalancer.Balance(bad);
            Check($"电荷不守恒必须拒绝 [{bad}]", !r.Ok, r.Ok ? "错误地判定为配平成功：" + r.Equation : "");
        }

        // ⑤ 离子方程式的电荷核对表必须相等
        var chargeEq = ChemistryBalancer.Balance("MnO4^- + Fe^2+ + H^+ = Mn^2+ + Fe^3+ + H2O");
        Check("离子方程式电荷核对表左右相等",
            chargeEq.Ok && chargeEq.ChargeCheck is { } c && c.Left == c.Right,
            chargeEq.ChargeCheck?.ToString() ?? "null");

        // 常规方程式仍须正确配平，且守恒表逐元素相等。
        var basic = ChemistryBalancer.Balance("Fe + O2 = Fe2O3");
        Check("基础配平 Fe + O2 = Fe2O3",
            basic.Ok && basic.ElementCheck.Count > 0 && basic.ElementCheck.All(c => c.Left == c.Right),
            basic.Equation);

        // ── 审计 P0-2：二分收尾的相对量级判据 ────────────────────────
        // 大根残差天然大于 1e-6，用绝对阈值会把整类大根误判为「无实根」。
        // 二轮修正：旧断言只查 `Count > 0`，于是「只找到 1 个根」这个漏解被完美放过。
        // 现在必须断言**根的个数与数值都正确**。
        foreach (var (input, want) in new[]
        {
            ("x^2 = 10000000000", "x = −100000|x = 100000"),   // 根恰在扫描窗左端点
            ("x^2 = 1e10", "x = −100000|x = 100000"),
            ("x^2 = 1e12", "x = −1000000|x = 1000000"),        // 根在旧扫描窗之外
            ("x^2 = 100", "x = −10|x = 10"),
            ("x^2 - 5x + 6 = 0", "x = 2|x = 3"),
        })
        {
            var r = EquationSolver.Solve(input);
            var got = string.Join("|", r.Solutions);
            Check($"大根/常规根个数与数值 [{input}]", got == want, $"实际={got} 期望={want}");
        }

        // 极平坦函数不应刷出一屏假根。
        var flat = EquationSolver.Solve("sin(x)*0.000000000000001 = 0");
        Check("极平坦函数不刷假根", flat.Solutions.Count <= 12,
            $"共 {flat.Solutions.Count} 个根 / {flat.Note}");

        // ── 二轮 P0：科学计数法不得被当成变量名 ────────────────────
        // 旧实现把 `1e10` 读成 `1 × e10`（e10 是未知数），答"无穷多组解"且不报错。
        foreach (var (input, want) in new[]
        {
            ("x = 1e10", "x = 10000000000"),
            ("x = 1.5e3", "x = 1500"),
            ("x + 1e2 = 300", "x = 200"),
        })
        {
            var r = EquationSolver.Solve(input);
            var got = string.Join("|", r.Solutions);
            Check($"科学计数法正确求值 [{input}]", r.Ok && got == want, $"实际={got} 期望={want}");
        }

        // ── 二轮 P0：Validate / Solve 绝不能被解析异常打穿 ──────────
        // 旧实现 `x ^ 2` 会截出 " 2" 抛 FormatException、`x^999…` 抛 OverflowException，
        // 而两个 catch 只认 LinearParseException → 异常直穿到 UI 线程（Validate 边输边调）。
        foreach (var input in new[] { "x ^ a = 4", "x ^ (2) = 4", "x^999999999999999999999 = 4", "x ^ 2 = 4" })
        {
            var escaped = "";
            try
            {
                EquationSolver.Validate(input, out _);
                EquationSolver.Solve(input);
            }
            catch (Exception ex) { escaped = ex.GetType().Name + ": " + ex.Message; }
            Check($"解析异常不得穿出 Validate/Solve [{input}]", escaped.Length == 0, escaped);
        }

        // 恒等式（x^0 = 1）应报"任意实数"，不能只返回 x = 0 一个点。
        var identity = EquationSolver.Solve("x^0 = 1");
        Check("恒等式报任意实数", identity.Solutions.Count == 1 && identity.Solutions[0].Contains("任意"),
            string.Join("; ", identity.Solutions));

        // ── 审计 P1：提权脚本 TOCTOU 防护（独占共享句柄 + 回读校验 + 白名单）──
        // ══════════════════════════════════════════════════════════════
        //  投稿向导的软件 ID 生成（自上游 dv1.2.2 移植，2026-11-15）
        //
        //  这条链曾被一个隐蔽的时序问题整条打哑：页面在窗口 Show() 之前就建好了，
        //  那时控件还没进可视树，订阅输入事件不会被触发 —— 表现为「名字改了、
        //  ID 一直是空的」。生成逻辑本身是对的，所以这里只固化成**纯函数**断言：
        //  只要这几条过了，说明拼音表、规则与查重都是好的，剩余风险只可能在 UI 时序上。
        // ══════════════════════════════════════════════════════════════
        foreach (var (name, expected) in new[]
        {
            ("网易云音乐", "wangyiyunyinyue"),
            ("作业帮", "zuoyebang"),
            ("7-Zip", "7-zip"),
            ("Visual Studio Code", "visual-studio-code"),
            ("QQ音乐", "qqyinyue"),
        })
        {
            var slug = SoftwareSlug.FromName(name);
            Check($"软件 ID 生成 [{name}]", slug == expected, $"实际={slug} 期望={expected}");
        }

        Check("软件 ID 不出现非法字符",
            SoftwareSlug.IsValid(SoftwareSlug.FromName("超 级/软件(测试)版！")));
        Check("软件 ID 拒绝大写与符号", !SoftwareSlug.IsValid("Bad_ID") && !SoftwareSlug.IsValid("bad id"));
        Check("软件 ID 查重会加序号",
            SoftwareSlug.EnsureUnique("demo", new[] { "demo" }) == "demo-2");
        Check("软件 ID 未占用时保持原样",
            SoftwareSlug.EnsureUnique("demo", System.Array.Empty<string>()) == "demo");

        CheckElevatedArtifact();
        CheckMarkdownToHtml();
        CheckColorMath();
        CheckUnitConversion();
        CheckTextDiff();

        Console.WriteLine(new string('-', 60));
        Console.WriteLine(_failed == 0 ? "全部通过。" : $"失败 {_failed} 项。");
        return _failed == 0 ? 0 : 1;
    }

    /// <summary>
    /// 审计 P1：提权脚本必须在「写完 → 点 UAC → 管理员进程读」整段里保持不可写、不可删。
    /// 这里直接验证 FileShare.Read 独占语义、回读内容与白名单拒绝。
    /// </summary>
    private static void CheckElevatedArtifact()
    {
        const string line = "reg add \"HKLM\\SOFTWARE\\CSH\" /v X /t REG_DWORD /d 1 /f";
        var script = "@echo off\r\n" + line + "\r\n";

        var artifact = ElevatedArtifact.Create("selftest", "cmd", Encoding.ASCII, script,
            l => l == "@echo off" || l == line);
        var path = artifact.Path;
        try
        {
            // 读脚本必须用「允许其他进程可写」的共享模式（FileShare.ReadWrite），
            // 与 cmd.exe / reg.exe 读取 .cmd/.reg 的真实共享模式一致；否则会与
            // ElevatedArtifact 持有写访问的 guard 句柄触发共享违例。
            string onDisk;
            using (var r = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var sr = new StreamReader(r, Encoding.ASCII))
                onDisk = sr.ReadToEnd();
            Check("提权脚本已落盘且内容逐字一致",
                File.Exists(path) && onDisk == script);

            var writeBlocked = false;
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
            }
            catch (IOException) { writeBlocked = true; }
            Check("持有期间其它进程无法覆写脚本", writeBlocked);

            var deleteBlocked = false;
            try { File.Delete(path); }
            catch (IOException) { deleteBlocked = true; }
            Check("持有期间其它进程无法删除脚本", deleteBlocked && File.Exists(path));
        }
        finally
        {
            artifact.Dispose();
        }

        Check("释放句柄后临时脚本已清理", !File.Exists(path));


        var rejected = false;
        try
        {
            ElevatedArtifact.Create("selftest", "cmd", Encoding.ASCII,
                "@echo off\r\n" + line + " & format C:\r\n",
                l => l == "@echo off" || l == line);
        }
        catch (InvalidOperationException) { rejected = true; }
        Check("行级白名单拒绝注入命令", rejected);

        var ctrlRejected = false;
        try
        {
            ElevatedArtifact.Create("selftest", "cmd", Encoding.ASCII,
                "@echo off\r" + line + "\r\n", null);
        }
        catch (InvalidOperationException) { ctrlRejected = true; }
        Check("拒绝脚本内的控制字符", ctrlRejected);
    }

    /// <summary>
    /// 2026-12-06：Markdown 工具「复制 HTML」用的转换器。
    /// 重点是**转义**——原始 HTML 必须变成文本，绝不能原样进输出（否则就是注入）。
    /// </summary>
    private static void CheckMarkdownToHtml()
    {
        var h1 = ClassSoftwareHub.Desktop.Services.MarkdownToHtml.Convert("# 标题");
        Check("Markdown 标题渲染为 h1", h1.Contains("<h1>标题</h1>"));

        var bold = ClassSoftwareHub.Desktop.Services.MarkdownToHtml.Convert("这是**粗体**");
        Check("Markdown 粗体渲染为 strong", bold.Contains("<strong>粗体</strong>"));

        var italic = ClassSoftwareHub.Desktop.Services.MarkdownToHtml.Convert("这是*斜体*");
        Check("Markdown 斜体渲染为 em", italic.Contains("<em>斜体</em>"));

        var code = ClassSoftwareHub.Desktop.Services.MarkdownToHtml.Convert("`x = 1`");
        Check("Markdown 行内代码渲染为 code", code.Contains("<code>x = 1</code>"));

        var link = ClassSoftwareHub.Desktop.Services.MarkdownToHtml.Convert("[官网](https://example.com)");
        Check("Markdown 链接渲染为 a", link.Contains("<a href=\"https://example.com\">官网</a>"));

        var table = ClassSoftwareHub.Desktop.Services.MarkdownToHtml.Convert("| a | b |\n|---|---|\n| 1 | 2 |");
        Check("Markdown 表格渲染为 table", table.Contains("<table>") && table.Contains("<th>a</th>") && table.Contains("<td>1</td>"));

        // ⚠️ 注入防护：原始 <script> 必须被转义，输出里不能出现真正的标签
        var xss = ClassSoftwareHub.Desktop.Services.MarkdownToHtml.Convert("<script>alert(1)</script>");
        Check("Markdown 转义原始 HTML（防注入）",
            xss.Contains("&lt;script&gt;") && !xss.Contains("<script>"));

        // 引号也要转义，免得属性逃逸
        var quote = ClassSoftwareHub.Desktop.Services.MarkdownToHtml.Convert("[x](a\"onmouseover=1)");
        Check("Markdown 转义引号", quote.Contains("&quot;"));

        var fence = ClassSoftwareHub.Desktop.Services.MarkdownToHtml.Convert("```csharp\nvar a = 1;\n```");
        Check("Markdown 围栏代码块渲染为 pre/code",
            fence.Contains("<pre><code class=\"language-csharp\">") && fence.Contains("var a = 1;"));
    }

    /// <summary>
    /// 2026-12-06：颜色转换工具的色彩数学。重点是 RGB↔HSL 往返不失真、HEX 解析容错。
    /// </summary>
    private static void CheckColorMath()
    {
        // 纯红 / 纯绿 / 纯蓝的 HSL 是标准值，先钉死
        var red = ClassSoftwareHub.Desktop.Services.ColorMath.RgbToHsl(255, 0, 0);
        Check("纯红 HSL 为 0/100/50", Math.Abs(red.H) < 0.05 && Math.Abs(red.S - 100) < 0.05 && Math.Abs(red.L - 50) < 0.05);

        var green = ClassSoftwareHub.Desktop.Services.ColorMath.RgbToHsl(0, 255, 0);
        Check("纯绿 HSL 色相为 120", Math.Abs(green.H - 120) < 0.05);

        var blue = ClassSoftwareHub.Desktop.Services.ColorMath.RgbToHsl(0, 0, 255);
        Check("纯蓝 HSL 色相为 240", Math.Abs(blue.H - 240) < 0.05);

        // 灰色饱和度必须为 0
        var gray = ClassSoftwareHub.Desktop.Services.ColorMath.RgbToHsl(128, 128, 128);
        Check("灰色饱和度为 0", Math.Abs(gray.S) < 0.05);

        // HSL → RGB 往返（允许 ±1 的取整误差）
        var (h, s, l) = ClassSoftwareHub.Desktop.Services.ColorMath.RgbToHsl(0, 120, 212);
        var back = ClassSoftwareHub.Desktop.Services.ColorMath.HslToRgb(h, s, l);
        Check("RGB→HSL→RGB 往返不失真",
            Math.Abs(back.R - 0) <= 1 && Math.Abs(back.G - 120) <= 1 && Math.Abs(back.B - 212) <= 1);

        // HEX 格式化与解析
        Check("RGB 转 HEX 为小写带井号",
            ClassSoftwareHub.Desktop.Services.ColorMath.RgbToHex(0, 120, 212) == "#0078d4");

        var parsed6 = ClassSoftwareHub.Desktop.Services.ColorMath.ParseHex("#0078D4");
        Check("6 位 HEX 解析正确", parsed6 is { R: 0, G: 120, B: 212 });

        var parsed3 = ClassSoftwareHub.Desktop.Services.ColorMath.ParseHex("f00");
        Check("3 位 HEX 展开解析正确", parsed3 is { R: 255, G: 0, B: 0 });

        Check("非法 HEX 返回 null", ClassSoftwareHub.Desktop.Services.ColorMath.ParseHex("zzz") is null);
    }

    /// <summary>
    /// 2026-12-06：单位换算表。钉住几个日常一定能验证的等式，防止换算系数被改错。
    /// </summary>
    private static void CheckUnitConversion()
    {
        static double Conv(string catId, string fromId, string toId, double v)
        {
            var cat = ClassSoftwareHub.Desktop.Services.UnitConversion.CategoryOf(catId);
            var from = cat.Units.First(u => u.Id == fromId);
            var to = cat.Units.First(u => u.Id == toId);
            return ClassSoftwareHub.Desktop.Services.UnitConversion.Convert(v, from, to);
        }

        Check("1 km = 1000 m", Math.Abs(Conv("length", "km", "m", 1) - 1000) < 1e-9);
        Check("1 in = 25.4 mm", Math.Abs(Conv("length", "in", "mm", 1) - 25.4) < 1e-9);
        Check("1 kg = 1000 g", Math.Abs(Conv("mass", "kg", "g", 1) - 1000) < 1e-9);
        Check("1 h = 3600 s", Math.Abs(Conv("time", "h", "s", 1) - 3600) < 1e-9);
        Check("1 GB = 1024 MB", Math.Abs(Conv("storage", "GB", "MB", 1) - 1024) < 1e-9);
        Check("1 kWh = 3.6e6 J", Math.Abs(Conv("energy", "kWh", "J", 1) - 3.6e6) < 1e-3);
        Check("1 atm = 101325 Pa", Math.Abs(Conv("pressure", "atm", "Pa", 1) - 101325) < 1e-6);
        Check("1 Mbps = 1e6 bps", Math.Abs(Conv("rate", "Mbps", "bps", 1) - 1e6) < 1e-6);

        // 温度带偏移量，是最容易写错的一类
        Check("0 °C = 32 °F", Math.Abs(Conv("temperature", "°C", "°F", 0) - 32) < 1e-6);
        Check("100 °C = 212 °F", Math.Abs(Conv("temperature", "°C", "°F", 100) - 212) < 1e-6);
        Check("0 K = -273.15 °C", Math.Abs(Conv("temperature", "K", "°C", 0) + 273.15) < 1e-6);

        // 输入清洗与格式化
        Check("换算输入会去掉逗号空格下划线",
            Math.Abs(ClassSoftwareHub.Desktop.Services.UnitConversion.ParseInput("1,234 567_8") - 12345678) < 1e-9);
        Check("非法输入返回 NaN",
            double.IsNaN(ClassSoftwareHub.Desktop.Services.UnitConversion.ParseInput("abc")));
        Check("0 格式化为 0", ClassSoftwareHub.Desktop.Services.UnitConversion.Format(0) == "0");
        Check("极大值用科学计数法", ClassSoftwareHub.Desktop.Services.UnitConversion.Format(1e20).Contains("E"));
    }

    /// <summary>
    /// 2026-12-06：逐行 diff 算法。钉住增/删/同的计数与顺序。
    /// </summary>
    private static void CheckTextDiff()
    {
        var r = ClassSoftwareHub.Desktop.Services.TextDiff.Compare("a\nb\nc", "a\nx\nc");
        Check("diff：相同行数正确", r.Same == 2);
        Check("diff：一增一删", r.Add == 1 && r.Del == 1);
        Check("diff：顺序为先删后增",
            r.Rows.Count == 4
            && r.Rows[1].Kind == ClassSoftwareHub.Desktop.Services.TextDiff.RowKind.Del
            && r.Rows[2].Kind == ClassSoftwareHub.Desktop.Services.TextDiff.RowKind.Add);

        Check("diff：完全相同无增删",
            ClassSoftwareHub.Desktop.Services.TextDiff.Compare("x\ny", "x\ny") is { Add: 0, Del: 0, Same: 2 });

        Check("diff：纯新增",
            ClassSoftwareHub.Desktop.Services.TextDiff.Compare("", "n1\nn2") is { Add: 2, Del: 0 });

        Check("diff：纯删除",
            ClassSoftwareHub.Desktop.Services.TextDiff.Compare("o1\no2", "") is { Add: 0, Del: 2 });

        // 忽略空白 / 大小写
        var ci = ClassSoftwareHub.Desktop.Services.TextDiff.Compare("ABC", "abc", ignoreCase: true);
        Check("diff：忽略大小写视为相同", ci is { Add: 0, Del: 0, Same: 1 });
        var isp = ClassSoftwareHub.Desktop.Services.TextDiff.Compare("a  b", "a b", ignoreSpace: true);
        Check("diff：忽略多余空白视为相同", isp is { Add: 0, Del: 0, Same: 1 });

        // 末尾换行不额外算一行（与网页版口径一致）
        Check("diff：末尾换行不新增空行",
            ClassSoftwareHub.Desktop.Services.TextDiff.SplitLines("a\nb\n").Count == 2);

        // 导出文本前缀
        var plain = ClassSoftwareHub.Desktop.Services.TextDiff.ToPlainText(
            ClassSoftwareHub.Desktop.Services.TextDiff.Compare("a", "b"));
        Check("diff：导出文本带 +/- 前缀", plain.Contains("- a") && plain.Contains("+ b"));
    }
}