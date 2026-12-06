using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace ClassSoftwareHub.Desktop.Services;

/// <summary>
/// 函数图像的数值求解（自上游 dv1.2.3-insider1.1 移植）。
///
/// <para>
/// 上游把这三件「图上要标出来的东西」从 <c>FunctionPlotPage</c> 的代码后置里抽了出来：
/// 编译表达式、求导、定积分、求零点。抽出来的原因见上游注释 —— 页面里原来各写一份，
/// 网页版（function-plot）与原生页算出来的数对不上。
/// </para>
///
/// <para>
/// 本类**纯计算**，不碰 UI、不碰网络，可以直接链接进自检工程做回归断言。
/// </para>
/// </summary>
public static class MathSolver
{
    /// <summary>把表达式编译成 <c>f(x)</c>。失败时 <paramref name="error"/> 是给用户看的一句话。</summary>
    public static bool TryCompile(string expression, out Func<double, double>? fn, out string? error)
        => ExpressionParser.TryCompile(expression, AngleMode.Radians, out fn, out error);

    /// <summary>中心差分求导。步长按 x 的量级放大，避免大数附近丢精度。</summary>
    public static double Derivative(Func<double, double> fn, double x)
    {
        var h = Math.Max(1e-5, Math.Abs(x) * 1e-6);
        return (fn(x + h) - fn(x - h)) / (2 * h);
    }

    /// <summary>
    /// 定积分（复合辛普森法）。<paramref name="b"/> &lt; <paramref name="a"/> 时自动换向并取负。
    /// </summary>
    /// <remarks>
    /// 步数夹在 10…20000：太少不准，太多在弱机上会卡住界面。中间任何一点算出 NaN / ∞
    /// 就整体返回 <see cref="double.NaN"/> —— 图上要画的是「算不出来」，不是一个假的数。
    /// </remarks>
    public static double Integral(Func<double, double> fn, double a, double b, int steps = 2000)
    {
        if (b < a) return -Integral(fn, b, a, steps);
        steps = Math.Clamp(steps, 10, 20000);

        var h = (b - a) / steps;
        var sum = fn(a) + fn(b);
        if (!double.IsFinite(sum)) return double.NaN;

        for (var i = 1; i < steps; i++)
        {
            var y = fn(a + i * h);
            if (!double.IsFinite(y)) return double.NaN;
            sum += i % 2 == 0 ? 2 * y : 4 * y;
        }

        var result = sum * h / 3.0;
        return double.IsFinite(result) ? result : double.NaN;
    }

    /// <summary>
    /// 在 [lo, hi] 上找零点。先按 <paramref name="samples"/> 等分扫一遍变号区间，
    /// 再对每个变号区间二分。1e-4 以内视为同一个根（去掉重根刷出来的重复项）。
    /// </summary>
    public static List<double> Solve(Func<double, double> fn, double lo, double hi, int samples = 400)
    {
        var roots = new List<double>();
        if (hi <= lo) return roots;

        var dx = (hi - lo) / samples;
        var prevX = lo;
        var prevY = fn(prevX);

        for (var i = 1; i <= samples; i++)
        {
            var x = lo + i * dx;
            var y = fn(x);
            if (double.IsFinite(prevY) && double.IsFinite(y) && prevY * y < 0)
            {
                var root = Bisect(fn, prevX, x);
                if (double.IsFinite(root) && !HasNear(roots, root)) roots.Add(root);
            }
            prevX = x;
            prevY = y;
        }

        roots.Sort();
        return roots;
    }

    private static double Bisect(Func<double, double> fn, double a, double b)
    {
        var fa = fn(a);
        for (var i = 0; i < 60; i++)
        {
            var mid = (a + b) / 2;
            var fm = fn(mid);
            if (Math.Abs(fm) < 1e-9 || b - a < 1e-10) return mid;

            if (fa * fm < 0)
            {
                b = mid;
            }
            else
            {
                a = mid;
                fa = fm;
            }
        }
        return (a + b) / 2;
    }

    private static bool HasNear(List<double> roots, double root)
        => roots.Any(r => Math.Abs(r - root) < 1e-4);

    /// <summary>数值转界面字符串：算不出来（NaN / ∞）一律显示「—」，不要显示 NaN。</summary>
    public static string Format(double value)
        => double.IsFinite(value) ? value.ToString("0.######", CultureInfo.InvariantCulture) : "—";
}
