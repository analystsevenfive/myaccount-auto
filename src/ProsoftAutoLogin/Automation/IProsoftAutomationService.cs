using ProsoftAutoLogin.Models;

namespace ProsoftAutoLogin.Automation;

public interface IProsoftAutomationService
{
    Task<LoginResult> LoginAsync(
        string? password,
        IProgress<string>? progress,
        CancellationToken cancellationToken);

    Task<LoginResult> LoginAsync(
        string? username,
        string? password,
        IProgress<string>? progress,
        CancellationToken cancellationToken);

    Task<LoginResult> LoginAsync(
        string? username,
        string? password,
        string? profile,
        IProgress<string>? progress,
        CancellationToken cancellationToken);

    /// <summary>Enterprise Manager → IC Setup → กำหนดรหัสสินค้า</summary>
    Task<NavigationResult> NavigateToProductMasterAsync(
        IProgress<string>? progress,
        CancellationToken cancellationToken);

    /// <summary>For each CSV row: Find รหัสสินค้า → Price Level → ระดับที่ 1 → Save.</summary>
    Task<PriceUpdateResult> UpdatePriceLevelsFromCsvAsync(
        string? csvPath,
        IProgress<string>? progress,
        CancellationToken cancellationToken);

    Task<string> ExportUiTreeAsync(CancellationToken cancellationToken);
}
