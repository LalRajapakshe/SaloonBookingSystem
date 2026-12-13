namespace SalonBooking.Application.Common.Settings;

public sealed class CustomerOnboardingOptions
{
    public const string SectionName = "CustomerOnboarding";

    public int ActivationHours { get; set; } = 72;

    public int MaxActivationAttempts { get; set; } = 5;

    public int ResetCodeMinutes { get; set; } = 15;

    public int MaxResetAttempts { get; set; } = 5;

    public int ResetCooldownSeconds { get; set; } = 60;

    public int MaxResetRequestsPerHour { get; set; } = 3;

    /// <summary>
    /// Digits only, without a plus. Used to accept international input and to address WhatsApp.
    /// Empty until the salon configures it. Example: 94.
    /// </summary>
    public string CountryCallingCode { get; set; } = string.Empty;

    public string AppleAppStoreUrl { get; set; } = string.Empty;

    public string GooglePlayUrl { get; set; } = string.Empty;

    public WhatsAppBusinessOptions WhatsApp { get; set; } = new();

    public int EffectiveActivationHours => ActivationHours is < 1 or > 168 ? 72 : ActivationHours;

    public int EffectiveMaxAttempts => MaxActivationAttempts is < 1 or > 10 ? 5 : MaxActivationAttempts;

    public int EffectiveResetCodeMinutes => ResetCodeMinutes is < 5 or > 60 ? 15 : ResetCodeMinutes;

    public int EffectiveMaxResetAttempts => MaxResetAttempts is < 1 or > 10 ? 5 : MaxResetAttempts;

    public int EffectiveResetCooldownSeconds => ResetCooldownSeconds is < 30 or > 600 ? 60 : ResetCooldownSeconds;

    public int EffectiveMaxResetRequestsPerHour => MaxResetRequestsPerHour is < 1 or > 10 ? 3 : MaxResetRequestsPerHour;
}

public sealed class WhatsAppBusinessOptions
{
    public bool Enabled { get; set; }

    public string GraphApiVersion { get; set; } = "v21.0";

    public string PhoneNumberId { get; set; } = string.Empty;

    public string AccessToken { get; set; } = string.Empty;

    public string TemplateName { get; set; } = string.Empty;

    public string TemplateLanguage { get; set; } = "en";

    /// <summary>
    /// Authentication-template name for password reset. This is separate from the onboarding template.
    /// </summary>
    public string ResetTemplateName { get; set; } = string.Empty;

    public string ResetTemplateLanguage { get; set; } = "en";
}
