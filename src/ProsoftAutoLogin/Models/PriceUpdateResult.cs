namespace ProsoftAutoLogin.Models;

public sealed record PriceUpdateResult(
    bool IsSuccess,
    string Message,
    int SucceededCount = 0,
    int FailedCount = 0)
{
    public static PriceUpdateResult Success(string message, int succeeded = 0, int failed = 0) =>
        new(true, message, succeeded, failed);

    public static PriceUpdateResult Error(string message, int succeeded = 0, int failed = 0) =>
        new(false, message, succeeded, failed);
}
