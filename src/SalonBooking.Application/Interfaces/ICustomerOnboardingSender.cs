namespace SalonBooking.Application.Interfaces;

public interface ICustomerOnboardingSender
{
    bool IsReady { get; }

    Task<CustomerOnboardingSendResult> SendAsync(
        CustomerOnboardingDispatch dispatch,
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
