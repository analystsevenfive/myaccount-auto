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
                error = await UpdateSingleItemPriceAsync(process, mainHwnd, productHwnd, productRect, productElem, item, tag, progress, cancellationToken);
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

        if (VerifyLoadedItemCode(productHwnd, productElem, item.ItemCode) is false)
        {
            return "หน้ากำหนดรหัสสินค้าไม่ได้แสดงรหัสที่ค้นหา (ไม่ได้แก้ราคา)";
        }

        // 3. Price Level tab
        Report(progress, $"{tag}: เลือกแท็บ Price Level...");
        await SwitchToPriceLevelTabAsync(productHwnd, productRect, productElem, cancellationToken);
        await Task.Delay(400, cancellationToken);

        // 4. Row 1 / ระดับที่ 1
        var cell = ToScreenPoint(productRect, opts.PriceLevel1CellOffset);
        FileLogger.Log($"[PriceLevel] Setting row 1 'ระดับที่ 1' = '{item.PriceText}' at ({cell.X}, {cell.Y}) window=({productRect.Left},{productRect.Top},{productRect.Right},{productRect.Bottom})");
        LogVisibleDataWindows(productHwnd);
        Report(progress, $"{tag}: กรอกราคาระดับที่ 1 = {item.PriceText}...");
        await SetFieldTextSafeAsync(cell.X, cell.Y, item.PriceText, cancellationToken, productHwnd);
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
        await Win32Native.ClickScreenPointAsync(listRect.Right - 15, listRect.Bottom - 15, cancellationToken);
        await Task.Delay(150, cancellationToken);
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
            await Win32Native.DoubleClickScreenPointAsync(pt.X, pt.Y, cancellationToken);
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
        foreach (var c in children.Where(c => c.ClassName is "Edit" or "ComboBox" or "Button" || c.ClassName.Contains("pbdw", StringComparison.OrdinalIgnoreCase)))
        {
            FileLogger.Log($"   [ProductFind] HWND=0x{c.Hwnd.ToInt64():X} Class='{c.ClassName}' Id={c.Id} Text='{c.Text}' Rect=({c.Rect.Left},{c.Rect.Top},{c.Rect.Right},{c.Rect.Bottom})");
        }

        // The code box is the edit on the "Group by" row (top-most visible edit).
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
        await Win32Native.ClickScreenPointAsync(codeEdit.Center.X, codeEdit.Center.Y, cancellationToken);
        await Task.Delay(80, cancellationToken);
        Win32Native.SendMessage(codeEdit.Hwnd, Win32Native.WM_SETTEXT, IntPtr.Zero, itemCode);
        Win32Native.SendMessage(findHwnd, Win32Native.WM_COMMAND, (IntPtr)((0x0300 << 16) | (codeEdit.Id & 0xFFFF)), codeEdit.Hwnd);
        await Task.Delay(100, cancellationToken);

        var typed = Win32Native.GetEditText(codeEdit.Hwnd);
        if (!string.Equals(typed.Trim(), itemCode, StringComparison.OrdinalIgnoreCase))
        {
            // Fallback: keyboard paste
            await Win32Native.SendKeyCombinationAsync(Win32Native.VK_CONTROL, Win32Native.VK_A, cancellationToken);
            await Win32Native.SendKeyPressAsync(Win32Native.VK_BACK, cancellationToken);
            Win32Native.SetClipboardTextSafe(itemCode);
            await Win32Native.SendKeyCombinationAsync(Win32Native.VK_CONTROL, Win32Native.VK_V, cancellationToken);
            await Task.Delay(100, cancellationToken);
            typed = Win32Native.GetEditText(codeEdit.Hwnd);
        }
        FileLogger.Log($"[ProductFind] Code box text = '{typed}'");

        // Go [>] — green arrow next to "(F2)"; F2 as keyboard fallback.
        var f2Label = children.FirstOrDefault(c => c.Id == 1027 || (c.ClassName == "Button" && c.Text.Contains("F2")));
        var goButton = children.FirstOrDefault(c => c.ClassName == "Button" && c.Id == 1019)
                       ?? (f2Label is null ? null : children.FirstOrDefault(c =>
                           c.ClassName == "Button" && c.Hwnd != f2Label.Hwnd &&
                           Math.Abs(c.Rect.Top - f2Label.Rect.Top) <= 15 &&
                           c.Rect.Right <= f2Label.Rect.Left + 5 && c.Rect.Right >= f2Label.Rect.Left - 25));

        if (goButton is not null)
        {
            FileLogger.Log($"[ProductFind] Clicking Go [>] at ({goButton.Center.X}, {goButton.Center.Y})");
            await Win32Native.ClickScreenPointAsync(goButton.Center.X, goButton.Center.Y, cancellationToken);
        }
        else
        {
            FileLogger.Log("[ProductFind] Go button not found; sending F2");
            await Win32Native.SendKeyPressAsync(Win32Native.VK_F2, cancellationToken);
        }

        await Task.Delay(Math.Max(300, PriceOptions.SearchResultWaitMilliseconds), cancellationToken);

        var count = ReadFindResultCount(findHwnd);
        FileLogger.Log($"[ProductFind] Result count label = {(count?.ToString() ?? "unreadable")}");
        if (count == 0)
        {
            return "ไม่พบรหัสสินค้าในระบบ Prosoft";
        }

        // Prefer the exact code cell if UIA exposes the result grid; otherwise row 1.
        var exactCell = FindExactTextElement(findHwnd, itemCode);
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
            Win32Native.GetWindowRect(findHwnd, out var dlgRect);
            rowX = dw is not null ? dw.Rect.Left + 80 : dlgRect.Left + 80;
            rowY = dw is not null ? dw.Rect.Top + 24 : dlgRect.Top + 115;
            FileLogger.Log($"[ProductFind] Exact code not readable in grid; selecting row 1 at ({rowX}, {rowY})");
        }

        await Win32Native.ClickScreenPointAsync(rowX, rowY, cancellationToken);
        await Task.Delay(150, cancellationToken);

        var selectButton = FindButtonByNames(children, PriceOptions.SelectButtonNames);
        if (selectButton is not null)
        {
            FileLogger.Log($"[ProductFind] Clicking Select at ({selectButton.Center.X}, {selectButton.Center.Y})");
            await Win32Native.ClickScreenPointAsync(selectButton.Center.X, selectButton.Center.Y, cancellationToken);
        }
        else
        {
            await Win32Native.DoubleClickScreenPointAsync(rowX, rowY, cancellationToken);
        }

        if (await WaitForWindowClosedAsync(findHwnd, TimeSpan.FromSeconds(3), cancellationToken)) return null;

        FileLogger.Log("[ProductFind] Dialog still open after Select; pressing Enter");
        Win32Native.SetForegroundWindow(findHwnd);
        await Win32Native.SendKeyPressAsync(Win32Native.VK_RETURN, cancellationToken);
        if (await WaitForWindowClosedAsync(findHwnd, TimeSpan.FromSeconds(3), cancellationToken)) return null;

        return "เลือกรหัสสินค้าจากหน้าต่าง Find ไม่สำเร็จ (อาจไม่พบรหัสนี้)";
    }

    private static int? ReadFindResultCount(IntPtr findHwnd)
    {
        foreach (var c in GetChildren(findHwnd))
        {
            var m = Regex.Match(c.Text ?? string.Empty, @"All\s*:\s*(\d+)", RegexOptions.IgnoreCase);
            if (m.Success && int.TryParse(m.Groups[1].Value, out var n)) return n;
        }

        return null;
    }

    private static AutomationElement? FindExactTextElement(IntPtr hwnd, string text)
    {
        try
        {
            using var automation = new UIA3Automation();
            var root = automation.FromHandle(hwnd);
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
        foreach (var c in GetChildren(productHwnd).Where(c => c.ClassName.Equals("Edit", StringComparison.OrdinalIgnoreCase)))
        {
            var text = Win32Native.GetEditText(c.Hwnd).Trim();
            if (text.Equals(itemCode, StringComparison.OrdinalIgnoreCase))
            {
                FileLogger.Log($"[VerifyItem] Loaded item '{itemCode}' confirmed via Win32 edit");
                return true;
            }
        }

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

        FileLogger.Log($"[VerifyItem] Could not read item code from form; continuing with Find-dialog result for '{itemCode}'");
        return null;
    }

    private async Task CloseFindDialogAsync(IntPtr findHwnd, CancellationToken cancellationToken)
    {
        if (!Win32Native.IsWindow(findHwnd) || !Win32Native.IsWindowVisible(findHwnd)) return;
        var close = FindButtonByNames(GetChildren(findHwnd), PriceOptions.CloseButtonNames);
        if (close is not null)
        {
            await Win32Native.ClickScreenPointAsync(close.Center.X, close.Center.Y, cancellationToken);
        }
        else
        {
            Win32Native.SetForegroundWindow(findHwnd);
            await Win32Native.SendKeyPressAsync(0x1B /* VK_ESCAPE */, cancellationToken);
        }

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
        if (mainHwnd != IntPtr.Zero) Win32Native.SetForegroundWindow(mainHwnd);
        if (productHwnd != IntPtr.Zero && productHwnd != mainHwnd) Win32Native.SetForegroundWindow(productHwnd);
    }

    private static ChildInfo? FindButtonByNames(IEnumerable<ChildInfo> children, IEnumerable<string> names)
    {
        var keys = names.Select(CompactLabel).Where(k => k.Length > 0).ToList();
        return children.FirstOrDefault(c => c.Width > 0 && c.Height > 0 &&
                                            keys.Any(k => CompactLabel(c.Text).Equals(k, StringComparison.OrdinalIgnoreCase)));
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
        var button = FindButtonByNames(GetChildren(windowHwnd), nameList);
        if (button is not null)
        {
            FileLogger.Log($"[ClickButton] '{label}' via Win32 HWND=0x{button.Hwnd.ToInt64():X} at ({button.Center.X}, {button.Center.Y})");
            await Win32Native.ClickScreenPointAsync(button.Center.X, button.Center.Y, cancellationToken);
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
                    !e.BoundingRectangle.IsEmpty);
                if (element is not null)
                {
                    FileLogger.Log($"[ClickButton] '{label}' via UIA '{element.Name}'");
                    InvokeOrClick(element);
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
        await Win32Native.ClickScreenPointAsync(pt.X, pt.Y, cancellationToken);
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
        await Win32Native.ClickScreenPointAsync(pt.X, pt.Y, cancellationToken);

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

    private static IntPtr FindProcessPopup(Process process, IntPtr exclude)
    {
        var popup = IntPtr.Zero;
        Win32Native.EnumWindows((h, _) =>
        {
            Win32Native.GetWindowThreadProcessId(h, out var pid);
            if (pid == (uint)process.Id && h != exclude && Win32Native.IsWindowVisible(h) && Win32Native.GetClass(h) == "#32770")
            {
                popup = h;
                return false;
            }
            return true;
        }, IntPtr.Zero);
        return popup;
    }

    private static string ReadPopupMessage(IntPtr popup) =>
        string.Join(" ", GetChildren(popup)
            .Where(c => c.ClassName.Equals("Static", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(c.Text))
            .Select(c => c.Text.Trim()));

    internal static bool IsProductSaveError(string title, string message)
    {
        string[] markers = ["Error", "ผิดพลาด", "ไม่สามารถ", "ไม่ถูกต้อง", "ไม่พบ", "ห้าม", "ซ้ำ", "คำเตือน", "Warning"];
        return markers.Any(m => title.Contains(m, StringComparison.OrdinalIgnoreCase) ||
                                message.Contains(m, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Clicks through confirmation popups after Save. Returns null on success or the error text.</summary>
    private async Task<string?> HandleProductSavePopupsAsync(
        Process process,
        IntPtr productHwnd,
        IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (DateTime.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var popup = FindProcessPopup(process, productHwnd);
            if (popup == IntPtr.Zero)
            {
                await Task.Delay(200, cancellationToken);
                continue;
            }

            var title = Win32Native.GetText(popup);
            var message = ReadPopupMessage(popup);
            FileLogger.Log($"[ProductSave] Popup HWND=0x{popup.ToInt64():X} Title='{title}' Message='{message}'");

            var buttons = Win32Native.GetChildButtons(popup);
            var yes = buttons.FirstOrDefault(b => b.CtrlId == 6 || CompactLabel(b.Text).Equals("Yes", StringComparison.OrdinalIgnoreCase) || CompactLabel(b.Text) == "ใช่");
            bool isError = IsProductSaveError(title, message);

            if (yes is not null && !isError)
            {
                Report(progress, $"ยืนยันการบันทึก: {message}");
                await ClickDialogButtonCleanlyAsync(yes.Hwnd, popup, isYesButton: true, cancellationToken);
                deadline = DateTime.UtcNow.AddSeconds(4); // wait for a follow-up popup
                continue;
            }

            var ok = DialogButtons.FindHwnd(popup, isConfirmPrompt: false);
            if (ok == IntPtr.Zero) ok = Win32Native.FindOkButtonHwnd(popup);
            if (ok != IntPtr.Zero)
            {
                await ClickDialogButtonCleanlyAsync(ok, popup, isYesButton: false, cancellationToken);
            }

            if (isError)
            {
                var text = string.IsNullOrWhiteSpace(message) ? title : $"{title}: {message}";
                return $"Prosoft แจ้ง: {text}";
            }

            deadline = DateTime.UtcNow.AddSeconds(2);
        }

        return null;
    }

    private async Task DismissStrayPopupsAsync(Process process, IntPtr productHwnd, CancellationToken cancellationToken)
    {
        for (int i = 0; i < 3; i++)
        {
            var popup = FindProcessPopup(process, productHwnd);
            if (popup == IntPtr.Zero) return;
            FileLogger.Log($"[ProductPrice] Dismissing popup Title='{Win32Native.GetText(popup)}' Message='{ReadPopupMessage(popup)}'");
            var ok = Win32Native.FindOkButtonHwnd(popup);
            if (ok == IntPtr.Zero) ok = DialogButtons.FindHwnd(popup, isConfirmPrompt: false);
            if (ok == IntPtr.Zero) return;
            await ClickDialogButtonCleanlyAsync(ok, popup, isYesButton: false, cancellationToken);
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
