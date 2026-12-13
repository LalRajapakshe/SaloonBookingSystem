using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SalonBooking.Application.Common.Settings;
using SalonBooking.Application.Interfaces;

namespace SalonBooking.Infrastructure.Messaging;

/// <summary>
/// Sends the approved WhatsApp Business template. Credentials stay in server configuration.
/// The activation code is placed only in the outbound template body and is not logged.
/// </summary>
public sealed class WhatsAppCloudOnboardingSender : ICustomerOnboardingSender
{
    private static readonly Regex GraphVersion = new("^v\\d+\\.\\d+$", RegexOptions.CultureInvariant);

    private readonly HttpClient _http;
    private readonly CustomerOnboardingOptions _options;
    private readonly ILogger<WhatsAppCloudOnboardingSender> _logger;

    public WhatsAppCloudOnboardingSender(
        HttpClient http,
        IOptions<CustomerOnboardingOptions> options,
        ILogger<WhatsAppCloudOnboardingSender> logger)
    {
        _http = http;
        _options = options.Value;
        _logger = logger;
    }

    public bool IsReady => ReadyForTemplate(_options.WhatsApp.TemplateName);

    public bool IsPasswordResetReady => ReadyForTemplate(_options.WhatsApp.ResetTemplateName);

    private bool ReadyForTemplate(string? templateName)
    {
        var whatsApp = _options.WhatsApp;
        return whatsApp.Enabled &&
               GraphVersion.IsMatch(whatsApp.GraphApiVersion ?? string.Empty) &&
               IsDigits(whatsApp.PhoneNumberId) &&
               !string.IsNullOrWhiteSpace(whatsApp.AccessToken) &&
               IsTemplateName(templateName);
    }

    public async Task<CustomerOnboardingSendResult> SendAsync(
        CustomerOnboardingDispatch dispatch,
        CancellationToken cancellationToken = default)
    {
        if (!IsReady)
        {
            return CustomerOnboardingSendResult.Failed("WhatsApp Business is not configured.");
        }

        var whatsApp = _options.WhatsApp;
        return await SendTemplateAsync(
            dispatch.ToDigits,
            whatsApp.TemplateName.Trim(),
            whatsApp.TemplateLanguage,
            [
                Text(dispatch.GreetingName),
                Text(dispatch.LoginMobile),
                Text(dispatch.ActivationCode),
                Text(dispatch.AppleAppStoreUrl),
                Text(dispatch.GooglePlayUrl)
            ],
            "onboarding",
            cancellationToken);
    }

    public Task<CustomerOnboardingSendResult> SendPasswordResetAsync(
        PasswordResetDispatch dispatch,
        CancellationToken cancellationToken = default)
    {
        if (!IsPasswordResetReady)
        {
            return Task.FromResult(CustomerOnboardingSendResult.Failed("WhatsApp password reset is not configured."));
        }

        var whatsApp = _options.WhatsApp;
        return SendTemplateAsync(
            dispatch.ToDigits,
            whatsApp.ResetTemplateName.Trim(),
            whatsApp.ResetTemplateLanguage,
            [Text(dispatch.ResetCode), Text(dispatch.ExpiresInMinutes.ToString(System.Globalization.CultureInfo.InvariantCulture))],
            "password reset",
            cancellationToken);
    }

    private async Task<CustomerOnboardingSendResult> SendTemplateAsync(
        string toDigits,
        string templateName,
        string language,
        object[] parameters,
        string purpose,
        CancellationToken cancellationToken)
    {
        var whatsApp = _options.WhatsApp;
        var version = whatsApp.GraphApiVersion.Trim();
        var phoneNumberId = whatsApp.PhoneNumberId.Trim();
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"https://graph.facebook.com/{version}/{phoneNumberId}/messages");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", whatsApp.AccessToken.Trim());
        var payload = new
        {
            messaging_product = "whatsapp",
            to = toDigits,
            type = "template",
            template = new
            {
                name = templateName,
                language = new { code = string.IsNullOrWhiteSpace(language) ? "en" : language.Trim() },
                components = new object[]
                {
                    new { type = "body", parameters }
                }
            }
        };
        request.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, cancellationToken);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return CustomerOnboardingSendResult.Failed("The WhatsApp service did not respond in time.");
        }
        catch (HttpRequestException)
        {
            return CustomerOnboardingSendResult.Failed("The WhatsApp service could not be reached.");
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning(
                    "WhatsApp {Purpose} was not accepted. Status code {StatusCode}.",
                    purpose,
                    (int)response.StatusCode);
                return CustomerOnboardingSendResult.Failed("The WhatsApp service did not accept the message.");
            }

            var providerId = await ReadMessageIdAsync(response, cancellationToken);
            return CustomerOnboardingSendResult.Succeeded(providerId);
        }
    }

    private static object Text(string value) => new { type = "text", text = value };

    private static async Task<string?> ReadMessageIdAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            if (!document.RootElement.TryGetProperty("messages", out var messages) ||
                messages.ValueKind != JsonValueKind.Array ||
                messages.GetArrayLength() == 0)
            {
                return null;
            }

            var id = messages[0].TryGetProperty("id", out var value) ? value.GetString() : null;
            return string.IsNullOrWhiteSpace(id) ? null : id.Trim();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool IsDigits(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Trim().All(char.IsDigit);

    private static bool IsTemplateName(string? value)
    {
        var name = value?.Trim() ?? string.Empty;
        return name.Length is >= 1 and <= 512 && name.All(character => char.IsLetterOrDigit(character) || character == '_');
    }
}
