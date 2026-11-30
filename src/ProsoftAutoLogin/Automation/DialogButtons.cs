namespace ProsoftAutoLogin.Automation;

internal static class DialogButtons
{
    /// <summary>
    /// Picks the button to press on a message box. When isConfirmPrompt is true, prefers Yes
    /// (IDYES=6, "Yes"/"ใช่", or the left button of a 2-button dialog); otherwise prefers OK (IDOK=1, "OK"/"ตกลง").
    /// </summary>
    public static Win32Native.ChildButtonInfo? Select(
        IReadOnlyList<Win32Native.ChildButtonInfo> buttons,
        bool isConfirmPrompt)
    {
        if (buttons == null || buttons.Count == 0) return null;

        static bool IsOk(Win32Native.ChildButtonInfo b) =>
            b.CtrlId == 1 ||
            b.Text.Contains("OK", StringComparison.OrdinalIgnoreCase) ||
            b.Text.Contains("ตกลง", StringComparison.OrdinalIgnoreCase);

        static bool IsYes(Win32Native.ChildButtonInfo b) =>
            b.CtrlId == 6 ||
            b.Text.Contains("Yes", StringComparison.OrdinalIgnoreCase) ||
            b.Text.Contains("ใช่", StringComparison.OrdinalIgnoreCase);

        if (isConfirmPrompt)
        {
            var yes = buttons.FirstOrDefault(IsYes);
            if (yes != null) return yes;
            if (buttons.Count == 2) return buttons.OrderBy(b => b.Rect.Left).First();
            var ok = buttons.FirstOrDefault(IsOk);
            if (ok != null) return ok;
        }
        else
        {
            var ok = buttons.FirstOrDefault(IsOk);
            if (ok != null) return ok;
            var yes = buttons.FirstOrDefault(IsYes);
            if (yes != null) return yes;
        }

        return buttons.Count == 1 ? buttons[0] : buttons.OrderBy(b => b.Rect.Left).First();
    }

    public static IntPtr FindHwnd(IntPtr dialogHwnd, bool isConfirmPrompt)
    {
        if (dialogHwnd == IntPtr.Zero) return IntPtr.Zero;
        var buttons = Win32Native.GetChildButtons(dialogHwnd);
        foreach (var b in buttons)
        {
            FileLogger.Log($"[DialogButtons] HWND=0x{b.Hwnd.ToInt64():X} Text='{b.Text}' Id={b.CtrlId}");
        }

        return Select(buttons, isConfirmPrompt)?.Hwnd ?? IntPtr.Zero;
    }
}
