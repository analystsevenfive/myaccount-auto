using System.Windows;
using System.Windows.Input;
using ProsoftAutoLogin.Automation;
using ProsoftAutoLogin.Configuration;

namespace ProsoftAutoLogin;

public partial class MainWindow : Window
{
    private readonly ProsoftAutomationService _automation;
    private CancellationTokenSource? _loginCancellation;

    public MainWindow()
    {
        InitializeComponent();

        try
        {
            var settings = SettingsLoader.Load();
            _automation = new ProsoftAutomationService(settings.Prosoft);
        }
        catch (Exception ex)
        {
            _automation = new ProsoftAutomationService(new ProsoftOptions());
            Loaded += (_, _) =>
                StatusText.Text = $"อ่าน appsettings.json ไม่สำเร็จ: {ex.Message}";
        }
    }

    private async void LoginButton_Click(object sender, RoutedEventArgs e)
    {
        var username = UsernameInput.Text?.Trim();
        var password = PasswordInput.Password;
        var profile = ProfileInput.Text?.Trim();
        var updatePrices = UpdatePriceAfterLoginCheckBox.IsChecked ?? false;

        await RunAsync("Login", async (progress, token) =>
        {
            try
            {
                var login = await _automation.LoginAsync(username, password, profile, progress, token);
                if (!login.IsSuccess || !updatePrices)
                {
                    return (login.IsSuccess, login.Message);
                }

                progress.Report("เข้าสู่ระบบเรียบร้อย กำลังปรับราคาจาก CSV...");
                var price = await _automation.UpdatePriceLevelsFromCsvAsync(null, progress, token);
                return (price.IsSuccess, $"Login สำเร็จ — {price.Message}");
            }
            finally
            {
                PasswordInput.Clear();
            }
        });
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        _loginCancellation?.Cancel();
    }

    private async void NavigateProductButton_Click(object sender, RoutedEventArgs e)
    {
        await RunAsync("Navigate", async (progress, token) =>
        {
            var result = await _automation.NavigateToProductMasterAsync(progress, token);
            return (result.IsSuccess, result.Message);
        });
    }

    private async void UpdatePriceButton_Click(object sender, RoutedEventArgs e)
    {
        await RunAsync("Price", async (progress, token) =>
        {
            var result = await _automation.UpdatePriceLevelsFromCsvAsync(null, progress, token);
            return (result.IsSuccess, result.Message);
        });
    }

    private async Task RunAsync(
        string name,
        Func<IProgress<string>, CancellationToken, Task<(bool IsSuccess, string Message)>> action)
    {
        _loginCancellation = new CancellationTokenSource();
        SetBusy(true);
        FileLogger.Log($"[UI] Start {name}");

        var progress = new Progress<string>(message => StatusText.Text = message);

        try
        {
            var (isSuccess, message) = await action(progress, _loginCancellation.Token);
            StatusText.Text = message;
            FileLogger.Log($"[{name} Result] Success={isSuccess}: {message}");
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = "ยกเลิกการทำงานแล้ว";
            FileLogger.Log($"[Cancel] {name}");
        }
        catch (Exception ex)
        {
            StatusText.Text = $"เกิดข้อผิดพลาด: {ex.Message}";
            FileLogger.Log($"[{name} Error] {ex.Message}");
        }
        finally
        {
            _loginCancellation?.Dispose();
            _loginCancellation = null;
            SetBusy(false);
        }
    }

    private async void ExportButton_Click(object sender, RoutedEventArgs e)
    {
        SetBusy(true);
        StatusText.Text = "กำลังอ่าน UI controls ของ Prosoft...";

        try
        {
            var outputPath = await _automation.ExportUiTreeAsync(CancellationToken.None);
            StatusText.Text = $"Export สำเร็จ: {outputPath}";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Export ไม่สำเร็จ: {ex.Message}";
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void PasswordInput_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && LoginButton.IsEnabled)
        {
            LoginButton_Click(LoginButton, new RoutedEventArgs());
        }
    }

    private void LaunchProsoftButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var defaultPath = @"C:\Program Files (x86)\Prosoft\myAccount\Bin\myaccount.exe";
            if (System.IO.File.Exists(defaultPath))
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = defaultPath,
                    WorkingDirectory = System.IO.Path.GetDirectoryName(defaultPath) ?? string.Empty,
                    UseShellExecute = true
                });
                StatusText.Text = "เปิดโปรแกรม Prosoft แล้ว กรุณารอหน้าต่าง Login ปรากฏ";
            }
            else
            {
                StatusText.Text = $"ไม่พบไฟล์ติดตั้ง Prosoft ที่: {defaultPath}";
            }
        }
        catch (Exception ex)
        {
            StatusText.Text = $"เปิด Prosoft ไม่สำเร็จ: {ex.Message}";
        }
    }

    private void SetBusy(bool isBusy)
    {
        LoginButton.IsEnabled = !isBusy;
        LaunchProsoftButton.IsEnabled = !isBusy;
        NavigateProductButton.IsEnabled = !isBusy;
        UpdatePriceButton.IsEnabled = !isBusy;
        ExportButton.IsEnabled = !isBusy;
        CancelButton.IsEnabled = isBusy && _loginCancellation is not null && !_loginCancellation.IsCancellationRequested;
        PasswordInput.IsEnabled = !isBusy;
        UsernameInput.IsEnabled = !isBusy;
        ProfileInput.IsEnabled = !isBusy;
        UpdatePriceAfterLoginCheckBox.IsEnabled = !isBusy;
    }
}
