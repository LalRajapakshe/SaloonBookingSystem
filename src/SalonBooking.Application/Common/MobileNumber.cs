namespace SalonBooking.Application.Common;

/// <summary>
/// Normalizes a salon mobile number to the 10-digit local form already stored on customers.
/// International prefixes are removed only when a country calling code is configured.
/// </summary>
public static class MobileNumber
{
    public static bool TryNormalize(string? raw, string? countryCallingCode, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var compact = Digits(raw);
        var trimmed = raw.Trim();
        var international = trimmed.StartsWith('+') || compact.StartsWith("00", StringComparison.Ordinal);
        if (compact.StartsWith("00", StringComparison.Ordinal))
        {
            compact = compact[2..];
        }

        var country = Digits(countryCallingCode);
        if (international &&
            country.Length is >= 1 and <= 3 &&
            compact.StartsWith(country, StringComparison.Ordinal))
        {
            compact = compact[country.Length..];
        }

        if (compact.Length == 9)
        {
            compact = "0" + compact;
        }

        if (compact.Length == 11 && compact[0] == '0')
        {
            compact = compact[1..];
        }

        if (compact.Length != 10)
        {
            return false;
        }

        normalized = compact;
        return true;
    }

    public static string ToInternationalDigits(string normalizedLocal, string countryCallingCode)
    {
        var country = Digits(countryCallingCode);
        if (country.Length is < 1 or > 3)
        {
            throw new InvalidOperationException("A country calling code is required.");
        }

        var national = normalizedLocal.Length == 10 && normalizedLocal[0] == '0'
            ? normalizedLocal[1..]
            : normalizedLocal;
        return country + national;
    }

    public static string Digits(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        return new string(value.Where(char.IsDigit).ToArray());
    }
}
