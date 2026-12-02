using System.Diagnostics;
using System.Text.RegularExpressions;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.UIA3;
using ProsoftAutoLogin.Configuration;
using ProsoftAutoLogin.Data;
using ProsoftAutoLogin.Models;
using Application = FlaUI.Core.Application;

namespace ProsoftAutoLogin.Automation;

/// <summary>
/// Price-level update flow:
/// Enterprise Manager → IC Setup → กำหนดรหัสสินค้า → Find → (รหัสสินค้า) → Go [>] → Select
/// → แท็บ Price Level → แถว 1 คอลัมน์ "ระดับที่ 1" = ราคาใหม่ → Save
/// </summary>
public sealed partial class ProsoftAutomationService
{
    private ProductPriceOptions PriceOptions => _options.ProductPrice;

    public Task<NavigationResult> NavigateToProductMasterAsync(
        IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        return Task.Run(
            async () =>
            {
                using var process = FindExistingProcess();
                using var application = Application.Attach(process);
                using var automation = new UIA3Automation();
                var mainWindow = await FindMainWindowAsync(process, application, automation, cancellationToken);
                var (hwnd, _, _) = await EnsureProductMasterOpenAsync(process, mainWindow, progress, cancellationToken);
                return hwnd != IntPtr.Zero
                    ? NavigationResult.Success("เปิดหน้า 'กำหนดรหัสสินค้า' เรียบร้อย")
                    : NavigationResult.Error(
                        "ไม่สามารถเปิดหน้า 'กำหนดรหัสสินค้า' ได้ (Enterprise Manager → IC Setup → กำหนดรหัสสินค้า) กรุณาเปิดเองแล้วลองใหม่");
            },
            cancellationToken);
    }

    public Task<PriceUpdateResult> UpdatePriceLevelsFromCsvAsync(
        string? csvPath,
        IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        return Task.Run(
            () => UpdatePriceLevelsFromCsvCoreAsync(csvPath, progress, cancellationToken),
            cancellationToken);
    }

    private async Task<PriceUpdateResult> UpdatePriceLevelsFromCsvCoreAsync(
        string? csvPath,
        IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        var opts = PriceOptions;
        var effectivePath = string.IsNullOrWhiteSpace(csvPath) ? opts.CsvPath : csvPath;

        Report(progress, $"กำลังอ่านรายการราคาจาก '{effectivePath}'...");
        List<PriceCsvRecord> pending;
        int total;
        try
        {
            var all = PriceCsvReader.ReadAll(effectivePath, opts.ItemCodeColumn, opts.PriceColumn, opts.PriceColumnAliases);
            total = all.Count;
            pending = PriceCsvReader.FilterPending(all);
        }
        catch (Exception ex)
        {
            return PriceUpdateResult.Error($"อ่านไฟล์ CSV ไม่สำเร็จ: {ex.Message}");
        }

        if (pending.Count == 0)
        {
            return PriceUpdateResult.Error($"ไม่มีรายการที่ต้องปรับราคาในไฟล์ '{effectivePath}' (ทั้งหมด {total} รายการ, Completed แล้วหรือไฟล์ว่าง)");
        }

        Report(progress, $"พบสินค้าที่ต้องปรับราคา {pending.Count} รายการ (ข้าม {total - pending.Count} รายการที่ Completed แล้ว)");

        using var process = FindExistingProcess();
        using var application = Application.Attach(process);
        using var automation = new UIA3Automation();

        var mainWindow = await FindMainWindowAsync(process, application, automation, cancellationToken);
        var mainHwnd = mainWindow.Properties.NativeWindowHandle.ValueOrDefault;

        var (productHwnd, productRect, productElem) = await EnsureProductMasterOpenAsync(process, mainWindow, progress, cancellationToken);
        if (productHwnd == IntPtr.Zero)
        {
            return PriceUpdateResult.Error(
                "ไม่สามารถเปิดหน้า 'กำหนดรหัสสินค้า' ได้ (Enterprise Manager → IC Setup → กำหนดรหัสสินค้า) กรุณาเปิดเองแล้วกดปรับราคาอีกครั้ง");
        }

        int succeeded = 0;
        var failures = new List<string>();

        for (int i = 0; i < pending.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var item = pending[i];
            var tag = $"[{i + 1}/{pending.Count}] {item.ItemCode}";
            var timer = Stopwatch.StartNew();

            string? error;
            if (item.Price is null)
            {
                error = $"ราคา '{item.RawPrice}' ไม่ถูกต้อง";
            }
            else
            {
                Report(progress, $"{tag}: กำลังปรับราคาระดับที่ 1 เป็น {item.PriceText}...");
                Win32Native.GetWindowRect(productHwnd, out productRect);
                try
                {
                    error = await UpdateSingleItemPriceAsync(process, mainHwnd, productHwnd, productRect, productElem, item, tag, progress, cancellationToken);
                }
                catch (WrongWindowException ex)
                {
                    // Another screen is in the way: stop the whole run rather than type into it.
                    timer.Stop();
                    try { PriceCsvReader.UpdateResult(effectivePath, item, timer.Elapsed, $"Failed: {ex.Message}"); } catch { }
                    return PriceUpdateResult.Error($"{tag}: {ex.Message}", succeeded, failures.Count + 1);
                }
            }

            timer.Stop();
            var status = error is null ? PriceCsvReader.CompletedStatus : $"Failed: {error}";
            try
            {
                PriceCsvReader.UpdateResult(effectivePath, item, timer.Elapsed, status);
            }
            catch (Exception ex)
            {
                return PriceUpdateResult.Error(
                    $"{tag}: เขียนผลลง CSV ไม่สำเร็จ ({ex.Message}) — หยุดทำงานเพื่อป้องกันการปรับราคาซ้ำ",
                    succeeded, failures.Count);
            }

            if (error is null)
            {
                succeeded++;
                Report(progress, $"{tag}: ปรับราคาเป็น {item.PriceText} เรียบร้อย");
            }
            else
            {
                failures.Add($"{item.ItemCode} ({error})");
                Report(progress, $"{tag}: ไม่สำเร็จ — {error}");
            }

            // Product window may have been re-created; re-resolve if its handle is gone.
            if (!Win32Native.IsWindow(productHwnd))
            {
                (productHwnd, productRect, productElem) = FindProductWindowInfo(mainWindow, mainHwnd, process);
                if (productHwnd == IntPtr.Zero)
                {
                    return PriceUpdateResult.Error(
                        $"หน้าต่าง 'กำหนดรหัสสินค้า' ถูกปิดระหว่างทำงาน (สำเร็จ {succeeded}, ไม่สำเร็จ {failures.Count})",
                        succeeded, failures.Count);
                }
            }
        }

        var summary = $"ปรับราคาสำเร็จ {succeeded}/{pending.Count} รายการ";
        if (failures.Count > 0)
        {
            summary += $" — ไม่สำเร็จ: {string.Join(", ", failures)}";
        }

        Report(progress, summary);
        return failures.Count == 0
            ? PriceUpdateResult.Success(summary, succeeded, 0)
            : PriceUpdateResult.Error(summary, succeeded, failures.Count);
    }

    /// <summary>Returns null on success, or a short Thai error message.</summary>
    private async Task<string?> UpdateSingleItemPriceAsync(
        Process process,
        IntPtr mainHwnd,
        IntPtr productHwnd,
        Win32Native.RECT productRect,
        AutomationElement? productElem,
        PriceCsvRecord item,
        string tag,
        IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        var opts = PriceOptions;
        await DismissStrayPopupsAsync(process, productHwnd, cancellationToken);
        FocusProductWindow(mainHwnd, productHwnd);

        // 1. Find
        Report(progress, $"{tag}: กด Find...");
        var before = SnapshotProcessWindows(process);
        await ClickNamedButtonAsync(productHwnd, productRect, productElem, opts.FindButtonNames, opts.FindButtonOffset, "Find", cancellationToken);
        var findHwnd = await WaitForProductFindDialogAsync(process, before, TimeSpan.FromSeconds(opts.TimeoutSeconds), cancellationToken);
        if (findHwnd == IntPtr.Zero)
        {
            return "เปิดหน้าต่าง Find รหัสสินค้าไม่ได้";
        }

        // 2. Code → Go → Select
        Report(progress, $"{tag}: ค้นหารหัสสินค้าในหน้าต่าง Find...");
        var selectError = await SearchAndSelectProductAsync(findHwnd, item.ItemCode, cancellationToken);
        if (selectError is not null)
        {
            await CloseFindDialogAsync(findHwnd, cancellationToken);
            return selectError;
        }

        await Task.Delay(400, cancellationToken);
        await DismissStrayPopupsAsync(process, productHwnd, cancellationToken);
        Win32Native.GetWindowRect(productHwnd, out productRect);
        FocusProductWindow(mainHwnd, productHwnd);

        // SAFETY: only edit the price when the form positively shows the requested code.
        var verified = VerifyLoadedItemCode(productHwnd, productElem, item.ItemCode);
        if (verified is null)
        {
            // PowerBuilder only creates a readable Edit for the focused column: click into รหัสสินค้า (read only, nothing typed).
            var codePt = ToScreenPoint(productRect, opts.CodeFieldOffset);
            FileLogger.Log($"[VerifyItem] Focusing รหัสสินค้า field at ({codePt.X}, {codePt.Y}) to read it");
            await GuardedClickAsync(productHwnd, codePt.X, codePt.Y, "ช่องรหัสสินค้า", cancellationToken);
            await Task.Delay(300, cancellationToken);
            verified = VerifyLoadedItemCode(productHwnd, productElem, item.ItemCode);
        }

        if (verified is not true)
        {
            return verified is false
                ? "หน้ากำหนดรหัสสินค้าแสดงรหัสอื่น ไม่ใช่รหัสที่ค้นหา (ไม่ได้แก้ราคา)"
                : "ยืนยันรหัสสินค้าที่โหลดบนหน้าจอไม่ได้ (ไม่ได้แก้ราคา)";
        }

        // 3. Price Level tab
        Report(progress, $"{tag}: เลือกแท็บ Price Level...");
        await SwitchToPriceLevelTabAsync(productHwnd, productRect, productElem, cancellationToken);
        await Task.Delay(400, cancellationToken);

        // 4. Row 1 / ระดับที่ 1
        var cell = ToScreenPoint(productRect, opts.PriceLevel1CellOffset);
        FileLogger.Log($"[PriceLevel] Setting row 1 'ระดับที่ 1' = '{item.PriceText}' at ({cell.X}, {cell.Y}) window=({productRect.Left},{productRect.Top},{productRect.Right},{productRect.Bottom})");
        LogVisibleDataWindows(productHwnd);

        // The price grid is the visible DataWindow under the cell point. Typing is only allowed while the keyboard
        // focus is inside it; otherwise the price could replace another field such as รหัสสินค้า (this happened).
        var priceGrid = GetChildren(productHwnd)
            .Where(c => c.ClassName.Contains("pbdw", StringComparison.OrdinalIgnoreCase) && IsInside(cell, c.Rect))
            .OrderBy(c => c.Width * c.Height)
            .FirstOrDefault();
        if (priceGrid is null)
        {
            return "ไม่พบตาราง Price Level ที่ตำแหน่งช่องราคา (ไม่ได้แก้ราคา)";
        }
        FileLogger.Log($"[PriceLevel] Price grid HWND=0x{priceGrid.Hwnd.ToInt64():X} Id={priceGrid.Id}");

        Report(progress, $"{tag}: กรอกราคาระดับที่ 1 = {item.PriceText}...");
        await SetFieldTextSafeAsync(cell.X, cell.Y, item.PriceText, cancellationToken, productHwnd, priceGrid.Hwnd);
        await Task.Delay(250, cancellationToken);

        if (!opts.SaveAfterEachItem)
        {
            return null;
        }

        // 5. Save
        Report(progress, $"{tag}: กด Save...");
        await ClickNamedButtonAsync(productHwnd, productRect, productElem, opts.SaveButtonNames, opts.SaveButtonOffset, "Save", cancellationToken);
        return await HandleProductSavePopupsAsync(process, productHwnd, progress, cancellationToken);
    }

    // ---------------------------------------------------------------- navigation

    private async Task<(IntPtr Hwnd, Win32Native.RECT Rect, AutomationElement? Element)> EnsureProductMasterOpenAsync(
        Process process,
        Window mainWindow,
        IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        var opts = PriceOptions;
        var mainHwnd = mainWindow.Properties.NativeWindowHandle.ValueOrDefault;

        var existing = FindProductWindowInfo(mainWindow, mainHwnd, process);
        if (existing.Hwnd != IntPtr.Zero)
        {
            Report(progress, "หน้า 'กำหนดรหัสสินค้า' เปิดอยู่แล้ว");
            return existing;
        }

        if (mainHwnd != IntPtr.Zero)
        {
            Win32Native.ShowWindow(mainHwnd, Win32Native.SW_RESTORE);
            Win32Native.SetForegroundWindow(mainHwnd);
            await Task.Delay(200, cancellationToken);
        }

        // Enterprise Manager (expand)
        Report(progress, "กำลังเลือก Enterprise Manager...");
        var module = FindElementByCandidates(mainWindow, opts.ModuleAliases);
        if (module is not null)
        {
            ExpandAndSelect(module, click: true);
            await Task.Delay(600, cancellationToken);
        }
        else
        {
            FileLogger.Log("[ProductNav] Enterprise Manager tree item not found via UIA");
        }

        // IC Setup (select → shows icons on the right)
        Report(progress, "กำลังเลือก IC Setup...");
        var subModule = FindElementByCandidates(mainWindow, opts.SubModuleAliases);
        if (subModule is null)
        {
            Report(progress, "ไม่พบเมนู IC Setup ในหน้าจอ Prosoft");
            return (IntPtr.Zero, default, null);
        }

        ExpandAndSelect(subModule, click: true);
        await Task.Delay(1000, cancellationToken);

        // กำหนดรหัสสินค้า icon
        Report(progress, "กำลังเปิด 'กำหนดรหัสสินค้า'...");
        var target = FindExactTargetElement(mainWindow, opts.TargetAliases, opts.TargetExcludeContains);
        if (target is not null)
        {
            FileLogger.Log($"[ProductNav] Found target via UIA: '{target.Name}' ({target.ControlType})");
            InvokeOrDoubleClick(target);
        }
        else
        {
            await OpenTargetIconByKeyboardOrOffsetAsync(mainHwnd, cancellationToken);
        }

        var deadline = DateTime.UtcNow.AddSeconds(Math.Max(3, PriceOptions.TimeoutSeconds));
        while (DateTime.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var info = FindProductWindowInfo(mainWindow, mainHwnd, process);
            if (info.Hwnd != IntPtr.Zero)
            {
                Report(progress, "เปิดหน้า 'กำหนดรหัสสินค้า' สำเร็จ");
                return info;
            }

            await Task.Delay(GetPollInterval(), cancellationToken);
        }

        return (IntPtr.Zero, default, null);
    }

    private static void ExpandAndSelect(AutomationElement element, bool click)
    {
        try
        {
            if (element.ControlType == ControlType.TreeItem)
            {
                var ti = element.AsTreeItem();
                try { ti.Expand(); } catch { }
                try { ti.Select(); } catch { }
                if (click) ti.Click();
                return;
            }
        }
        catch { }

        InvokeOrClick(element);
    }

    private async Task OpenTargetIconByKeyboardOrOffsetAsync(IntPtr mainHwnd, CancellationToken cancellationToken)
    {
        var listHwnd = IntPtr.Zero;
        Win32Native.RECT listRect = default;
        Win32Native.EnumChildWindows(mainHwnd, (h, _) =>
        {
            if (Win32Native.IsWindowVisible(h) &&
                Win32Native.GetClass(h).Contains("ListView", StringComparison.OrdinalIgnoreCase))
            {
                listHwnd = h;
                Win32Native.GetWindowRect(h, out listRect);
                return false;
            }
            return true;
        }, IntPtr.Zero);

        if (listHwnd == IntPtr.Zero)
        {
            FileLogger.Log("[ProductNav] PBListView not found; cannot open target icon");
            return;
        }

        FileLogger.Log($"[ProductNav] PBListView HWND=0x{listHwnd.ToInt64():X} Rect=({listRect.Left},{listRect.Top},{listRect.Right},{listRect.Bottom})");

        // Keyboard: focus list (click empty corner), Home → Right×index → Enter
        await GuardedClickAsync(listHwnd, listRect.Right - 15, listRect.Bottom - 15, "รายการไอคอน IC Setup", cancellationToken);
        await Task.Delay(150, cancellationToken);
        await EnsureForegroundAsync(listHwnd, "เลือกไอคอนกำหนดรหัสสินค้า", cancellationToken);
        await Win32Native.SendKeyPressAsync(Win32Native.VK_HOME, cancellationToken);
        for (int i = 0; i < PriceOptions.TargetIconIndex; i++)
        {
            await Win32Native.SendKeyPressAsync(0x27 /* VK_RIGHT */, cancellationToken);
        }
        await Task.Delay(100, cancellationToken);
        await Win32Native.SendKeyPressAsync(Win32Native.VK_RETURN, cancellationToken);
        await Task.Delay(1200, cancellationToken);

        // Coordinate fallback (only matters if the keyboard path did nothing; checked by caller's wait loop)
        var pt = ToScreenPoint(listRect, PriceOptions.TargetIconOffset);
        FileLogger.Log($"[ProductNav] Fallback double-click target icon at ({pt.X}, {pt.Y})");
        if (FindProductWindowByWin32(mainHwnd) == IntPtr.Zero)
        {
            await GuardedClickAsync(listHwnd, pt.X, pt.Y, "ไอคอนกำหนดรหัสสินค้า", cancellationToken, doubleClick: true);
        }
    }

    private static AutomationElement? FindExactTargetElement(
        AutomationElement root,
        IEnumerable<string> names,
        IEnumerable<string> excludes)
    {
        var keys = names.Select(CompactLabel).Where(k => k.Length > 0).ToList();
        var excludeList = excludes.Where(e => !string.IsNullOrWhiteSpace(e)).ToList();
        try
        {
            return root.FindAllDescendants().FirstOrDefault(e =>
            {
                var name = CompactLabel(Safe(() => e.Name));
                return name.Length > 0 &&
                       keys.Any(k => name.Equals(k, StringComparison.OrdinalIgnoreCase)) &&
                       !excludeList.Any(x => name.Contains(x, StringComparison.OrdinalIgnoreCase)) &&
                       e.ControlType != ControlType.Window &&
                       e.ControlType != ControlType.TitleBar;
            });
        }
        catch
        {
            return null;
        }
    }

    private bool IsProductWindowTitle(string? title)
    {
        var name = CompactLabel(title);
        if (name.Length == 0) return false;
        if (PriceOptions.TargetExcludeContains.Any(x => !string.IsNullOrWhiteSpace(x) && name.Contains(x, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        return PriceOptions.TargetAliases.Any(a => name.Equals(CompactLabel(a), StringComparison.OrdinalIgnoreCase));
    }

    private (IntPtr Hwnd, Win32Native.RECT Rect, AutomationElement? Element) FindProductWindowInfo(
        Window mainWindow,
        IntPtr mainHwnd,
        Process process)
    {
        try
        {
            foreach (var elem in mainWindow.FindAllDescendants(cf =>
                         cf.ByControlType(ControlType.Window).Or(cf.ByControlType(ControlType.Pane))))
            {
                if (!IsProductWindowTitle(Safe(() => elem.Name))) continue;
                var r = elem.BoundingRectangle;
                if (r.Width < 300 || r.Height < 200) continue;
                var h = elem.Properties.NativeWindowHandle.ValueOrDefault;
                if (h == IntPtr.Zero) continue;
                Win32Native.GetWindowRect(h, out var wr);
                FileLogger.Log($"[ProductWindow] Found via UIA HWND=0x{h.ToInt64():X} Rect=({wr.Left},{wr.Top},{wr.Right},{wr.Bottom})");
                return (h, wr, elem);
            }
        }
        catch (Exception ex)
        {
            FileLogger.Log($"[ProductWindow] UIA search error: {ex.Message}");
        }

        var hwnd = FindProductWindowByWin32(mainHwnd);
        if (hwnd == IntPtr.Zero)
        {
            // Some setups open the form as a top-level window.
            Win32Native.EnumWindows((h, _) =>
            {
                Win32Native.GetWindowThreadProcessId(h, out var pid);
                if (pid == (uint)process.Id && Win32Native.IsWindowVisible(h) && IsProductWindowTitle(Win32Native.GetText(h)))
                {
                    hwnd = h;
                    return false;
                }
                return true;
            }, IntPtr.Zero);
        }

        if (hwnd == IntPtr.Zero) return (IntPtr.Zero, default, null);

        Win32Native.GetWindowRect(hwnd, out var rect);
        AutomationElement? element = null;
        try { element = mainWindow.Automation.FromHandle(hwnd); } catch { }
        FileLogger.Log($"[ProductWindow] Found via Win32 HWND=0x{hwnd.ToInt64():X} Rect=({rect.Left},{rect.Top},{rect.Right},{rect.Bottom})");
        return (hwnd, rect, element);
    }

    private IntPtr FindProductWindowByWin32(IntPtr mainHwnd)
    {
        if (mainHwnd == IntPtr.Zero) return IntPtr.Zero;
        var found = IntPtr.Zero;
        Win32Native.EnumChildWindows(mainHwnd, (h, _) =>
        {
            if (!Win32Native.IsWindowVisible(h)) return true;
            if (Win32Native.GetDlgCtrlID(h) == 200) return true; // background canvas
            if (!IsProductWindowTitle(Win32Native.GetText(h))) return true;
            Win32Native.GetWindowRect(h, out var r);
            if (r.Right - r.Left < 300 || r.Bottom - r.Top < 200) return true;
            found = h;
            return false;
        }, IntPtr.Zero);
        return found;
    }

    // ---------------------------------------------------------------- Find dialog

    private static HashSet<IntPtr> SnapshotProcessWindows(Process process)
    {
        var set = new HashSet<IntPtr>();
        Win32Native.EnumWindows((h, _) =>
        {
            Win32Native.GetWindowThreadProcessId(h, out var pid);
            if (pid == (uint)process.Id && Win32Native.IsWindowVisible(h)) set.Add(h);
            return true;
        }, IntPtr.Zero);
        return set;
    }

    private async Task<IntPtr> WaitForProductFindDialogAsync(
        Process process,
        HashSet<IntPtr> windowsBefore,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var result = IntPtr.Zero;
        await AutomationWait.UntilAsync(
            () => (result = FindProductFindDialog(process, windowsBefore)) != IntPtr.Zero,
            timeout,
            TimeSpan.FromMilliseconds(150),
            cancellationToken);
        if (result != IntPtr.Zero)
        {
            Win32Native.ShowWindow(result, Win32Native.SW_RESTORE);
            Win32Native.SetForegroundWindow(result);
            await Task.Delay(250, cancellationToken);
        }
        return result;
    }

    private IntPtr FindProductFindDialog(Process process, HashSet<IntPtr> windowsBefore)
    {
        IntPtr byTitle = IntPtr.Zero, byShape = IntPtr.Zero;
        Win32Native.EnumWindows((h, _) =>
        {
            Win32Native.GetWindowThreadProcessId(h, out var pid);
            if (pid != (uint)process.Id || !Win32Native.IsWindowVisible(h)) return true;

            var title = Win32Native.GetText(h);
            if (Contains(title, "myAccount") || IsProductWindowTitle(title)) return true;

            bool hasCombo = false, hasEdit = false;
            Win32Native.EnumChildWindows(h, (c, _) =>
            {
                var cls = Win32Native.GetClass(c);
                if (cls.Equals("ComboBox", StringComparison.OrdinalIgnoreCase)) hasCombo = true;
                if (cls.Equals("Edit", StringComparison.OrdinalIgnoreCase)) hasEdit = true;
                return !(hasCombo && hasEdit);
            }, IntPtr.Zero);
            if (!(hasCombo && hasEdit)) return true;

            if (ContainsAny(title, PriceOptions.FindDialogTitleContains))
            {
                byTitle = h;
                return false;
            }

            if (!windowsBefore.Contains(h) && byShape == IntPtr.Zero) byShape = h;
            return true;
        }, IntPtr.Zero);

        return byTitle != IntPtr.Zero ? byTitle : byShape;
    }

    private sealed record ChildInfo(IntPtr Hwnd, string ClassName, string Text, int Id, Win32Native.RECT Rect)
    {
        public int Width => Rect.Right - Rect.Left;
        public int Height => Rect.Bottom - Rect.Top;
        public (int X, int Y) Center => ((Rect.Left + Rect.Right) / 2, (Rect.Top + Rect.Bottom) / 2);
    }

    private static List<ChildInfo> GetChildren(IntPtr parent, bool visibleOnly = true)
    {
        var list = new List<ChildInfo>();
        Win32Native.EnumChildWindows(parent, (h, _) =>
        {
            if (!visibleOnly || Win32Native.IsWindowVisible(h))
            {
                Win32Native.GetWindowRect(h, out var r);
                list.Add(new ChildInfo(h, Win32Native.GetClass(h), Win32Native.GetText(h), Win32Native.GetDlgCtrlID(h), r));
            }
            return true;
        }, IntPtr.Zero);
        return list;
    }

    /// <summary>Returns null when the product was selected and the dialog closed.</summary>
    private async Task<string?> SearchAndSelectProductAsync(IntPtr findHwnd, string itemCode, CancellationToken cancellationToken)
    {
        var children = GetChildren(findHwnd);
        foreach (var c in children.Where(c => c.ClassName is "Edit" or "ComboBox" || c.ClassName.Contains("pbdw", StringComparison.OrdinalIgnoreCase)))
        {
            FileLogger.Log($"   [ProductFind] HWND=0x{c.Hwnd.ToInt64():X} Class='{c.ClassName}' Id={c.Id} Rect=({c.Rect.Left},{c.Rect.Top},{c.Rect.Right},{c.Rect.Bottom})");
        }

        using var automation = new UIA3Automation();
        AutomationElement? dialogElem = null;
        try { dialogElem = automation.FromHandle(findHwnd); } catch { }

        // 0. Prosoft loads the whole product list when Find opens ("Running..."). Until that finishes the
        //    combos are empty and any click other than Cancel raises DB error 999, so wait it out.
        var groupBy = children
            .Where(c => c.ClassName.Equals("ComboBox", StringComparison.OrdinalIgnoreCase))
            .OrderBy(c => c.Rect.Top).ThenBy(c => c.Rect.Left)
            .FirstOrDefault();
        var loadTimer = Stopwatch.StartNew();
        var loaded = await AutomationWait.UntilAsync(
            () =>
            {
                // UIA can time out while the dialog is busy loading; keep retrying the handle.
                if (dialogElem is null)
                {
                    try { dialogElem = automation.FromHandle(findHwnd); } catch { return false; }
                }

                return !ReadFindStatus(dialogElem).Running &&
                       (groupBy is null || Win32Native.SendMessage(groupBy.Hwnd, Win32Native.CB_GETCOUNT, IntPtr.Zero, IntPtr.Zero).ToInt64() > 0);
            },
            TimeSpan.FromSeconds(Math.Max(PriceOptions.TimeoutSeconds, PriceOptions.FindInitialLoadTimeoutSeconds)),
            TimeSpan.FromMilliseconds(500),
            cancellationToken);
        FileLogger.Log($"[ProductFind] Initial load finished={loaded} after {loadTimer.Elapsed.TotalSeconds:0.0}s");
        if (!loaded)
        {
            return $"หน้าต่าง Find ยังโหลดรายการสินค้าไม่เสร็จภายใน {PriceOptions.FindInitialLoadTimeoutSeconds} วินาที";
        }

        // 1. Group by = รหัสสินค้า (top combo). The dialog can open with nothing selected → 0 results.
        if (groupBy is not null && !string.IsNullOrWhiteSpace(PriceOptions.FindGroupByText))
        {
            if (!await SelectComboItemAsync(findHwnd, groupBy, PriceOptions.FindGroupByText, cancellationToken))
            {
                return $"ตั้งค่า Group by = '{PriceOptions.FindGroupByText}' ในหน้าต่าง Find ไม่สำเร็จ";
            }
        }

        // 2. Code box: the edit on the "Group by" row (top-most visible edit).
        var codeEdit = children
            .Where(c => c.ClassName.Equals("Edit", StringComparison.OrdinalIgnoreCase) && c.Width > 50 && c.Height > 10 &&
                        !Win32Native.IsChildOfComboBox(c.Hwnd))
            .OrderBy(c => c.Rect.Top).ThenBy(c => c.Rect.Left)
            .FirstOrDefault();
        if (codeEdit is null)
        {
            return "ไม่พบช่องกรอกรหัสสินค้าในหน้าต่าง Find";
        }

        Win32Native.SetForegroundWindow(findHwnd);
        await GuardedClickAsync(findHwnd, codeEdit.Center.X, codeEdit.Center.Y, "ช่องรหัสในหน้าต่าง Find", cancellationToken);
        await Task.Delay(80, cancellationToken);
        Win32Native.SendMessage(codeEdit.Hwnd, Win32Native.WM_SETTEXT, IntPtr.Zero, itemCode);
        Win32Native.SendMessage(findHwnd, Win32Native.WM_COMMAND, (IntPtr)((0x0300 << 16) | (codeEdit.Id & 0xFFFF)), codeEdit.Hwnd);
        await Task.Delay(100, cancellationToken);

        var typed = Win32Native.GetEditText(codeEdit.Hwnd);
        if (!string.Equals(typed.Trim(), itemCode, StringComparison.OrdinalIgnoreCase))
        {
            await EnsureForegroundAsync(findHwnd, "พิมพ์รหัสในหน้าต่าง Find", cancellationToken);
            await Win32Native.SendKeyCombinationAsync(Win32Native.VK_CONTROL, Win32Native.VK_A, cancellationToken);
            await Win32Native.SendKeyPressAsync(Win32Native.VK_BACK, cancellationToken);
            Win32Native.SetClipboardTextSafe(itemCode);
            await Win32Native.SendKeyCombinationAsync(Win32Native.VK_CONTROL, Win32Native.VK_V, cancellationToken);
            await Task.Delay(100, cancellationToken);
            typed = Win32Native.GetEditText(codeEdit.Hwnd);
        }
        FileLogger.Log($"[ProductFind] Code box text = '{typed}'");

        // 3. Go [>] — green arrow next to "(F2)"; F2 as keyboard fallback.
        var f2Label = children.FirstOrDefault(c => c.Id == 1027 || (c.ClassName == "Button" && c.Text.Contains("F2")));
        var goButton = children.FirstOrDefault(c => c.ClassName == "Button" && c.Id == 1019)
                       ?? (f2Label is null ? null : children.FirstOrDefault(c =>
                           c.ClassName == "Button" && c.Hwnd != f2Label.Hwnd &&
                           Math.Abs(c.Rect.Top - f2Label.Rect.Top) <= 15 &&
                           c.Rect.Right <= f2Label.Rect.Left + 5 && c.Rect.Right >= f2Label.Rect.Left - 25));

        if (goButton is not null)
        {
            FileLogger.Log($"[ProductFind] Clicking Go [>] at ({goButton.Center.X}, {goButton.Center.Y})");
            await GuardedClickAsync(findHwnd, goButton.Center.X, goButton.Center.Y, "ปุ่ม [>] ในหน้าต่าง Find", cancellationToken);
        }
        else
        {
            FileLogger.Log("[ProductFind] Go button not found; sending F2");
            // F2 is "Save" on most Prosoft screens: only send it while the Find dialog is in front.
            await EnsureForegroundAsync(findHwnd, "กด F2 ในหน้าต่าง Find", cancellationToken);
            await Win32Native.SendKeyPressAsync(Win32Native.VK_F2, cancellationToken);
        }

        // 4. Wait for "Running..." → "All : N". Clicking Select while rows are pending raises DB error 999.
        await Task.Delay(300, cancellationToken);
        int? count = null;
        var searchDone = await AutomationWait.UntilAsync(
            () =>
            {
                var status = ReadFindStatus(dialogElem);
                if (status.Running) return false;
                count = status.Count;
                return status.Count is not null;
            },
            TimeSpan.FromSeconds(Math.Max(PriceOptions.TimeoutSeconds, PriceOptions.FindInitialLoadTimeoutSeconds)),
            TimeSpan.FromMilliseconds(250),
            cancellationToken);

        FileLogger.Log($"[ProductFind] Result count = {(count?.ToString() ?? "unreadable")} (done={searchDone})");

        // SAFETY: without a confirmed "All : N" the grid may still hold the full product list, and row 1
        // would be an unrelated item (this happened: ACE1-AF-PITT3W got SN0511's price). Never guess.
        if (!searchDone || count is null)
        {
            return "อ่านผลการค้นหา (All : N) ไม่ได้ — ไม่เลือกสินค้าเพื่อป้องกันการแก้ราคาผิดตัว";
        }

        if (count == 0)
        {
            return "ไม่พบรหัสสินค้าในระบบ Prosoft";
        }

        // 5. Pick the row: exact code cell if UIA exposes the grid; otherwise row 1.
        var exactCell = FindExactTextElement(dialogElem, itemCode);
        var dw = children.Where(c => c.ClassName.Contains("pbdw", StringComparison.OrdinalIgnoreCase) && c.Width > 200 && c.Height > 60)
                         .OrderByDescending(c => c.Width * c.Height).FirstOrDefault();
        int rowX, rowY;
        if (exactCell is not null)
        {
            var r = exactCell.BoundingRectangle;
            rowX = (int)(r.Left + r.Width / 2);
            rowY = (int)(r.Top + r.Height / 2);
            FileLogger.Log($"[ProductFind] Exact code '{itemCode}' found in results at ({rowX}, {rowY})");
        }
        else
        {
            var dlgRect = GetRect(findHwnd);
            rowX = dw is not null ? dw.Rect.Left + 80 : dlgRect.Left + 80;
            rowY = dw is not null ? dw.Rect.Top + 24 : dlgRect.Top + 110;
            FileLogger.Log($"[ProductFind] Exact code not readable in grid; selecting row 1 at ({rowX}, {rowY})");
        }

        await GuardedClickAsync(findHwnd, rowX, rowY, "แถวผลค้นหา", cancellationToken);
        await Task.Delay(200, cancellationToken);

        // 6. Select
        await ClickNamedButtonAsync(findHwnd, GetRect(findHwnd), dialogElem, PriceOptions.SelectButtonNames, PriceOptions.FindSelectButtonOffset, "Select", cancellationToken);
        if (await WaitForWindowClosedAsync(findHwnd, TimeSpan.FromSeconds(3), cancellationToken)) return null;

        FileLogger.Log("[ProductFind] Dialog still open after Select; double-clicking row");
        await GuardedClickAsync(findHwnd, rowX, rowY, "แถวผลค้นหา", cancellationToken, doubleClick: true);
        if (await WaitForWindowClosedAsync(findHwnd, TimeSpan.FromSeconds(3), cancellationToken)) return null;

        return "เลือกรหัสสินค้าจากหน้าต่าง Find ไม่สำเร็จ";
    }

    /// <summary>Selects a combo item by its text (CB_SETCURSEL + CBN_SELCHANGE), falling back to the keyboard.</summary>
    private static async Task<bool> SelectComboItemAsync(IntPtr dialogHwnd, ChildInfo combo, string text, CancellationToken cancellationToken)
    {
        bool IsSet() => Win32Native.GetComboBoxCurrentText(combo.Hwnd).Trim().Equals(text, StringComparison.OrdinalIgnoreCase);
        if (IsSet()) return true;

        var items = Win32Native.GetComboBoxItems(combo.Hwnd);
        var index = items.FindIndex(i => i.Trim().Equals(text, StringComparison.OrdinalIgnoreCase));
        FileLogger.Log($"[ProductFind] Group by items=[{string.Join(" | ", items)}] target='{text}' index={index}");
        if (index < 0) return false;

        Win32Native.SendMessage(combo.Hwnd, Win32Native.CB_SETCURSEL, (IntPtr)index, IntPtr.Zero);
        Win32Native.SendMessage(dialogHwnd, Win32Native.WM_COMMAND, (IntPtr)((Win32Native.CBN_SELCHANGE << 16) | (combo.Id & 0xFFFF)), combo.Hwnd);
        await Task.Delay(200, cancellationToken);
        if (IsSet()) return true;

        // Keyboard: focus combo, Home, Down×index, Enter
        Win32Native.SetForegroundWindow(dialogHwnd);
        await GuardedClickAsync(dialogHwnd, combo.Rect.Left + 25, combo.Center.Y, "ช่อง Group by", cancellationToken);
        await Task.Delay(150, cancellationToken);
        await EnsureForegroundAsync(dialogHwnd, "เลือก Group by", cancellationToken);
        await Win32Native.SendKeyPressAsync(Win32Native.VK_HOME, cancellationToken);
        for (int i = 0; i < index; i++) await Win32Native.SendKeyPressAsync(Win32Native.VK_DOWN, cancellationToken);
        await Win32Native.SendKeyPressAsync(Win32Native.VK_RETURN, cancellationToken);
        await Task.Delay(200, cancellationToken);
        var ok = IsSet();
        FileLogger.Log($"[ProductFind] Group by after keyboard = '{Win32Native.GetComboBoxCurrentText(combo.Hwnd)}' ok={ok}");
        return ok;
    }

    /// <summary>Reads the status label at the bottom-right of the Find dialog ("Running..." / "All : N") via UIA.</summary>
    private static (bool Running, int? Count) ReadFindStatus(AutomationElement? dialogElem)
    {
        if (dialogElem is null) return (false, null);
        try
        {
            foreach (var e in dialogElem.FindAllDescendants(cf => cf.ByControlType(ControlType.Button).Or(cf.ByControlType(ControlType.Text))))
            {
                var name = Safe(() => e.Name);
                if (name.Contains("Running", StringComparison.OrdinalIgnoreCase)) return (true, null);
                var m = Regex.Match(name, @"All\s*:\s*([\d,]+)", RegexOptions.IgnoreCase);
                if (m.Success && int.TryParse(m.Groups[1].Value.Replace(",", ""), out var n)) return (false, n);
            }
        }
        catch { }

        return (false, null);
    }

    private static AutomationElement? FindExactTextElement(AutomationElement? root, string text)
    {
        try
        {
            return root?.FindAllDescendants().FirstOrDefault(e =>
                e.ControlType != ControlType.Edit &&
                string.Equals(Safe(() => e.Name).Trim(), text, StringComparison.OrdinalIgnoreCase) &&
                !e.BoundingRectangle.IsEmpty);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// true = item code is visibly loaded; false = a readable code field shows a different code;
    /// null = the form does not expose the code (PowerBuilder DataWindow), so it cannot be checked.
    /// </summary>
    private static bool? VerifyLoadedItemCode(IntPtr productHwnd, AutomationElement? productElem, string itemCode)
    {
        var editTexts = new List<string>();
        foreach (var c in GetChildren(productHwnd).Where(c => c.ClassName.Equals("Edit", StringComparison.OrdinalIgnoreCase)))
        {
            var text = Win32Native.GetEditText(c.Hwnd).Trim();
            if (text.Length > 0) editTexts.Add(text);
            if (text.Equals(itemCode, StringComparison.OrdinalIgnoreCase))
            {
                FileLogger.Log($"[VerifyItem] Loaded item '{itemCode}' confirmed via Win32 edit");
                return true;
            }
        }

        FileLogger.Log($"[VerifyItem] Edit texts on form: [{string.Join(" | ", editTexts)}] (wanted '{itemCode}')");

        try
        {
            if (productElem is not null)
            {
                foreach (var e in productElem.FindAllDescendants())
                {
                    var name = Safe(() => e.Name).Trim();
                    var value = e.Patterns.Value.IsSupported ? Safe(() => e.Patterns.Value.Pattern.Value.Value).Trim() : string.Empty;
                    if (name.Equals(itemCode, StringComparison.OrdinalIgnoreCase) || value.Equals(itemCode, StringComparison.OrdinalIgnoreCase))
                    {
                        FileLogger.Log($"[VerifyItem] Loaded item '{itemCode}' confirmed via UIA");
                        return true;
                    }
                }
            }
        }
        catch { }

        FileLogger.Log($"[VerifyItem] Could not confirm item code on form for '{itemCode}'");
        return null;
    }

    private async Task CloseFindDialogAsync(IntPtr findHwnd, CancellationToken cancellationToken)
    {
        if (!Win32Native.IsWindow(findHwnd) || !Win32Native.IsWindowVisible(findHwnd)) return;
        using var automation = new UIA3Automation();
        AutomationElement? dialogElem = null;
        try { dialogElem = automation.FromHandle(findHwnd); } catch { }
        await ClickNamedButtonAsync(findHwnd, GetRect(findHwnd), dialogElem, PriceOptions.CloseButtonNames, PriceOptions.FindCloseButtonOffset, "Close", cancellationToken);

        await WaitForWindowClosedAsync(findHwnd, TimeSpan.FromSeconds(2), cancellationToken);
    }

    private static async Task<bool> WaitForWindowClosedAsync(IntPtr hwnd, TimeSpan timeout, CancellationToken cancellationToken)
    {
        return await AutomationWait.UntilAsync(
            () => !Win32Native.IsWindow(hwnd) || !Win32Native.IsWindowVisible(hwnd),
            timeout,
            TimeSpan.FromMilliseconds(150),
            cancellationToken);
    }

    // ---------------------------------------------------------------- product form

    private static void FocusProductWindow(IntPtr mainHwnd, IntPtr productHwnd)
    {
        if (mainHwnd != IntPtr.Zero) Win32Native.ForceForeground(mainHwnd);
        if (productHwnd != IntPtr.Zero && productHwnd != mainHwnd) Win32Native.ForceForeground(productHwnd);
    }

    /// <summary>
    /// Finds a child whose caption matches one of the names. Only controls whose centre lies inside
    /// <paramref name="bounds"/> count: Prosoft keeps hidden duplicates (e.g. a second "Find") off-screen.
    /// </summary>
    private static ChildInfo? FindButtonByNames(IEnumerable<ChildInfo> children, IEnumerable<string> names, Win32Native.RECT bounds)
    {
        var keys = names.Select(CompactLabel).Where(k => k.Length > 0).ToList();
        var matches = children.Where(c => c.Width > 0 && c.Height > 0 &&
                                          keys.Any(k => CompactLabel(c.Text).Equals(k, StringComparison.OrdinalIgnoreCase)))
                              .ToList();
        foreach (var m in matches)
        {
            FileLogger.Log($"   [ButtonCandidate] '{m.Text}' HWND=0x{m.Hwnd.ToInt64():X} Class='{m.ClassName}' Id={m.Id} Rect=({m.Rect.Left},{m.Rect.Top},{m.Rect.Right},{m.Rect.Bottom}) inside={IsInside(m.Center, bounds)}");
        }

        return matches.FirstOrDefault(m => IsInside(m.Center, bounds));
    }

    internal static bool IsInside((int X, int Y) point, Win32Native.RECT bounds) =>
        point.X >= bounds.Left && point.X <= bounds.Right && point.Y >= bounds.Top && point.Y <= bounds.Bottom;

    private static Win32Native.RECT GetRect(IntPtr hwnd)
    {
        Win32Native.GetWindowRect(hwnd, out var rect);
        return rect;
    }

    private async Task ClickNamedButtonAsync(
        IntPtr windowHwnd,
        Win32Native.RECT windowRect,
        AutomationElement? windowElem,
        IEnumerable<string> names,
        WindowOffset fallback,
        string label,
        CancellationToken cancellationToken)
    {
        var nameList = names.ToList();

        // 1. Win32 child with matching text (Prosoft toolbar buttons expose their caption)
        var button = FindButtonByNames(GetChildren(windowHwnd), nameList, windowRect);
        if (button is not null)
        {
            FileLogger.Log($"[ClickButton] '{label}' via Win32 HWND=0x{button.Hwnd.ToInt64():X} at ({button.Center.X}, {button.Center.Y})");
            await GuardedClickAsync(windowHwnd, button.Center.X, button.Center.Y, $"ปุ่ม {label}", cancellationToken);
            return;
        }

        // 2. UIA
        if (windowElem is not null)
        {
            try
            {
                var keys = nameList.Select(CompactLabel).ToList();
                var element = windowElem.FindAllDescendants().FirstOrDefault(e =>
                    keys.Any(k => CompactLabel(Safe(() => e.Name)).Equals(k, StringComparison.OrdinalIgnoreCase)) &&
                    !e.BoundingRectangle.IsEmpty &&
                    IsInside((e.BoundingRectangle.Left + e.BoundingRectangle.Width / 2, e.BoundingRectangle.Top + e.BoundingRectangle.Height / 2), windowRect));
                if (element is not null)
                {
                    // One real mouse click at the caption centre, exactly like a user. (InvokeOrClick fires
                    // BM_CLICK + Invoke + Click + ClickAt, which can press Save twice or only focus a label.)
                    var r = element.BoundingRectangle;
                    var (cx, cy) = (r.Left + r.Width / 2, r.Top + r.Height / 2);
                    FileLogger.Log($"[ClickButton] '{label}' via UIA '{element.Name}' → mouse click at ({cx}, {cy})");
                    Win32Native.SetForegroundWindow(windowHwnd);
                    await Task.Delay(80, cancellationToken);
                    await GuardedClickAsync(windowHwnd, cx, cy, $"ปุ่ม {label}", cancellationToken);
                    return;
                }
            }
            catch (Exception ex)
            {
                FileLogger.Log($"[ClickButton] UIA lookup for '{label}' failed: {ex.Message}");
            }
        }

        // 3. Calibrated offset
        var pt = ToScreenPoint(windowRect, fallback);
        FileLogger.Log($"[ClickButton] '{label}' via offset at ({pt.X}, {pt.Y})");
        await GuardedClickAsync(windowHwnd, pt.X, pt.Y, $"ปุ่ม {label}", cancellationToken);
    }

    private async Task SwitchToPriceLevelTabAsync(
        IntPtr productHwnd,
        Win32Native.RECT productRect,
        AutomationElement? productElem,
        CancellationToken cancellationToken)
    {
        var tabNames = PriceOptions.PriceLevelTabNames;

        // PowerBuilder tab pages are child windows titled with the tab caption; if it is already visible we are done.
        var page = GetChildren(productHwnd, visibleOnly: false)
            .FirstOrDefault(c => tabNames.Any(n => CompactLabel(c.Text).Equals(CompactLabel(n), StringComparison.OrdinalIgnoreCase)));
        if (page is not null && Win32Native.IsWindowVisible(page.Hwnd))
        {
            FileLogger.Log("[PriceLevelTab] Already on Price Level tab");
            return;
        }

        if (productElem is not null)
        {
            try
            {
                var tab = productElem.FindAllDescendants().FirstOrDefault(e =>
                    e.ControlType == ControlType.TabItem &&
                    tabNames.Any(n => CompactLabel(Safe(() => e.Name)).Equals(CompactLabel(n), StringComparison.OrdinalIgnoreCase)));
                if (tab is not null)
                {
                    FileLogger.Log("[PriceLevelTab] Selecting via UIA TabItem");
                    if (tab.Patterns.SelectionItem.IsSupported) tab.Patterns.SelectionItem.Pattern.Select();
                    else tab.Click();
                }
            }
            catch (Exception ex)
            {
                FileLogger.Log($"[PriceLevelTab] UIA notice: {ex.Message}");
            }
        }

        if (page is not null && await AutomationWait.UntilAsync(
                () => Win32Native.IsWindowVisible(page.Hwnd), TimeSpan.FromMilliseconds(600), TimeSpan.FromMilliseconds(100), cancellationToken))
        {
            return;
        }

        var pt = ToScreenPoint(productRect, PriceOptions.PriceLevelTabOffset);
        FileLogger.Log($"[PriceLevelTab] Clicking tab header at ({pt.X}, {pt.Y})");
        await GuardedClickAsync(productHwnd, pt.X, pt.Y, "แท็บ Price Level", cancellationToken);

        if (page is not null)
        {
            var visible = await AutomationWait.UntilAsync(
                () => Win32Native.IsWindowVisible(page.Hwnd), TimeSpan.FromSeconds(2), TimeSpan.FromMilliseconds(100), cancellationToken);
            FileLogger.Log($"[PriceLevelTab] Price Level page visible = {visible}");
        }
    }

    private static void LogVisibleDataWindows(IntPtr productHwnd)
    {
        foreach (var c in GetChildren(productHwnd).Where(c => c.ClassName.Contains("pbdw", StringComparison.OrdinalIgnoreCase)))
        {
            FileLogger.Log($"   [PriceLevel DW] HWND=0x{c.Hwnd.ToInt64():X} Id={c.Id} Rect=({c.Rect.Left},{c.Rect.Top},{c.Rect.Right},{c.Rect.Bottom})");
        }
    }

    // ---------------------------------------------------------------- popups

    private sealed record PopupInfo(IntPtr Hwnd, string Title, string Message, IReadOnlyDictionary<string, (int X, int Y)> Buttons)
    {
        public bool Has(string name) => Buttons.ContainsKey(name);
        public override string ToString() => $"Title='{Title}' Message='{Message}' Buttons=[{string.Join(",", Buttons.Keys)}]";
    }

    private static readonly string[] PopupButtonNames = ["Yes", "No", "OK", "Cancel"];

    /// <summary>
    /// Finds a message popup of the Prosoft process: standard dialogs (#32770) and PowerBuilder message
    /// windows (FNWNS380, e.g. "คำเตือน"). A window only counts when it has Yes/No/OK/Cancel buttons, which
    /// excludes the Find dialog, the product form and Prosoft's hidden frames.
    /// </summary>
    private PopupInfo? FindProcessPopup(Process process, IntPtr exclude, UIA3Automation automation)
    {
        var candidates = new List<IntPtr>();
        Win32Native.EnumWindows((h, _) =>
        {
            Win32Native.GetWindowThreadProcessId(h, out var pid);
            if (pid != (uint)process.Id || h == exclude || !Win32Native.IsWindowVisible(h)) return true;
            var cls = Win32Native.GetClass(h);
            var title = Win32Native.GetText(h);
            if (cls != "#32770" && cls != "FNWNS380") return true;
            if (title.StartsWith("Find", StringComparison.OrdinalIgnoreCase) || IsProductWindowTitle(title) || Contains(title, "myAccount")) return true;
            candidates.Add(h);
            return true;
        }, IntPtr.Zero);

        foreach (var h in candidates)
        {
            var buttons = new Dictionary<string, (int X, int Y)>(StringComparer.OrdinalIgnoreCase);
            var texts = new List<string>();
            try
            {
                foreach (var e in automation.FromHandle(h).FindAllDescendants())
                {
                    var name = Safe(() => e.Name).Replace("&", string.Empty).Trim();
                    if (name.Length == 0) continue;
                    var r = e.BoundingRectangle;
                    if (e.ControlType == ControlType.Button && PopupButtonNames.Contains(name, StringComparer.OrdinalIgnoreCase) && !r.IsEmpty)
                    {
                        buttons.TryAdd(name, (r.Left + r.Width / 2, r.Top + r.Height / 2));
                    }
                    else if (e.ControlType == ControlType.Text)
                    {
                        texts.Add(name);
                    }
                }
            }
            catch (Exception ex)
            {
                FileLogger.Log($"[Popup] UIA read failed for HWND=0x{h.ToInt64():X}: {ex.Message}");
            }

            if (buttons.Count == 0) continue;

            var message = string.Join(" ", texts.Concat(GetChildren(h)
                .Where(c => c.ClassName.Equals("Static", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(c.Text))
                .Select(c => c.Text.Trim())).Distinct());
            return new PopupInfo(h, Win32Native.GetText(h), message, buttons);
        }

        return null;
    }

    private static async Task<bool> ClickPopupButtonAsync(PopupInfo popup, string name, CancellationToken cancellationToken)
    {
        if (!popup.Buttons.TryGetValue(name, out var pt)) return false;
        FileLogger.Log($"[Popup] Clicking '{name}' at ({pt.X}, {pt.Y}) on {popup}");
        Win32Native.SetForegroundWindow(popup.Hwnd);
        await Task.Delay(80, cancellationToken);
        await GuardedClickAsync(popup.Hwnd, pt.X, pt.Y, $"ปุ่ม {name} ใน popup '{popup.Title}'", cancellationToken);
        await AutomationWait.UntilAsync(
            () => !Win32Native.IsWindow(popup.Hwnd) || !Win32Native.IsWindowVisible(popup.Hwnd),
            TimeSpan.FromSeconds(2), TimeSpan.FromMilliseconds(100), cancellationToken);
        return true;
    }

    internal static bool IsProductSaveError(string title, string message)
    {
        string[] markers = ["Error", "ผิดพลาด", "ไม่สามารถ", "ไม่ถูกต้อง", "ไม่พบ", "ห้าม", "ซ้ำ", "คำเตือน", "Warning"];
        return markers.Any(m => title.Contains(m, StringComparison.OrdinalIgnoreCase) ||
                                message.Contains(m, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Handles popups after Save. Yes/No = "confirm save?" → Yes. OK-only with an error/warning marker → Failed.
    /// Returns null on success or the error text.
    /// </summary>
    private async Task<string?> HandleProductSavePopupsAsync(
        Process process,
        IntPtr productHwnd,
        IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        using var automation = new UIA3Automation();
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (DateTime.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var popup = FindProcessPopup(process, productHwnd, automation);
            if (popup is null)
            {
                await Task.Delay(200, cancellationToken);
                continue;
            }

            FileLogger.Log($"[ProductSave] Popup {popup}");

            if (popup.Has("Yes") && popup.Has("No"))
            {
                Report(progress, $"ยืนยันการบันทึก ({popup.Title}) — กด Yes");
                await ClickPopupButtonAsync(popup, "Yes", cancellationToken);
                deadline = DateTime.UtcNow.AddSeconds(4); // wait for a follow-up popup
                continue;
            }

            var isError = IsProductSaveError(popup.Title, popup.Message);
            if (!await ClickPopupButtonAsync(popup, "OK", cancellationToken))
            {
                await ClickPopupButtonAsync(popup, "Cancel", cancellationToken);
            }

            if (isError)
            {
                var text = string.IsNullOrWhiteSpace(popup.Message) ? popup.Title : $"{popup.Title}: {popup.Message}";
                return $"Prosoft แจ้ง: {text} — ตรวจสอบรายการนี้ในโปรแกรมอีกครั้ง";
            }

            deadline = DateTime.UtcNow.AddSeconds(2);
        }

        return null;
    }

    /// <summary>
    /// Clears popups left over from a previous item before starting the next one. Prefers "No" so that
    /// unconfirmed edits (e.g. a price typed for an item that then failed) are discarded, never saved.
    /// </summary>
    private async Task DismissStrayPopupsAsync(Process process, IntPtr productHwnd, CancellationToken cancellationToken)
    {
        using var automation = new UIA3Automation();
        for (int i = 0; i < 3; i++)
        {
            var popup = FindProcessPopup(process, productHwnd, automation);
            if (popup is null) return;
            FileLogger.Log($"[ProductPrice] Dismissing stray popup {popup}");
            if (await ClickPopupButtonAsync(popup, "No", cancellationToken)) continue;
            if (await ClickPopupButtonAsync(popup, "OK", cancellationToken)) continue;
            if (!await ClickPopupButtonAsync(popup, "Cancel", cancellationToken)) return;
        }
    }

    // ---------------------------------------------------------------- helpers

    internal static (int X, int Y) ToScreenPoint(Win32Native.RECT rect, WindowOffset offset) =>
        (rect.Left + offset.X, offset.FromBottom ? rect.Bottom - offset.Y : rect.Top + offset.Y);

    internal static string CompactLabel(string? value) =>
        string.IsNullOrEmpty(value)
            ? string.Empty
            : new string(value.Where(c => !char.IsWhiteSpace(c) && c != '&').ToArray());
}
