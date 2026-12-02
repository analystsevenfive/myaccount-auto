using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Text;
using FlaUI.Core;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.Core.Input;
using FlaUI.Core.WindowsAPI;
using FlaUI.UIA3;
using ProsoftAutoLogin.Configuration;
using ProsoftAutoLogin.Data;
using ProsoftAutoLogin.Models;

namespace ProsoftAutoLogin.Automation;

public sealed partial class ProsoftAutomationService : IProsoftAutomationService
{
    private readonly ProsoftOptions _options;

    public ProsoftAutomationService(ProsoftOptions options)
    {
        _options = options;
    }

    public Task<LoginResult> LoginAsync(
        string? password,
        IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        return LoginAsync(null, password, null, progress, cancellationToken);
    }

    public Task<LoginResult> LoginAsync(
        string? username,
        string? password,
        IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        return LoginAsync(username, password, null, progress, cancellationToken);
    }

    public Task<LoginResult> LoginAsync(
        string? username,
        string? password,
        string? profile,
        IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        return Task.Run(
            () => LoginCoreAsync(username, password, profile, progress, cancellationToken),
            cancellationToken);
    }

    public Task<string> ExportUiTreeAsync(CancellationToken cancellationToken)
    {
        return Task.Run(
            () => ExportUiTreeCore(cancellationToken),
            cancellationToken);
    }

    private static void Report(IProgress<string>? progress, string message)
    {
        FileLogger.Log(message);
        progress?.Report(message);
    }

    private async Task<LoginResult> LoginCoreAsync(
        string? username,
        string? password,
        string? profile,
        IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        Report(progress, "กำลังค้นหา Prosoft process...");
        using var process = await FindProcessAsync(cancellationToken);

        Report(progress, $"พบ process: {process.ProcessName} (PID {process.Id})");
        using var application = Application.Attach(process);
        using var automation = new UIA3Automation();

        Report(progress, "กำลังค้นหาหน้า Login...");
        var loginWindow = await FindLoginWindowAsync(
            process,
            application,
            automation,
            cancellationToken);

        var loginWindowHandle = loginWindow.Properties.NativeWindowHandle.ValueOrDefault;
        if (loginWindowHandle != IntPtr.Zero)
        {
            Win32Native.SetForegroundWindow(loginWindowHandle);
        }

        DumpLoginWindowControls(loginWindow, loginWindowHandle);

        AutomationElement? profileElement = null;
        if (!string.IsNullOrWhiteSpace(profile))
        {
            Report(progress, "กำลังค้นหาช่อง Profile...");
            profileElement = FindWithStrategies(
                loginWindow,
                _options.ProfileSelectors);

            if (profileElement is not null)
            {
                Report(progress, $"กำลังเลือก Profile: {profile}...");
                SetProfile(profileElement, profile);
            }
            else
            {
                Report(progress, "ไม่พบช่อง Profile จะใช้ค่าเดิมที่เลือกไว้");
            }
        }
        else
        {
            profileElement = FindWithStrategies(loginWindow, _options.ProfileSelectors);
        }

        if (!string.IsNullOrWhiteSpace(username))
        {
            Report(progress, "กำลังค้นหาช่อง User Name...");
            var userNameElement = FindWithStrategies(
                loginWindow,
                _options.UserNameSelectors);

            if (userNameElement is not null)
            {
                Report(progress, $"กำลังตั้งค่า User Name: {username}...");
                SetUserName(userNameElement, username);
            }
            else
            {
                Report(progress, "ไม่พบช่อง User Name จะใช้ค่าเดิมที่เลือกไว้");
            }
        }

        Report(progress, "กำลังค้นหาช่อง Password...");
        var passwordElement = FindWithStrategies(
            loginWindow,
            _options.PasswordSelectors);

        if (passwordElement is null)
        {
            // Check if Prosoft is already logged in to the main window
            var isAlreadyLoggedIn = ContainsAny(loginWindow.Title, _options.SuccessWindowTitleContains) ||
                                    Contains(loginWindow.Title, "บริษัท") ||
                                    loginWindow.ClassName == "FNWND380";

            if (isAlreadyLoggedIn)
            {
                Report(progress, "Prosoft เข้าสู่ระบบอยู่แล้ว — ข้ามขั้นตอนกรอกรหัสผ่าน...");
                return LoginResult.Success("Prosoft เข้าสู่ระบบอยู่แล้ว");
            }

            return LoginResult.Error(
                "ไม่พบช่อง Password — กรุณากด Export UI Tree แล้วปรับ passwordSelectors ใน appsettings.json");
        }

        if (string.IsNullOrWhiteSpace(password))
        {
            return LoginResult.Error("กรุณากรอกรหัสผ่านเพื่อเข้าสู่ระบบ Prosoft");
        }

        Report(progress, "กำลังกรอกรหัสผ่าน...");
        SetPassword(passwordElement, password);

        Report(progress, "กำลังค้นหาและกดปุ่ม OK เพื่อเข้าสู่ระบบ...");

        var pwRect = passwordElement.BoundingRectangle;
        var profileTop = profileElement != null && !profileElement.BoundingRectangle.IsEmpty
            ? (int)profileElement.BoundingRectangle.Top
            : (int)pwRect.Bottom + 120;

        // Bring login window to foreground before clicking
        if (loginWindowHandle != IntPtr.Zero)
        {
            Win32Native.SetForegroundWindow(loginWindowHandle);
        }

        // Strategy 1: Layout-based UIA search between password and profile
        var loginButton = FindOkButtonByLayout(loginWindow, passwordElement, profileElement);

        // Strategy 2: Selector-based UIA search (excluding non-OK buttons like "DB Login")
        if (loginButton is null)
        {
            var rawButton = FindWithStrategies(loginWindow, _options.LoginButtonSelectors);
            if (rawButton is not null &&
                !rawButton.Name.Contains("Login", StringComparison.OrdinalIgnoreCase) &&
                !rawButton.Name.Contains("Admin", StringComparison.OrdinalIgnoreCase) &&
                !rawButton.Name.Contains("Profile", StringComparison.OrdinalIgnoreCase))
            {
                loginButton = rawButton;
            }
        }

        // Strategy 3: Win32 Layout-based child search
        var pwNativeRect = new Win32Native.RECT
        {
            Left = (int)pwRect.Left,
            Top = (int)pwRect.Top,
            Right = (int)pwRect.Right,
            Bottom = (int)pwRect.Bottom
        };
        var okButtonHwnd = loginWindowHandle != IntPtr.Zero
            ? Win32Native.FindOkButtonByLayout(loginWindowHandle, pwNativeRect, profileTop)
            : IntPtr.Zero;

        // Strategy 4: Win32 Text/ID child search
        if (okButtonHwnd == IntPtr.Zero && loginWindowHandle != IntPtr.Zero)
        {
            okButtonHwnd = Win32Native.FindOkButtonHwnd(loginWindowHandle);
        }

        var submitTriggered = false;

        if (loginButton is not null)
        {
            Report(progress, $"พบปุ่ม OK '{loginButton.Name}' ({loginButton.ClassName}) กำลังกด (UIA)...");
            InvokeOrClick(loginButton);
            submitTriggered = true;
        }
        else if (okButtonHwnd != IntPtr.Zero)
        {
            Report(progress, $"กำลังกดปุ่ม OK (Win32 HWND 0x{okButtonHwnd.ToInt64():X})...");
            Win32Native.ClickButtonHwnd(okButtonHwnd, loginWindowHandle);
            submitTriggered = true;
        }

        if (!submitTriggered)
        {
            // Calculate physical screen click coordinates as reliable fallback
            int clickX, clickY;
            if (loginButton is not null && !loginButton.BoundingRectangle.IsEmpty)
            {
                clickX = (int)(loginButton.BoundingRectangle.Left + loginButton.BoundingRectangle.Width / 2);
                clickY = (int)(loginButton.BoundingRectangle.Top + loginButton.BoundingRectangle.Height / 2);
            }
            else if (okButtonHwnd != IntPtr.Zero && Win32Native.GetWindowRect(okButtonHwnd, out var okRect))
            {
                clickX = (okRect.Left + okRect.Right) / 2;
                clickY = (okRect.Top + okRect.Bottom) / 2;
            }
            else
            {
                // OK button is aligned with password field left (1033) + half of button width (~37)
                // Vertically it is between password bottom (481) and profile top (552) -> ~531
                clickX = (int)(pwRect.Left + 37);
                clickY = (int)((pwRect.Bottom + profileTop) / 2);
            }

            Report(progress, $"ส่งคำสั่งคลิกปุ่ม OK ที่ตำแหน่ง ({clickX}, {clickY})...");
            try
            {
                await Win32Native.ClickScreenPointAsync(clickX, clickY, cancellationToken);
            }
            catch (Exception ex)
            {
                FileLogger.Log($"[MouseClick ERROR] {ex.Message}");
            }
        }

        if (!submitTriggered)
        {
            try
            {
                Keyboard.Type(VirtualKeyShort.ENTER);
            }
            catch { }
        }

        Report(progress, "ส่งคำสั่ง Login แล้ว กำลังรอผลลัพธ์...");
        return await WaitForResultAsync(
            process,
            application,
            automation,
            loginWindowHandle,
            cancellationToken);
    }

    private async Task<Process> FindProcessAsync(CancellationToken cancellationToken)
    {
        var existing = FindCurrentProcess();
        if (existing is not null)
        {
            return existing;
        }

        var defaultPath = @"C:\Program Files (x86)\Prosoft\myAccount\Bin\myaccount.exe";
        var exePath = !string.IsNullOrWhiteSpace(_options.ExecutablePath) && File.Exists(_options.ExecutablePath)
            ? _options.ExecutablePath
            : (File.Exists(defaultPath) ? defaultPath : null);

        if (!string.IsNullOrEmpty(exePath))
        {
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = exePath,
                    WorkingDirectory = Path.GetDirectoryName(exePath) ?? string.Empty,
                    UseShellExecute = true
                });
            }
            catch { }
        }

        var process = await AutomationWait.UntilNotNullAsync(
            FindCurrentProcess,
            TimeSpan.FromSeconds(_options.AttachTimeoutSeconds),
            GetPollInterval(),
            cancellationToken);

        if (process is not null)
        {
            return process;
        }

        throw new InvalidOperationException(
            "ไม่พบโปรแกรม Prosoft myAccount ที่เปิดอยู่ กรุณาเปิดโปรแกรม Prosoft ให้แสดงหน้า Login แล้วลองใหม่อีกครั้ง");
    }

    private Process? FindCurrentProcess()
    {
        foreach (var processName in _options.ProcessNames.Where(x => !string.IsNullOrWhiteSpace(x)))
        {
            var processes = Process.GetProcessesByName(processName);
            foreach (var process in processes)
            {
                try
                {
                    if (process.HasExited || process.Threads.Count == 0)
                    {
                        try { process.Kill(); } catch { }
                        continue;
                    }
                    return process;
                }
                catch
                {
                    continue;
                }
            }
        }
        return null;
    }

    private async Task<Window> FindLoginWindowAsync(
        Process process,
        Application application,
        UIA3Automation automation,
        CancellationToken cancellationToken)
    {
        Window? Probe()
        {
            var windows = GetProcessWindows(process, application, automation);

            // 1. Prefer a window that contains the password field (true login window)
            var windowWithPassword = windows.FirstOrDefault(window =>
                FindWithStrategies(window, _options.PasswordSelectors) is not null);

            if (windowWithPassword is not null)
            {
                return windowWithPassword;
            }

            // 2. Window titled "Login"
            var loginTitledWindow = windows.FirstOrDefault(window =>
                Contains(window.Title, "Login") || Contains(window.Title, "เข้าสู่ระบบ"));

            if (loginTitledWindow is not null)
            {
                return loginTitledWindow;
            }

            // 3. If main window is open, Prosoft is already logged in
            var mainWindow = windows.FirstOrDefault(window =>
                ContainsAny(window.Title, _options.SuccessWindowTitleContains) ||
                Contains(window.Title, "บริษัท") ||
                window.ClassName == "FNWND380");

            if (mainWindow is not null)
            {
                return mainWindow;
            }

            if (windows.Count == 1)
            {
                return windows[0];
            }

            var candidate = windows.FirstOrDefault(w => !string.IsNullOrWhiteSpace(w.Title) || !string.IsNullOrWhiteSpace(w.ClassName));
            if (candidate is not null && windows.Count > 0)
            {
                return candidate;
            }

            return null;
        }

        var window = await AutomationWait.UntilNotNullAsync(
            Probe,
            TimeSpan.FromSeconds(_options.AttachTimeoutSeconds),
            GetPollInterval(),
            cancellationToken);

        if (window is not null)
        {
            return window;
        }

        throw new InvalidOperationException(
            "ไม่พบหน้า Login ของ Prosoft กรุณาเปิดหน้า Login แล้วลองใหม่ หรือปรับ loginWindowTitleContains");
    }

    private async Task<LoginResult> WaitForResultAsync(
        Process process,
        Application application,
        UIA3Automation automation,
        IntPtr loginWindowHandle,
        CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow.AddSeconds(_options.ResultTimeoutSeconds);

        while (DateTime.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var windows = GetProcessWindows(process, application, automation);

            var dialog = windows.FirstOrDefault(window =>
                window.Properties.NativeWindowHandle.ValueOrDefault != loginWindowHandle &&
                HasNamedDialogButton(window));

            if (dialog is not null)
            {
                var message = ReadDialogText(dialog);
                return LoginResult.Error(
                    string.IsNullOrWhiteSpace(message)
                        ? "Prosoft แสดง popup หลัง Login กรุณาตรวจข้อความบนหน้าจอ"
                        : $"Prosoft: {message}");
            }

            var successWindow = windows.FirstOrDefault(window =>
                window.Properties.NativeWindowHandle.ValueOrDefault != loginWindowHandle &&
                ContainsAny(window.Title, _options.SuccessWindowTitleContains));

            if (successWindow is not null)
            {
                return LoginResult.Success("Login สำเร็จ — พบหน้าหลักของ Prosoft");
            }

            var loginWindowStillExists = windows.Any(window =>
                window.Properties.NativeWindowHandle.ValueOrDefault == loginWindowHandle);

            if (!loginWindowStillExists)
            {
                return LoginResult.Success("Login สำเร็จ — หน้า Login ปิดแล้ว");
            }

            var currentLoginWindow = windows.FirstOrDefault(window =>
                window.Properties.NativeWindowHandle.ValueOrDefault == loginWindowHandle);

            if (currentLoginWindow is not null &&
                FindWithStrategies(currentLoginWindow, _options.PasswordSelectors) is null)
            {
                return LoginResult.Success(
                    "Login สำเร็จ — หน้าต่างเดิมเปลี่ยนออกจากหน้า Login แล้ว");
            }

            await Task.Delay(_options.PollIntervalMilliseconds, cancellationToken);
        }

        return LoginResult.Timeout(
            $"กด Login แล้ว แต่ยังยืนยันผลไม่ได้ภายใน {_options.ResultTimeoutSeconds} วินาที " +
            "กรุณาตรวจหน้าจอ Prosoft และตั้งค่า successWindowTitleContains");
    }

    private string ExportUiTreeCore(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        using var process = FindExistingProcess();
        using var application = Application.Attach(process);
        using var automation = new UIA3Automation();

        var projectLogsDirectory = Path.Combine(Directory.GetCurrentDirectory(), "logs");
        var outputDirectory = Directory.Exists(projectLogsDirectory)
            ? projectLogsDirectory
            : Path.Combine(AppContext.BaseDirectory, "logs");
        Directory.CreateDirectory(outputDirectory);

        var outputPath = Path.Combine(
            outputDirectory,
            $"ui-tree-{DateTime.Now:yyyyMMdd-HHmmss}.txt");

        var output = new StringBuilder();
        output.AppendLine("Prosoft UI Tree (metadata only — input values are not collected)");
        output.AppendLine($"CapturedAt: {DateTimeOffset.Now:O}");
        output.AppendLine($"Process: {process.ProcessName} PID={process.Id}");
        output.AppendLine();

        var windows = GetProcessWindows(process, application, automation);
        output.AppendLine($"Found {windows.Count} window(s) for process {process.ProcessName} (PID {process.Id})");
        output.AppendLine();

        foreach (var window in windows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var windowHandle = window.Properties.NativeWindowHandle.ValueOrDefault;
            output.AppendLine($"Window HWND: 0x{windowHandle.ToInt64():X}, Title: \"{window.Title}\", Class: \"{window.ClassName}\"");

            AppendElement(output, window, 0, cancellationToken);

            if (windowHandle != IntPtr.Zero)
            {
                output.AppendLine("  Win32 Child Windows:");
                Win32Native.EnumChildWindows(windowHandle, (childHwnd, _) =>
                {
                    var cClass = Win32Native.GetClass(childHwnd);
                    var cText = Win32Native.GetText(childHwnd);
                    var parent = Win32Native.GetParent(childHwnd);
                    var isPw = Win32Native.IsPasswordEdit(childHwnd);
                    var isComboChild = Win32Native.IsChildOfComboBox(childHwnd);
                    output.AppendLine($"    - HWND: 0x{childHwnd.ToInt64():X} | Parent: 0x{parent.ToInt64():X} | Class: \"{cClass}\" | Text: \"{(isPw ? "***" : cText)}\" | IsPassword: {isPw} | IsComboChild: {isComboChild}");
                    return true;
                }, IntPtr.Zero);
            }
            output.AppendLine();
        }

        File.WriteAllText(outputPath, output.ToString(), Encoding.UTF8);
        return outputPath;
    }

    private Process FindExistingProcess()
    {
        var proc = FindCurrentProcess();
        if (proc is not null) return proc;

        throw new InvalidOperationException(
            "ไม่พบโปรแกรม Prosoft myAccount ที่เปิดอยู่ กรุณาเปิดโปรแกรม Prosoft ให้แสดงหน้า Login แล้วลองใหม่อีกครั้ง");
    }

    private static List<Window> GetProcessWindows(
        Process process,
        Application application,
        UIA3Automation automation)
    {
        var result = new List<Window>();
        var seenHandles = new HashSet<IntPtr>();

        void TryAdd(IntPtr hWnd)
        {
            if (hWnd == IntPtr.Zero || seenHandles.Contains(hWnd)) return;
            if (!Win32Native.IsWindowVisible(hWnd) && !Win32Native.IsStyleVisible(hWnd)) return;

            try
            {
                var element = automation.FromHandle(hWnd);
                if (element != null)
                {
                    seenHandles.Add(hWnd);
                    result.Add(element.AsWindow());
                }
            }
            catch { }
        }

        try
        {
            foreach (var win in application.GetAllTopLevelWindows(automation))
            {
                var h = win.Properties.NativeWindowHandle.ValueOrDefault;
                if (h != IntPtr.Zero && seenHandles.Add(h))
                {
                    result.Add(win);
                }
            }
        }
        catch { }

        try
        {
            process.Refresh();
            foreach (ProcessThread thread in process.Threads)
            {
                Win32Native.EnumThreadWindows((uint)thread.Id, (hWnd, _) =>
                {
                    TryAdd(hWnd);
                    return true;
                }, IntPtr.Zero);
            }
        }
        catch { }

        try
        {
            Win32Native.EnumWindows((hWnd, _) =>
            {
                Win32Native.GetWindowThreadProcessId(hWnd, out var pid);
                if (pid == process.Id)
                {
                    TryAdd(hWnd);
                }
                return true;
            }, IntPtr.Zero);
        }
        catch { }

        if (result.Count == 0)
        {
            try
            {
                Win32Native.EnumWindows((hWnd, _) =>
                {
                    Win32Native.GetWindowThreadProcessId(hWnd, out var pid);
                    if (pid == process.Id && !seenHandles.Contains(hWnd))
                    {
                        try
                        {
                            var element = automation.FromHandle(hWnd);
                            if (element != null)
                            {
                                seenHandles.Add(hWnd);
                                result.Add(element.AsWindow());
                            }
                        }
                        catch { }
                    }
                    return true;
                }, IntPtr.Zero);
            }
            catch { }
        }

        return result;
    }

    private static AutomationElement? FindWithStrategies(
        AutomationElement root,
        IReadOnlyList<ControlSelector> strategies)
    {
        var elements = new List<AutomationElement>();

        try
        {
            elements.AddRange(root.FindAllDescendants());
        }
        catch
        {
        }

        try
        {
            var rootHandle = root.Properties.NativeWindowHandle.ValueOrDefault;
            if (rootHandle != IntPtr.Zero)
            {
                var automation = root.Automation;
                Win32Native.EnumChildWindows(rootHandle, (childHwnd, _) =>
                {
                    try
                    {
                        var childElement = automation.FromHandle(childHwnd);
                        if (childElement != null && !elements.Any(e => e.Properties.NativeWindowHandle.ValueOrDefault == childHwnd))
                        {
                            elements.Add(childElement);
                        }
                    }
                    catch { }
                    return true;
                }, IntPtr.Zero);
            }
        }
        catch
        {
        }

        foreach (var selector in strategies)
        {
            var matches = elements.Where(element => Matches(element, selector))
                .OrderBy(element =>
                {
                    try { return element.BoundingRectangle.Top; } catch { return 0; }
                })
                .ToArray();

            if (selector.Index >= 0 && selector.Index < matches.Length)
            {
                return matches[selector.Index];
            }
        }

        return null;
    }

    private static void DumpLoginWindowControls(Window loginWindow, IntPtr loginWindowHandle)
    {
        try
        {
            FileLogger.Log($"[DUMP] LoginWindow HWND=0x{loginWindowHandle.ToInt64():X}, Title='{loginWindow.Title}', Class='{loginWindow.ClassName}', Bounds={loginWindow.BoundingRectangle}");

            if (loginWindowHandle != IntPtr.Zero)
            {
                Win32Native.EnumChildWindows(loginWindowHandle, (childHwnd, _) =>
                {
                    var cClass = Win32Native.GetClass(childHwnd);
                    var cText = Win32Native.GetText(childHwnd);
                    var ctrlId = Win32Native.GetDlgCtrlID(childHwnd);
                    Win32Native.GetWindowRect(childHwnd, out var rect);
                    FileLogger.Log($"  [CHILD] HWND=0x{childHwnd.ToInt64():X}, Class='{cClass}', Text='{cText}', Id={ctrlId}, Rect=({rect.Left},{rect.Top},{rect.Right},{rect.Bottom})");
                    return true;
                }, IntPtr.Zero);
            }
        }
        catch (Exception ex)
        {
            FileLogger.Log($"[DUMP ERROR] {ex.Message}");
        }
    }

    private static AutomationElement? FindOkButtonByLayout(
        Window loginWindow,
        AutomationElement passwordElement,
        AutomationElement? profileElement)
    {
        try
        {
            var pwRect = passwordElement.BoundingRectangle;
            if (pwRect.IsEmpty) return null;

            var profileTop = profileElement != null && !profileElement.BoundingRectangle.IsEmpty
                ? profileElement.BoundingRectangle.Top
                : pwRect.Bottom + 120;

            var allElements = loginWindow.FindAllDescendants();

            // Find buttons strictly between password field and profile field
            var candidates = allElements.Where(e =>
            {
                var r = e.BoundingRectangle;
                if (r.IsEmpty) return false;

                // Must be vertically between password.Bottom and profile.Top (strictly above profile)
                bool verticalMatch = r.Top >= pwRect.Bottom - 5 && r.Bottom <= profileTop - 2;

                // Must be on the right side aligned near password field
                bool horizontalMatch = r.Left >= pwRect.Left - 15;

                // Typical button size: width 45-120, height 18-35
                bool sizeMatch = r.Width >= 45 && r.Width <= 120 && r.Height >= 18 && r.Height <= 35;

                // Reject input fields
                bool notInput = e.ControlType != ControlType.Edit &&
                                e.ControlType != ControlType.ComboBox &&
                                e.ControlType != ControlType.CheckBox;

                // Reject known non-OK labels/buttons
                var name = e.Name?.Trim() ?? string.Empty;
                bool notIgnoredName = !name.Contains("Cancel", StringComparison.OrdinalIgnoreCase) &&
                                     !name.Contains("ยกเลิก", StringComparison.OrdinalIgnoreCase) &&
                                     !name.Contains("Profile", StringComparison.OrdinalIgnoreCase) &&
                                     !name.Contains("Server", StringComparison.OrdinalIgnoreCase) &&
                                     !name.Contains("Register", StringComparison.OrdinalIgnoreCase) &&
                                     !name.Contains("Delete", StringComparison.OrdinalIgnoreCase) &&
                                     !name.Contains("Demo", StringComparison.OrdinalIgnoreCase) &&
                                     !name.Contains("New", StringComparison.OrdinalIgnoreCase) &&
                                     !name.Contains("User", StringComparison.OrdinalIgnoreCase) &&
                                     !name.Contains("Password", StringComparison.OrdinalIgnoreCase) &&
                                     !name.Contains("Database", StringComparison.OrdinalIgnoreCase) &&
                                     !name.Contains("DBMS", StringComparison.OrdinalIgnoreCase) &&
                                     !name.Contains("Login", StringComparison.OrdinalIgnoreCase) &&
                                     !name.Contains("Admin", StringComparison.OrdinalIgnoreCase) &&
                                     !name.Contains("picture", StringComparison.OrdinalIgnoreCase) &&
                                     !name.Equals(">>", StringComparison.OrdinalIgnoreCase) &&
                                     !name.Equals("<<", StringComparison.OrdinalIgnoreCase) &&
                                     !name.Equals("...", StringComparison.OrdinalIgnoreCase);

                return verticalMatch && horizontalMatch && sizeMatch && notInput && notIgnoredName;
            })
            .OrderBy(e => e.BoundingRectangle.Left)
            .ToList();

            FileLogger.Log($"[FindOkButtonByLayout] Found {candidates.Count} candidates in button zone: " +
                string.Join(", ", candidates.Select(c => $"'{c.Name}' ({c.ClassName}, {c.ControlType}, X={c.BoundingRectangle.Left}, Y={c.BoundingRectangle.Top})")));

            // If there's an explicit "OK" or "&OK", pick it
            var okNamed = candidates.FirstOrDefault(c =>
                c.Name.Equals("OK", StringComparison.OrdinalIgnoreCase) ||
                c.Name.Equals("&OK", StringComparison.OrdinalIgnoreCase) ||
                c.Name.Equals("ตกลง", StringComparison.OrdinalIgnoreCase));
            if (okNamed != null) return okNamed;

            // Preferred: button horizontally aligned with password field (Left difference <= 15)
            // In Prosoft, Password Edit Left = 1033, OK Button Left = 1033!
            var alignedWithPw = candidates.FirstOrDefault(c =>
                Math.Abs(c.BoundingRectangle.Left - pwRect.Left) <= 15);
            if (alignedWithPw != null) return alignedWithPw;

            // Otherwise, leftmost candidate
            return candidates.FirstOrDefault();
        }
        catch (Exception ex)
        {
            FileLogger.Log($"[FindOkButtonByLayout ERROR] {ex.Message}");
            return null;
        }
    }

    private static bool Matches(AutomationElement element, ControlSelector selector)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(selector.AutomationId) &&
                !string.Equals(
                    element.AutomationId,
                    selector.AutomationId,
                    StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (!string.IsNullOrWhiteSpace(selector.NameContains))
            {
                var name = element.Name;
                var handle = element.Properties.NativeWindowHandle.ValueOrDefault;
                if (string.IsNullOrWhiteSpace(name) && handle != IntPtr.Zero)
                {
                    name = Win32Native.GetText(handle);
                }

                var cleanName = name?.Replace("&", string.Empty).Trim();
                var cleanTarget = selector.NameContains.Replace("&", string.Empty).Trim();

                if (!Contains(cleanName, cleanTarget))
                {
                    return false;
                }
            }

            if (!string.IsNullOrWhiteSpace(selector.ClassNameContains))
            {
                var className = element.ClassName;
                var handle = element.Properties.NativeWindowHandle.ValueOrDefault;
                if (string.IsNullOrWhiteSpace(className) && handle != IntPtr.Zero)
                {
                    className = Win32Native.GetClass(handle);
                }

                if (!Contains(className, selector.ClassNameContains))
                {
                    return false;
                }
            }

            if (!string.IsNullOrWhiteSpace(selector.ControlType))
            {
                if (!Enum.TryParse<ControlType>(
                        selector.ControlType,
                        ignoreCase: true,
                        out var expectedType) ||
                    element.ControlType != expectedType)
                {
                    var className = element.ClassName ?? string.Empty;
                    var handle = element.Properties.NativeWindowHandle.ValueOrDefault;
                    if (string.IsNullOrWhiteSpace(className) && handle != IntPtr.Zero)
                    {
                        className = Win32Native.GetClass(handle);
                    }

                    bool classMatches = false;
                    if (expectedType == ControlType.Edit && (className.Contains("Edit", StringComparison.OrdinalIgnoreCase) || className.Contains("FNEDIT", StringComparison.OrdinalIgnoreCase)))
                    {
                        classMatches = true;
                    }
                    else if (expectedType == ControlType.Button && (className.Contains("Button", StringComparison.OrdinalIgnoreCase) || className.StartsWith("FN", StringComparison.OrdinalIgnoreCase) || element.ControlType == ControlType.Custom || element.ControlType == ControlType.Pane))
                    {
                        classMatches = true;
                    }
                    else if (expectedType == ControlType.ComboBox && (className.Contains("Combo", StringComparison.OrdinalIgnoreCase) || className.Contains("FNCOMBO", StringComparison.OrdinalIgnoreCase)))
                    {
                        classMatches = true;
                    }

                    if (!classMatches)
                    {
                        return false;
                    }
                }
            }

            if (selector.ExcludeComboBoxChildren == true)
            {
                var handle = element.Properties.NativeWindowHandle.ValueOrDefault;
                if (handle != IntPtr.Zero && Win32Native.IsChildOfComboBox(handle))
                {
                    return false;
                }
            }

            if (selector.IsPassword.HasValue)
            {
                var handle = element.Properties.NativeWindowHandle.ValueOrDefault;
                bool isPw = element.Properties.IsPassword.ValueOrDefault || (handle != IntPtr.Zero && Win32Native.IsPasswordEdit(handle));
                if (isPw != selector.IsPassword.Value)
                {
                    return false;
                }
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void SetProfile(AutomationElement element, string profile)
    {
        var handle = element.Properties.NativeWindowHandle.ValueOrDefault;
        if (handle != IntPtr.Zero)
        {
            var targetCombo = Win32Native.IsChildOfComboBox(handle) ? Win32Native.GetParent(handle) : handle;
            if (Win32Native.SelectComboBoxItem(targetCombo, profile))
            {
                return;
            }
        }

        try
        {
            if (element.ControlType == ControlType.ComboBox)
            {
                var comboBox = element.AsComboBox();
                var matchingItem = comboBox.Items.FirstOrDefault(item =>
                    string.Equals(item.Text?.Trim(), profile.Trim(), StringComparison.OrdinalIgnoreCase));

                if (matchingItem is not null)
                {
                    matchingItem.Select();
                    return;
                }
            }
        }
        catch
        {
        }

        try
        {
            var textBox = element.AsTextBox();
            textBox.Text = profile;
            return;
        }
        catch
        {
        }

        try
        {
            element.Focus();
            Keyboard.Press(VirtualKeyShort.CONTROL);
            Keyboard.Type(VirtualKeyShort.KEY_A);
            Keyboard.Release(VirtualKeyShort.CONTROL);
            Keyboard.Type(profile);
            Keyboard.Type(VirtualKeyShort.TAB);
        }
        catch
        {
        }
    }

    private static void SetUserName(AutomationElement element, string username)
    {
        var handle = element.Properties.NativeWindowHandle.ValueOrDefault;
        if (handle != IntPtr.Zero)
        {
            var targetCombo = Win32Native.IsChildOfComboBox(handle) ? Win32Native.GetParent(handle) : handle;
            if (Win32Native.SelectComboBoxItem(targetCombo, username))
            {
                return;
            }
        }

        try
        {
            if (element.ControlType == ControlType.ComboBox)
            {
                var comboBox = element.AsComboBox();
                var matchingItem = comboBox.Items.FirstOrDefault(item =>
                    string.Equals(item.Text?.Trim(), username.Trim(), StringComparison.OrdinalIgnoreCase));

                if (matchingItem is not null)
                {
                    matchingItem.Select();
                    return;
                }
            }
        }
        catch
        {
        }

        try
        {
            var textBox = element.AsTextBox();
            textBox.Text = username;
            return;
        }
        catch
        {
        }

        try
        {
            element.Focus();
            Keyboard.Press(VirtualKeyShort.CONTROL);
            Keyboard.Type(VirtualKeyShort.KEY_A);
            Keyboard.Release(VirtualKeyShort.CONTROL);
            Keyboard.Type(username);
            Keyboard.Type(VirtualKeyShort.TAB);
        }
        catch
        {
        }
    }

    private static void SetPassword(AutomationElement element, string password)
    {
        try
        {
            var textBox = element.AsTextBox();
            textBox.Text = password;
            return;
        }
        catch
        {
            // Some legacy controls do not expose ValuePattern.
        }

        element.Focus();
        try
        {
            Keyboard.Press(VirtualKeyShort.CONTROL);
            Keyboard.Type(VirtualKeyShort.KEY_A);
            Keyboard.Release(VirtualKeyShort.CONTROL);
            Keyboard.Type(VirtualKeyShort.BACK);
        }
        catch
        {
        }

        Keyboard.Type(password);
    }

    private static void InvokeOrClick(AutomationElement element)
    {
        var handle = element.Properties.NativeWindowHandle.ValueOrDefault;
        if (handle != IntPtr.Zero)
        {
            var parent = Win32Native.GetParent(handle);
            Win32Native.ClickButtonHwnd(handle, parent);
        }

        try
        {
            element.Focus();
        }
        catch { }

        try
        {
            element.AsButton().Invoke();
        }
        catch
        {
        }

        try
        {
            element.Click();
        }
        catch
        {
        }

        if (handle != IntPtr.Zero)
        {
            try
            {
                Win32Native.ClickAt(handle, 10, 10);
            }
            catch { }
        }
    }

    private bool HasNamedDialogButton(Window window)
    {
        try
        {
            return window.FindAllDescendants()
                .Where(element => element.ControlType == ControlType.Button)
                .Any(element => _options.DialogButtonNames.Any(name =>
                    string.Equals(element.Name, name, StringComparison.OrdinalIgnoreCase)));
        }
        catch
        {
            return false;
        }
    }

    private static string ReadDialogText(Window dialog)
    {
        try
        {
            return string.Join(
                " ",
                dialog.FindAllDescendants()
                    .Where(element => element.ControlType == ControlType.Text)
                    .Select(element => element.Name?.Trim())
                    .Where(name => !string.IsNullOrWhiteSpace(name))
                    .Distinct(StringComparer.OrdinalIgnoreCase));
        }
        catch
        {
            return string.Empty;
        }
    }

    private static void AppendElement(
        StringBuilder output,
        AutomationElement element,
        int depth,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            output.Append(' ', depth * 2);
            output.Append("- Type=").Append(Safe(() => element.ControlType.ToString()));
            output.Append(" | Name=").Append(Quote(Safe(() => element.Name)));
            output.Append(" | AutomationId=").Append(Quote(Safe(() => element.AutomationId)));
            output.Append(" | ClassName=").Append(Quote(Safe(() => element.ClassName)));
            output.Append(" | Handle=").Append(Safe(() => element.Properties.NativeWindowHandle.ValueOrDefault.ToString()));
            output.AppendLine();

            if (depth >= 12)
            {
                return;
            }

            foreach (var child in element.FindAllChildren())
            {
                AppendElement(output, child, depth + 1, cancellationToken);
            }
        }
        catch (Exception ex)
        {
            output.Append(' ', (depth + 1) * 2);
            output.AppendLine($"[unavailable: {ex.GetType().Name}]");
        }
    }

    private static bool ContainsAny(string? value, IEnumerable<string> candidates)
    {
        return candidates
            .Where(candidate => !string.IsNullOrWhiteSpace(candidate))
            .Any(candidate => Contains(value, candidate));
    }

    private static bool Contains(string? value, string candidate)
    {
        return value?.Contains(candidate, StringComparison.OrdinalIgnoreCase) == true;
    }

    private static string Safe(Func<string?> valueFactory)
    {
        try
        {
            return valueFactory() ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static string Quote(string value)
    {
        return $"\"{value.Replace("\"", "\\\"")}\"";
    }

    private async Task<Window> FindMainWindowAsync(
        Process process,
        Application application,
        UIA3Automation automation,
        CancellationToken cancellationToken)
    {
        Window? Probe()
        {
            var windows = GetProcessWindows(process, application, automation);

            // 1. Main window matching SuccessWindowTitleContains, "บริษัท", or FNWND380 without password field
            var mainWindow = windows.FirstOrDefault(window =>
                (ContainsAny(window.Title, _options.SuccessWindowTitleContains) ||
                 Contains(window.Title, "บริษัท") ||
                 window.ClassName == "FNWND380") &&
                FindWithStrategies(window, _options.PasswordSelectors) is null);

            if (mainWindow is not null)
            {
                return mainWindow;
            }

            // 2. Any window with non-empty title that is not login or dialog
            var candidate = windows.FirstOrDefault(w =>
                !string.IsNullOrWhiteSpace(w.Title) &&
                !Contains(w.Title, "Login") &&
                !HasNamedDialogButton(w));

            if (candidate is not null)
            {
                return candidate;
            }

            return null;
        }

        var window = await AutomationWait.UntilNotNullAsync(
            Probe,
            TimeSpan.FromSeconds(_options.AttachTimeoutSeconds),
            GetPollInterval(),
            cancellationToken);

        if (window is not null)
        {
            return window;
        }

        var anyWindows = GetProcessWindows(process, application, automation);
        if (anyWindows.Count > 0)
        {
            return anyWindows[0];
        }

        throw new InvalidOperationException(
            "ไม่พบหน้าต่างหลักของ Prosoft กรุณาตรวจสอบว่าโปรแกรม Prosoft ได้ Login เข้าสู่ระบบเรียบร้อยแล้ว");
    }

    private TimeSpan GetPollInterval()
    {
        return TimeSpan.FromMilliseconds(Math.Clamp(_options.PollIntervalMilliseconds, 50, 1000));
    }

    private static AutomationElement? FindElementByCandidates(
        AutomationElement root,
        IEnumerable<string> candidates)
    {
        var candidateList = candidates
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .ToList();

        if (candidateList.Count == 0) return null;

        var allElements = new List<AutomationElement>();
        try
        {
            allElements.AddRange(root.FindAllDescendants());
        }
        catch { }

        try
        {
            var rootHandle = root.Properties.NativeWindowHandle.ValueOrDefault;
            if (rootHandle != IntPtr.Zero)
            {
                var automation = root.Automation;
                Win32Native.EnumChildWindows(rootHandle, (childHwnd, _) =>
                {
                    try
                    {
                        var childElement = automation.FromHandle(childHwnd);
                        if (childElement != null)
                        {
                            if (!allElements.Any(e => e.Properties.NativeWindowHandle.ValueOrDefault == childHwnd))
                            {
                                allElements.Add(childElement);
                            }

                            try
                            {
                                allElements.AddRange(childElement.FindAllDescendants());
                            }
                            catch { }
                        }
                    }
                    catch { }
                    return true;
                }, IntPtr.Zero);
            }
        }
        catch { }

        // First: exact or startsWith matches on TreeItem, MenuItem, Button, ListItem, TabItem, Pane, Text
        foreach (var candidate in candidateList)
        {
            var match = allElements.FirstOrDefault(e =>
                e.Name != null &&
                (string.Equals(e.Name.Trim(), candidate.Trim(), StringComparison.OrdinalIgnoreCase) ||
                 e.Name.Trim().StartsWith(candidate.Trim(), StringComparison.OrdinalIgnoreCase)));

            if (match is not null)
            {
                return match;
            }
        }

        // Second: contains match on interactive controls
        foreach (var candidate in candidateList)
        {
            var match = allElements.FirstOrDefault(e =>
                Contains(e.Name, candidate) &&
                (e.ControlType == ControlType.TreeItem ||
                 e.ControlType == ControlType.MenuItem ||
                 e.ControlType == ControlType.Button ||
                 e.ControlType == ControlType.ListItem ||
                 e.ControlType == ControlType.TabItem ||
                 e.ControlType == ControlType.Hyperlink ||
                 e.ControlType == ControlType.Text ||
                 e.ControlType == ControlType.Pane ||
                 e.ControlType == ControlType.Custom));

            if (match is not null)
            {
                return match;
            }
        }

        // Third: contains match on any element
        foreach (var candidate in candidateList)
        {
            var match = allElements.FirstOrDefault(e => Contains(e.Name, candidate));
            if (match is not null)
            {
                return match;
            }
        }

        return null;
    }

    private static void InvokeOrDoubleClick(AutomationElement element)
    {
        try
        {
            element.Focus();
        }
        catch { }

        try
        {
            if (element.ControlType == ControlType.Button)
            {
                element.AsButton().Invoke();
                return;
            }

            if (element.ControlType == ControlType.MenuItem)
            {
                element.AsMenuItem().Invoke();
                return;
            }

            if (element.ControlType == ControlType.TreeItem)
            {
                var treeItem = element.AsTreeItem();
                treeItem.Select();
                treeItem.DoubleClick();
                return;
            }
        }
        catch { }

        try
        {
            element.Click();
        }
        catch { }

        try
        {
            element.DoubleClick();
        }
        catch { }

        try
        {
            var parent = element.Parent;
            if (parent != null && parent.ControlType != ControlType.Window)
            {
                parent.Click();
                parent.DoubleClick();
            }
        }
        catch { }
    }

    private static async Task SetFieldTextSafeAsync(
        int x,
        int y,
        string text,
        CancellationToken cancellationToken,
        IntPtr targetHwnd = default,
        IntPtr focusContainer = default)
    {
        void CheckFocus(string what)
        {
            if (focusContainer != IntPtr.Zero) EnsureFocusWithin(focusContainer, what);
        }

        // The first click on an inactive window may only activate it (focus returns to the last control),
        // so make sure the window is already in front before clicking the cell.
        if (targetHwnd != IntPtr.Zero)
        {
            await EnsureForegroundAsync(targetHwnd, "เตรียมกรอกราคา", cancellationToken);
        }

        // 1. Ensure English keyboard layout so shortcut and navigation keys behave consistently
        if (targetHwnd != IntPtr.Zero)
        {
            Win32Native.EnsureEnglishKeyboardLayout(targetHwnd);
        }
        else
        {
            Win32Native.EnsureEnglishKeyboardLayout(IntPtr.Zero);
        }

        // 2. Click inside edit box to focus and place caret (only if the point is really on the target window)
        if (targetHwnd != IntPtr.Zero)
        {
            await GuardedClickAsync(targetHwnd, x, y, "ช่องราคา", cancellationToken);
        }
        else
        {
            await Win32Native.ClickScreenPointAsync(x, y, cancellationToken);
        }
        await Task.Delay(80, cancellationToken);

        // 3. Double-click inside box to select word/content in PowerBuilder
        if (targetHwnd != IntPtr.Zero)
        {
            await GuardedClickAsync(targetHwnd, x, y, "ช่องราคา", cancellationToken, doubleClick: true);
            await Task.Delay(80, cancellationToken);
            // Keystrokes below go to the foreground window: refuse if anything else came to the front.
            await EnsureForegroundAsync(targetHwnd, "พิมพ์ราคา", cancellationToken);
        }
        else
        {
            await Win32Native.DoubleClickScreenPointAsync(x, y, cancellationToken);
            await Task.Delay(80, cancellationToken);
        }

        // Nothing has been typed yet: refuse if the cursor is not in the price grid.
        CheckFocus("ก่อนลบค่าเดิม");

        // 4. Robust multi-stage clear (PowerBuilder DataWindow doesn't always honor Ctrl+A):
        //    a) Ctrl+A -> Backspace
        await Win32Native.SendKeyCombinationAsync(Win32Native.VK_CONTROL, Win32Native.VK_A, cancellationToken);
        await Task.Delay(30, cancellationToken);
        await Win32Native.SendKeyPressAsync(Win32Native.VK_BACK, cancellationToken);
        await Task.Delay(30, cancellationToken);

        //    b) End -> Shift+Home -> Backspace
        await Win32Native.SendKeyPressAsync(Win32Native.VK_END, cancellationToken);
        await Task.Delay(20, cancellationToken);
        await Win32Native.SendKeyCombinationAsync(Win32Native.VK_SHIFT, Win32Native.VK_HOME, cancellationToken);
        await Task.Delay(20, cancellationToken);
        await Win32Native.SendKeyPressAsync(Win32Native.VK_BACK, cancellationToken);
        await Task.Delay(20, cancellationToken);

        //    c) Home -> Shift+End -> Delete
        await Win32Native.SendKeyPressAsync(Win32Native.VK_HOME, cancellationToken);
        await Task.Delay(20, cancellationToken);
        await Win32Native.SendKeyCombinationAsync(Win32Native.VK_SHIFT, Win32Native.VK_END, cancellationToken);
        await Task.Delay(20, cancellationToken);
        await Win32Native.SendKeyPressAsync(Win32Native.VK_DELETE, cancellationToken);
        await Task.Delay(20, cancellationToken);

        //    d) Backspace and Delete sweep to ensure completely blank
        for (int i = 0; i < 20; i++)
        {
            await Win32Native.SendKeyPressAsync(Win32Native.VK_BACK, cancellationToken);
        }
        for (int i = 0; i < 20; i++)
        {
            await Win32Native.SendKeyPressAsync(Win32Native.VK_DELETE, cancellationToken);
        }
        await Task.Delay(50, cancellationToken);

        // 5. Set text via clipboard paste
        if (targetHwnd != IntPtr.Zero)
        {
            await EnsureForegroundAsync(targetHwnd, "วางราคา", cancellationToken);
        }
        CheckFocus("ก่อนวางราคา");
        Win32Native.SetClipboardTextSafe(text);
        await Win32Native.SendKeyCombinationAsync(Win32Native.VK_CONTROL, Win32Native.VK_V, cancellationToken);
        await Task.Delay(100, cancellationToken);

        // 6. Commit to DataWindow buffer
        CheckFocus("ก่อนยืนยันราคา");
        await Win32Native.SendKeyPressAsync(Win32Native.VK_TAB, cancellationToken);
    }

    private static async Task ClickDialogButtonCleanlyAsync(
        IntPtr buttonHwnd,
        IntPtr dialogHwnd,
        bool isYesButton,
        CancellationToken cancellationToken,
        bool isNoButton = false)
    {
        if (buttonHwnd == IntPtr.Zero) return;

        if (dialogHwnd != IntPtr.Zero)
        {
            Win32Native.SetForegroundWindow(dialogHwnd);
            await Task.Delay(50, cancellationToken);
        }

        Win32Native.GetWindowRect(buttonHwnd, out var bRect);
        int bx = (bRect.Left + bRect.Right) / 2;
        int by = (bRect.Top + bRect.Bottom) / 2;

        if (bx > 0 && by > 0)
        {
            FileLogger.Log($"[ClickDialogButtonCleanly] Physical click on button HWND=0x{buttonHwnd.ToInt64():X} at ({bx}, {by})...");
            await Win32Native.ClickScreenPointAsync(bx, by, cancellationToken);
        }
        else
        {
            FileLogger.Log($"[ClickDialogButtonCleanly] SendMessage BM_CLICK on button HWND=0x{buttonHwnd.ToInt64():X}...");
            Win32Native.SendMessage(buttonHwnd, (uint)Win32Native.BM_CLICK, IntPtr.Zero, IntPtr.Zero);
        }

        // Wait up to 500ms for dialog to close
        for (int i = 0; i < 5; i++)
        {
            await Task.Delay(100, cancellationToken);
            if (dialogHwnd == IntPtr.Zero || !Win32Native.IsWindow(dialogHwnd) || !Win32Native.IsWindowVisible(dialogHwnd))
            {
                FileLogger.Log($"[ClickDialogButtonCleanly] Dialog HWND=0x{dialogHwnd.ToInt64():X} closed successfully.");
                return;
            }
        }

        // Fallback only if dialog is still visible
        if (Win32Native.IsWindow(dialogHwnd) && Win32Native.IsWindowVisible(dialogHwnd))
        {
            FileLogger.Log($"[ClickDialogButtonCleanly] Dialog still open; sending BM_CLICK to button...");
            Win32Native.SendMessage(buttonHwnd, (uint)Win32Native.BM_CLICK, IntPtr.Zero, IntPtr.Zero);
            await Task.Delay(150, cancellationToken);

            if (isYesButton && Win32Native.IsWindow(dialogHwnd) && Win32Native.IsWindowVisible(dialogHwnd))
            {
                FileLogger.Log($"[ClickDialogButtonCleanly] Dialog still open; sending WM_COMMAND IDYES (6)...");
                Win32Native.SendMessage(dialogHwnd, (uint)Win32Native.WM_COMMAND, (IntPtr)6, buttonHwnd);
                await Task.Delay(150, cancellationToken);
            }
            else if (isNoButton && Win32Native.IsWindow(dialogHwnd) && Win32Native.IsWindowVisible(dialogHwnd))
            {
                FileLogger.Log($"[ClickDialogButtonCleanly] Dialog still open; sending WM_COMMAND IDNO (7)...");
                Win32Native.SendMessage(dialogHwnd, (uint)Win32Native.WM_COMMAND, (IntPtr)7, buttonHwnd);
                await Task.Delay(150, cancellationToken);
            }
        }
    }

}
