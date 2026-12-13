namespace SalonBooking.Application.Interfaces;

public interface ICustomerOnboardingSender
{
    bool IsReady { get; }

    bool IsPasswordResetReady { get; }

    Task<CustomerOnboardingSendResult> SendAsync(
        CustomerOnboardingDispatch dispatch,
        CancellationToken cancellationToken = default);

    Task<CustomerOnboardingSendResult> SendPasswordResetAsync(
        PasswordResetDispatch dispatch,
        CancellationToken cancellationToken = default);
}

public sealed class CustomerOnboardingDispatch
{
    public required string ToDigits { get; init; }

    public required string GreetingName { get; init; }

    public required string LoginMobile { get; init; }

    public required string ActivationCode { get; init; }

    public required string AppleAppStoreUrl { get; init; }

    public required string GooglePlayUrl { get; init; }
}

public sealed class PasswordResetDispatch
{
    public required string ToDigits { get; init; }

    public required string ResetCode { get; init; }

    public required int ExpiresInMinutes { get; init; }
}

public sealed class CustomerOnboardingSendResult
{
    public bool Sent { get; init; }

    public string? ProviderMessageId { get; init; }

    public string? Error { get; init; }

    public static CustomerOnboardingSendResult Succeeded(string? providerMessageId) =>
        new() { Sent = true, ProviderMessageId = providerMessageId };

    public static CustomerOnboardingSendResult Failed(string error) =>
        new() { Sent = false, Error = error };
}
