using System.IO;
using System.Text;
using System.Text.Json;
using FlaUI.Core;
using FlaUI.UIA3;
using ProsoftAutoLogin.Automation;
using ProsoftAutoLogin.Configuration;
using ProsoftAutoLogin.Data;
using ProsoftAutoLogin.Models;
using Xunit;

namespace ProsoftAutoLogin.Tests;

public class SettingsAndModelsTests
{
    [Fact]
    public void AppSettings_DeserializesCorrectly()
    {
        var appSettingsPath = Path.Combine(
            AppContext.BaseDirectory,
            "..", "..", "..", "..", "..",
            "src", "ProsoftAutoLogin", "appsettings.json");

        var fullPath = Path.GetFullPath(appSettingsPath);
        Assert.True(File.Exists(fullPath), $"File not found: {fullPath}");

        var json = File.ReadAllText(fullPath);
        var settings = JsonSerializer.Deserialize<AppSettings>(
            json,
            new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                ReadCommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true
            });

        Assert.NotNull(settings);
        Assert.NotNull(settings.Prosoft);
        Assert.Contains("myAccount", settings.Prosoft.ProcessNames);
        Assert.NotEmpty(settings.Prosoft.UserNameSelectors);
        Assert.NotEmpty(settings.Prosoft.ProfileSelectors);
        Assert.NotEmpty(settings.Prosoft.PasswordSelectors);
        Assert.Contains(settings.Prosoft.PasswordSelectors, s => s.ExcludeComboBoxChildren == true);
        Assert.NotEmpty(settings.Prosoft.LoginButtonSelectors);
        Assert.Contains(settings.Prosoft.LoginButtonSelectors, s => s.NameContains == "OK");
        Assert.Contains("OK", settings.Prosoft.DialogButtonNames);
        Assert.True(settings.Prosoft.AttachTimeoutSeconds > 0);
        Assert.True(settings.Prosoft.ResultTimeoutSeconds > 0);
        Assert.True(settings.Prosoft.PollIntervalMilliseconds > 0);
    }

    [Fact]
    public void LoginResult_Success_SetsCorrectProperties()
    {
        var result = LoginResult.Success("เข้าสู่ระบบเรียบร้อย");

        Assert.True(result.IsSuccess);
        Assert.Equal(LoginResultKind.Success, result.Kind);
        Assert.Equal("เข้าสู่ระบบเรียบร้อย", result.Message);
    }

    [Fact]
    public void LoginResult_Error_SetsCorrectProperties()
    {
        var result = LoginResult.Error("รหัสผ่านไม่ถูกต้อง");

        Assert.False(result.IsSuccess);
        Assert.Equal(LoginResultKind.Error, result.Kind);
        Assert.Equal("รหัสผ่านไม่ถูกต้อง", result.Message);
    }

    [Fact]
    public void LoginResult_Timeout_SetsCorrectProperties()
    {
        var result = LoginResult.Timeout("หมดเวลาเชื่อมต่อ");

        Assert.False(result.IsSuccess);
        Assert.Equal(LoginResultKind.Timeout, result.Kind);
        Assert.Equal("หมดเวลาเชื่อมต่อ", result.Message);
    }

    [Fact]
    public void ProsoftOptions_DefaultInitializers_HaveReasonableValues()
    {
        var options = new ProsoftOptions();

        Assert.NotNull(options.ProcessNames);
        Assert.NotNull(options.LoginWindowTitleContains);
        Assert.NotNull(options.SuccessWindowTitleContains);
        Assert.NotNull(options.UserNameSelectors);
        Assert.NotNull(options.PasswordSelectors);
        Assert.NotNull(options.LoginButtonSelectors);
        Assert.NotNull(options.DialogButtonNames);
        Assert.True(options.AttachTimeoutSeconds > 0);
        Assert.True(options.ResultTimeoutSeconds > 0);
        Assert.True(options.PollIntervalMilliseconds > 0);
        Assert.NotNull(options.ProductPrice);
        Assert.Equal("กำหนดรหัสสินค้า", Assert.Single(options.ProductPrice.TargetAliases));
        Assert.Contains("บริการ", options.ProductPrice.TargetExcludeContains);
        Assert.True(options.ProductPrice.TimeoutSeconds > 0);
    }

    [Fact]
    public void NavigationResult_Success_SetsCorrectProperties()
    {
        var result = NavigationResult.Success("เปิดหน้าต่างซื้อเชื่อสำเร็จ");

        Assert.True(result.IsSuccess);
        Assert.Equal(NavigationResultKind.Success, result.Kind);
        Assert.Equal("เปิดหน้าต่างซื้อเชื่อสำเร็จ", result.Message);
    }

    [Fact]
    public void NavigationResult_Error_SetsCorrectProperties()
    {
        var result = NavigationResult.Error("ไม่พบเมนูซื้อเชื่อ");

        Assert.False(result.IsSuccess);
        Assert.Equal(NavigationResultKind.Error, result.Kind);
        Assert.Equal("ไม่พบเมนูซื้อเชื่อ", result.Message);
    }

    [Fact]
    public void NavigationResult_Timeout_SetsCorrectProperties()
    {
        var result = NavigationResult.Timeout("หมดเวลารอหน้าต่างซื้อเชื่อ");

        Assert.False(result.IsSuccess);
        Assert.Equal(NavigationResultKind.Timeout, result.Kind);
        Assert.Equal("หมดเวลารอหน้าต่างซื้อเชื่อ", result.Message);
    }

    [Fact]
    public void FileLogger_WritesToLogFile()
    {
        var testMessage = $"Test log entry {Guid.NewGuid()}";
        FileLogger.Log(testMessage);

        var logPath = FileLogger.LogFilePath;
        Assert.True(File.Exists(logPath));
        var content = File.ReadAllText(logPath);
        Assert.Contains(testMessage, content);
    }

    [Fact]
    public void AppSettings_LoginButtonSelectors_IncludeOkVariants()
    {
        var appSettingsPath = Path.Combine(
            AppContext.BaseDirectory,
            "..", "..", "..", "..", "..",
            "src", "ProsoftAutoLogin", "appsettings.json");

        var fullPath = Path.GetFullPath(appSettingsPath);
        var json = File.ReadAllText(fullPath);
        var settings = JsonSerializer.Deserialize<AppSettings>(
            json,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });

        Assert.NotNull(settings);
        var selectors = settings.Prosoft.LoginButtonSelectors;
        Assert.Contains(selectors, s => s.NameContains == "OK");
        Assert.Contains(selectors, s => s.NameContains == "&OK");
        Assert.Contains(selectors, s => s.ClassNameContains == "FNBUTTON");
    }

    [Fact]
    public void ButtonFiltering_SelectsOkButtonOverProfileAndCancel()
    {
        // Mimic real dump from Prosoft login window
        var pwRect = new Win32Native.RECT { Left = 1033, Top = 462, Right = 1186, Bottom = 481 };
        int profileTop = 552;

        var profileLabel = new Win32Native.ChildButtonInfo(
            (IntPtr)0x130C8C, "Profile", "Button",
            new Win32Native.RECT { Left = 993, Top = 554, Right = 1027, Bottom = 570 }, 1003);

        var okButton = new Win32Native.ChildButtonInfo(
            (IntPtr)0xD0CAC, "", "Button",
            new Win32Native.RECT { Left = 1033, Top = 520, Right = 1108, Bottom = 543 }, 1038);

        var cancelButton = new Win32Native.ChildButtonInfo(
            (IntPtr)0x8055E, "", "Button",
            new Win32Native.RECT { Left = 1106, Top = 520, Right = 1181, Bottom = 543 }, 1010);

        var dbLogin = new Win32Native.ChildButtonInfo(
            (IntPtr)0x110D20, "DB Login", "Button",
            new Win32Native.RECT { Left = 955, Top = 669, Right = 1002, Bottom = 685 }, 1009);

        var allButtons = new List<Win32Native.ChildButtonInfo>
        {
            profileLabel,
            okButton,
            cancelButton,
            dbLogin
        };

        // Apply Win32 layout filtering
        var inBand = allButtons.Where(b =>
            b.Rect.Top >= pwRect.Bottom - 5 &&
            b.Rect.Bottom <= profileTop - 2 &&
            b.Rect.Left >= pwRect.Left - 15 &&
            (b.Rect.Right - b.Rect.Left) >= 45 &&
            (b.Rect.Right - b.Rect.Left) <= 120 &&
            (b.Rect.Bottom - b.Rect.Top) >= 18 &&
            (b.Rect.Bottom - b.Rect.Top) <= 35)
            .ToList();

        // Profile and DB Login must be excluded
        Assert.DoesNotContain(inBand, b => b.Text.Contains("Profile"));
        Assert.DoesNotContain(inBand, b => b.Text.Contains("DB Login"));

        // Only OK and Cancel remain in band
        Assert.Equal(2, inBand.Count);
        Assert.Contains(inBand, b => b.CtrlId == 1038);
        Assert.Contains(inBand, b => b.CtrlId == 1010);

        // Selection by ID 1038 or alignment selects OK button
        var selected = inBand.FirstOrDefault(b => b.CtrlId == 1038) ??
                       inBand.FirstOrDefault(b => Math.Abs(b.Rect.Left - pwRect.Left) <= 15);

        Assert.NotNull(selected);
        Assert.Equal((IntPtr)0xD0CAC, selected.Hwnd);
        Assert.Equal(1038, selected.CtrlId);
    }

    [Fact]
    public void InspectRunningProsoftMainWindow()
    {
        var proc = System.Diagnostics.Process.GetProcessesByName("myaccount").FirstOrDefault();
        if (proc == null) return;

        using var app = FlaUI.Core.Application.Attach(proc);
        using var automation = new FlaUI.UIA3.UIA3Automation();

        var logPath = Path.Combine(
            AppContext.BaseDirectory,
            "..", "..", "..", "..", "..",
            "logs", "prosoft-main-window-dump.txt");
        var fullPath = Path.GetFullPath(logPath);

        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"Prosoft Process: PID={proc.Id}");

        Win32Native.EnsureDefaultDesktop();

        var windows = new List<IntPtr>();
        var seen = new HashSet<IntPtr>();

        proc.Refresh();
        foreach (System.Diagnostics.ProcessThread thread in proc.Threads)
        {
            Win32Native.EnumThreadWindows((uint)thread.Id, (hwnd, _) =>
            {
                if (seen.Add(hwnd)) windows.Add(hwnd);
                return true;
            }, IntPtr.Zero);
        }

        Win32Native.EnumWindows((hwnd, _) =>
        {
            Win32Native.GetWindowThreadProcessId(hwnd, out var pid);
            if (pid == proc.Id && seen.Add(hwnd)) windows.Add(hwnd);
            return true;
        }, IntPtr.Zero);

        sb.AppendLine($"Total Windows found: {windows.Count}");

        foreach (var hwnd in windows)
        {
            var text = Win32Native.GetText(hwnd);
            var cls = Win32Native.GetClass(hwnd);
            var visible = Win32Native.IsWindowVisible(hwnd) || Win32Native.IsStyleVisible(hwnd);
            Win32Native.GetWindowRect(hwnd, out var rect);
            sb.AppendLine($"Window HWND=0x{hwnd.ToInt64():X}, Title='{text}', Class='{cls}', Visible={visible}, Rect=({rect.Left},{rect.Top},{rect.Right},{rect.Bottom})");

            if (visible)
            {
                // Enumerate Win32 children
                sb.AppendLine("  Win32 Children:");
                Win32Native.EnumChildWindows(hwnd, (childHwnd, _) =>
                {
                    var cText = Win32Native.GetText(childHwnd);
                    var cCls = Win32Native.GetClass(childHwnd);
                    var cId = Win32Native.GetDlgCtrlID(childHwnd);
                    Win32Native.GetWindowRect(childHwnd, out var cRect);
                    sb.AppendLine($"    [Child] HWND=0x{childHwnd.ToInt64():X}, Id={cId}, Class='{cCls}', Text='{cText}', Rect=({cRect.Left},{cRect.Top},{cRect.Right},{cRect.Bottom})");
                    return true;
                }, IntPtr.Zero);

                // Enumerate UIA elements
                try
                {
                    var element = automation.FromHandle(hwnd);
                    if (element != null)
                    {
                        var descendants = element.FindAllDescendants();
                        sb.AppendLine($"  UIA Descendants ({descendants.Length}):");
                        foreach (var d in descendants)
                        {
                            var r = d.BoundingRectangle;
                            sb.AppendLine($"    [UIA] Type={d.ControlType}, Name='{d.Name}', Class='{d.ClassName}', Rect=({r.Left},{r.Top},{r.Right},{r.Bottom})");
                        }
                    }
                }
                catch (Exception ex)
                {
                    sb.AppendLine($"  UIA Error: {ex.Message}");
                }
            }
            sb.AppendLine();
        }

        File.WriteAllText(fullPath, sb.ToString(), System.Text.Encoding.UTF8);
    }

    [Fact]
    public async Task ExportCurrentUiTree()
    {
        var proc = System.Diagnostics.Process.GetProcessesByName("myaccount").FirstOrDefault();
        if (proc == null) return;

        var service = new ProsoftAutomationService(new ProsoftOptions());
        var path = await service.ExportUiTreeAsync(CancellationToken.None);
        FileLogger.Log($"[Test Export] Exported to {path}");
    }

    [Fact]
    public void Win32Native_NewConstantsAndHelpers_HandleZeroGracefully()
    {
        Assert.Equal(0x08, Win32Native.VK_BACK);
        Assert.Equal(0x56, Win32Native.VK_V);
        Assert.Equal(0x70, Win32Native.VK_F2);
        Assert.Equal(0x000D, Win32Native.WM_GETTEXT);
        Assert.Equal(0x0302u, Win32Native.WM_PASTE);
        Assert.Equal(0x0146u, Win32Native.CB_GETCOUNT);

        Assert.Equal(string.Empty, Win32Native.GetEditText(IntPtr.Zero));
        Assert.Equal(string.Empty, Win32Native.GetComboBoxCurrentText(IntPtr.Zero));
        Assert.Empty(Win32Native.GetComboBoxItems(IntPtr.Zero));

        Assert.Equal(0x20, Win32Native.VK_SPACE);
        Assert.Equal(0x24, Win32Native.VK_HOME);
        Assert.Equal(0x26, Win32Native.VK_UP);
        Assert.Equal(0x28, Win32Native.VK_DOWN);
        Assert.Equal(0x014Fu, Win32Native.CB_SHOWDROPDOWN);
        Assert.Equal(0x018Bu, Win32Native.LB_GETCOUNT);
        Assert.Equal(0x130Cu, Win32Native.TCM_SETCURSEL);
        Assert.Equal(0x1330u, Win32Native.TCM_SETCURFOCUS);

        // Test SetClipboardTextSafe with empty text does not throw
        Win32Native.SetClipboardTextSafe(string.Empty);
    }

    [Fact]
    public void DialogButtons_Select_SelectsYesOnConfirmationAndOkOtherwise()
    {
        var yesBtn = new Win32Native.ChildButtonInfo(
            (IntPtr)0x100, "&Yes", "Button",
            new Win32Native.RECT { Left = 200, Top = 300, Right = 270, Bottom = 330 }, 6);

        var noBtn = new Win32Native.ChildButtonInfo(
            (IntPtr)0x200, "&No", "Button",
            new Win32Native.RECT { Left = 280, Top = 300, Right = 350, Bottom = 330 }, 7);

        var buttons = new List<Win32Native.ChildButtonInfo> { yesBtn, noBtn };

        // For confirmation prompt, must select Yes button
        var selected = DialogButtons.Select(buttons, isConfirmPrompt: true);
        Assert.NotNull(selected);
        Assert.Equal((IntPtr)0x100, selected.Hwnd);
        Assert.Equal(6, selected.CtrlId);

        // For non-confirmation dialog with OK button
        var okBtn = new Win32Native.ChildButtonInfo(
            (IntPtr)0x300, "OK", "Button",
            new Win32Native.RECT { Left = 250, Top = 300, Right = 320, Bottom = 330 }, 1);

        var okButtons = new List<Win32Native.ChildButtonInfo> { okBtn };
        var selectedOk = DialogButtons.Select(okButtons, isConfirmPrompt: false);
        Assert.NotNull(selectedOk);
        Assert.Equal((IntPtr)0x300, selectedOk.Hwnd);
        Assert.Equal(1, selectedOk.CtrlId);
    }

}




