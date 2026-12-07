using System;
using Avalonia.Controls;
using Avalonia.Input;

namespace ClassSoftwareHub.Desktop.Views;

/// <summary>
/// 能设置鼠标指针的 Grid（上游 2026-12-06 新增，照搬后按 Avalonia 改写）。
///
/// <para>
/// 上游（WinUI 3）：<c>UIElement.ProtectedCursor</c> 是 protected 的，只有子类才能写；
/// 想给某个区域换指针绕不开这个属性，所以把根容器换成子类暴露公开方法。
/// </para>
///
/// <para>
/// Avalonia 移植：指针通过公开属性 <c>InputElement.Cursor</c> 设置（无 protected 限制），
/// 但为了保持「框选层一行 <c>Root.SetCursor(...)</c> 即可换指针」的调用形态与上游一致，
/// 仍提供子类 + 公开方法。框选层在「矩形 / 长截屏」方式下调 <see cref="SetCursor"/> 给十字光标，
/// 其余方式传 null 复原。
/// </para>
/// </summary>
public sealed class CursorGrid : Grid
{
    public void SetCursor(Cursor? cursor)
    {
        try { Cursor = cursor; }
        catch { }
    }
}
