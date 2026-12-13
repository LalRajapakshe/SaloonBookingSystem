namespace SalonBooking.Application.Features.Customer;

public static class CustomerOnboardingStatus
{ 
    public const string NotStarted = "NotStarted";

    public const string Pending = "Pending";

    public const string Sending = "Sending";

    public const string Sent = "Sent";

    public const string Failed = "Failed";

    public const string SkippedNoConsent = "SkippedNoConsent";

    public const string SkippedNoMobile = "SkippedNoMobile";

    public const string NotConfigured = "NotConfigured";

    public const string AlreadySent = "AlreadySent";

    public const string AlreadyActivated = "AlreadyActivated";
}
