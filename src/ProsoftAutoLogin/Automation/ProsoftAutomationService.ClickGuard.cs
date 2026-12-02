namespace ProsoftAutoLogin.Automation;

/// <summary>
/// Raised when a click or keystroke would land on a window other than the intended one (e.g. a purchase
/// order screen covering the product form). The run stops instead of typing into the wrong screen.
/// </summary>
internal sealed class WrongWindowException(string message) : Exception(message);

public sealed partial class ProsoftAutomationService
{
    /// <summary>True when the window under the screen point is <paramref name="owner"/> or one of its descendants.</summary>
    private static bool PointBelongsTo(IntPtr owner, int x, int y)
    {
        var hit = Win32Native.WindowFromPoint(new Win32Native.POINT { X = x, Y = y });
        return hit != IntPtr.Zero && (hit == owner || Win32Native.IsChild(owner, hit));
    }

    private static bool OwnerIsForeground(IntPtr owner)
    {
        var fg = Win32Native.GetForegroundWindow();
        if (fg == IntPtr.Zero) return false;
        return Win32Native.GetAncestor(fg, Win32Native.GA_ROOT) == Win32Native.GetAncestor(owner, Win32Native.GA_ROOT);
    }

    private static void BringToFront(IntPtr owner)
    {
        var root = Win32Native.GetAncestor(owner, Win32Native.GA_ROOT);
        if (root == IntPtr.Zero) root = owner;
        Win32Native.ForceForeground(root);
        if (root != owner) Win32Native.BringWindowToTop(owner);
    }

    private static string DescribeWindowAt(int x, int y)
    {
        var hit = Win32Native.WindowFromPoint(new Win32Native.POINT { X = x, Y = y });
        if (hit == IntPtr.Zero) return "(ไม่มีหน้าต่าง)";
        var root = Win32Native.GetAncestor(hit, Win32Native.GA_ROOT);
        var title = Win32Native.GetText(root);
        return string.IsNullOrWhiteSpace(title) ? Win32Native.GetClass(root) : title;
    }

    /// <summary>
    /// Clicks (x, y) only if that point is on <paramref name="owner"/>. Tries to bring the owner to the front first;
    /// if something else still covers the point, throws <see cref="WrongWindowException"/> without clicking.
    /// </summary>
    private static async Task GuardedClickAsync(
        IntPtr owner, int x, int y, string what, CancellationToken cancellationToken, bool doubleClick = false)
    {
        await EnsurePointOnWindowAsync(owner, x, y, what, cancellationToken);
        if (doubleClick) await Win32Native.DoubleClickScreenPointAsync(x, y, cancellationToken);
        else await Win32Native.ClickScreenPointAsync(x, y, cancellationToken);
    }

    private static async Task EnsurePointOnWindowAsync(IntPtr owner, int x, int y, string what, CancellationToken cancellationToken)
    {
        if (owner == IntPtr.Zero || !Win32Native.IsWindow(owner))
        {
            throw new WrongWindowException($"หน้าต่างเป้าหมายสำหรับ '{what}' ถูกปิดไปแล้ว");
        }

        if (PointBelongsTo(owner, x, y)) return;

        BringToFront(owner);
        var ok = await AutomationWait.UntilAsync(
            () => PointBelongsTo(owner, x, y), TimeSpan.FromSeconds(2), TimeSpan.FromMilliseconds(100), cancellationToken);
        if (ok) return;

        var cover = DescribeWindowAt(x, y);
        FileLogger.Log($"[ClickGuard] BLOCKED '{what}' at ({x}, {y}): point belongs to '{cover}', not HWND=0x{owner.ToInt64():X} '{Win32Native.GetText(owner)}'");
        throw new WrongWindowException(
            $"หน้าต่าง '{cover}' บังจุดที่จะคลิก ({what}) — หยุดทำงานเพื่อไม่ให้กรอกผิดหน้า กรุณาปิด/ย่อหน้าจออื่นใน Prosoft ให้เหลือหน้า 'กำหนดรหัสสินค้า' แล้วลองใหม่");
    }

    /// <summary>
    /// Keystrokes go to the focused control. When a click only activates a window, Windows hands focus back to the
    /// previously focused control (e.g. the รหัสสินค้า field), so before typing confirm focus is inside
    /// <paramref name="container"/> (the Price Level grid). This is what prevents a price from replacing a product code.
    /// </summary>
    private static void EnsureFocusWithin(IntPtr container, string what)
    {
        var focus = Win32Native.GetFocusedControl(container);
        if (focus != IntPtr.Zero && (focus == container || Win32Native.IsChild(container, focus))) return;

        var desc = focus == IntPtr.Zero
            ? "(ไม่มี)"
            : $"{Win32Native.GetClass(focus)} Id={Win32Native.GetDlgCtrlID(focus)} parent Id={Win32Native.GetDlgCtrlID(Win32Native.GetParent(focus))}";
        FileLogger.Log($"[FocusGuard] BLOCKED '{what}': focus is {desc}, not inside HWND=0x{container.ToInt64():X} (Id={Win32Native.GetDlgCtrlID(container)})");
        throw new WrongWindowException(
            $"เคอร์เซอร์ไม่ได้อยู่ในตาราง Price Level ({what}) — หยุดทำงานโดยไม่พิมพ์และไม่บันทึก เพื่อป้องกันการแก้ช่องอื่น เช่น รหัสสินค้า");
    }

    /// <summary>Keystrokes go to the foreground window, so only send them while the owner is in front.</summary>
    private static async Task EnsureForegroundAsync(IntPtr owner, string what, CancellationToken cancellationToken)
    {
        if (OwnerIsForeground(owner)) return;

        BringToFront(owner);
        var ok = await AutomationWait.UntilAsync(
            () => OwnerIsForeground(owner), TimeSpan.FromSeconds(2), TimeSpan.FromMilliseconds(100), cancellationToken);
        if (ok) return;

        var fg = Win32Native.GetForegroundWindow();
        var fgTitle = fg == IntPtr.Zero ? "(ไม่มี)" : Win32Native.GetText(Win32Native.GetAncestor(fg, Win32Native.GA_ROOT));
        FileLogger.Log($"[ClickGuard] BLOCKED keys for '{what}': foreground is '{fgTitle}', not HWND=0x{owner.ToInt64():X}");
        throw new WrongWindowException(
            $"หน้าต่าง '{fgTitle}' อยู่ด้านหน้าแทนหน้าที่ต้องการ ({what}) — หยุดทำงานเพื่อไม่ให้กรอกผิดหน้า");
    }
}
