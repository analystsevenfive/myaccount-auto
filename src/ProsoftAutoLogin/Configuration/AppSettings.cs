using ProsoftAutoLogin.Models;

namespace ProsoftAutoLogin.Configuration;

public sealed class AppSettings
{
    public ProsoftOptions Prosoft { get; set; } = new();
}

/// <summary>
/// A click point relative to a window rectangle. X is measured from the left edge;
/// Y is measured from the top edge, or from the bottom edge when FromBottom is true.
/// Used only as a last-resort fallback after UIA / Win32 text lookup fails.
/// </summary>
public sealed class WindowOffset
{
    public int X { get; set; }
    public int Y { get; set; }
    public bool FromBottom { get; set; }
}

/// <summary>
/// Flow: Enterprise Manager → IC Setup → กำหนดรหัสสินค้า → Find → (รหัสสินค้า) → Go → Select
/// → แท็บ Price Level → แถว 1 ระดับที่ 1 = ราคาใหม่ → Save
/// </summary>
public sealed class ProductPriceOptions
{
    public string CsvPath { get; set; } = "input/input_price.csv";
    public string ItemCodeColumn { get; set; } = "รหัสสินค้า";
    public string PriceColumn { get; set; } = "ราคาระดับ1";
    public List<string> PriceColumnAliases { get; set; } =
        ["ราคาระดับ 1", "ระดับที่ 1", "ราคาขาย", "ราคาใหม่", "PriceLevel1", "Price"];

    public List<string> ModuleAliases { get; set; } = ["Enterprise Manager"];
    public List<string> SubModuleAliases { get; set; } = ["IC Setup"];
    public List<string> TargetAliases { get; set; } = ["กำหนดรหัสสินค้า"];

    /// <summary>Names containing any of these are never treated as the target (e.g. กำหนดรหัสสินค้าบริการ).</summary>
    public List<string> TargetExcludeContains { get; set; } = ["บริการ"];

    /// <summary>Zero-based position of "กำหนดรหัสสินค้า" among the IC Setup icons (keyboard fallback).</summary>
    public int TargetIconIndex { get; set; } = 0;

    /// <summary>Fallback double-click point relative to the PBListView rectangle.</summary>
    public WindowOffset TargetIconOffset { get; set; } = new() { X = 45, Y = 30 };

    public List<string> FindDialogTitleContains { get; set; } = ["Find", "ค้นหา"];
    public List<string> FindButtonNames { get; set; } = ["Find", "ค้นหา"];
    public List<string> SaveButtonNames { get; set; } = ["Save", "บันทึก"];
    public List<string> SelectButtonNames { get; set; } = ["Select", "เลือก"];
    public List<string> CloseButtonNames { get; set; } = ["Close", "ปิด"];
    public List<string> PriceLevelTabNames { get; set; } = ["Price Level"];

    /// <summary>Value for the Find dialog's "Group by" combo; the dialog may open with nothing selected (0 results).</summary>
    public string FindGroupByText { get; set; } = "รหัสสินค้า";

    /// <summary>Max wait for the product list Prosoft loads every time the Find dialog opens ("Running...").</summary>
    public int FindInitialLoadTimeoutSeconds { get; set; } = 240;

    // Fallback click points relative to the Find รหัสสินค้า dialog (790x480).
    public WindowOffset FindSelectButtonOffset { get; set; } = new() { X = 47, Y = 18, FromBottom = true };
    public WindowOffset FindCloseButtonOffset { get; set; } = new() { X = 515, Y = 18, FromBottom = true };

    // Fallback click points relative to the "กำหนดรหัสสินค้า" window (measured on a 784x480 window).
    public WindowOffset FindButtonOffset { get; set; } = new() { X = 199, Y = 14, FromBottom = true };
    public WindowOffset SaveButtonOffset { get; set; } = new() { X = 74, Y = 14, FromBottom = true };
    public WindowOffset PriceLevelTabOffset { get; set; } = new() { X = 232, Y = 66, FromBottom = true };

    /// <summary>Row 1, column "ระดับที่ 1" on the Price Level grid.</summary>
    public WindowOffset PriceLevel1CellOffset { get; set; } = new() { X = 445, Y = 190 };

    /// <summary>รหัสสินค้า field on the form; clicked (nothing typed) so its value can be read for verification.</summary>
    public WindowOffset CodeFieldOffset { get; set; } = new() { X = 190, Y = 40 };

    public bool SaveAfterEachItem { get; set; } = true;
    public int SearchResultWaitMilliseconds { get; set; } = 1500;
    public int TimeoutSeconds { get; set; } = 15;
}

public sealed class ProsoftOptions
{
    public string? ExecutablePath { get; set; } =
        @"C:\Program Files (x86)\Prosoft\myAccount\Bin\myaccount.exe";

    public List<string> ProcessNames { get; set; } = ["myAccount", "Prosoft"];

    public List<string> LoginWindowTitleContains { get; set; } =
        ["myAccount", "Prosoft", "Login"];

    public List<string> SuccessWindowTitleContains { get; set; } = ["myAccount"];

    public int AttachTimeoutSeconds { get; set; } = 15;

    public int ResultTimeoutSeconds { get; set; } = 15;

    public int PollIntervalMilliseconds { get; set; } = 150;

    public ProductPriceOptions ProductPrice { get; set; } = new();

    public List<ControlSelector> UserNameSelectors { get; set; } =
    [
        new() { AutomationId = "cboUserName", ControlType = "ComboBox" },
        new() { NameContains = "User Name", ControlType = "ComboBox" },
        new() { NameContains = "User", ControlType = "ComboBox" },
        new() { ControlType = "ComboBox", Index = 0 },
        new() { AutomationId = "txtUserName", ControlType = "Edit" },
        new() { NameContains = "User", ControlType = "Edit" }
    ];

    public List<ControlSelector> ProfileSelectors { get; set; } =
    [
        new() { AutomationId = "cboProfile", ControlType = "ComboBox" },
        new() { NameContains = "Profile", ControlType = "ComboBox" },
        new() { ControlType = "ComboBox", Index = 1 }
    ];

    public List<ControlSelector> PasswordSelectors { get; set; } =
    [
        new() { IsPassword = true, ControlType = "Edit" },
        new() { AutomationId = "txtPassword", ControlType = "Edit" },
        new() { NameContains = "Password", ControlType = "Edit" },
        new() { ExcludeComboBoxChildren = true, ControlType = "Edit" },
        new() { IsPassword = true }
    ];

    public List<ControlSelector> LoginButtonSelectors { get; set; } =
    [
        new() { NameContains = "OK", ControlType = "Button" },
        new() { NameContains = "ตกลง", ControlType = "Button" },
        new() { AutomationId = "cb_ok", ControlType = "Button" },
        new() { AutomationId = "btnLogin", ControlType = "Button" },
        new() { NameContains = "Login", ControlType = "Button" }
    ];

    public List<string> DialogButtonNames { get; set; } = ["OK", "ตกลง"];
}
