namespace CourtModerator.Api.Auth;

public static class PhoneNumbers
{
    /// <summary>
    /// Normalizes web input to E.164 for a US number: strips non-digits; 10 digits become
    /// +1 + digits; 11 digits starting with 1 become + digits. Anything else is null (invalid).
    /// </summary>
    public static string? NormalizeUs(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return null;
        var digits = new string(input.Where(char.IsAsciiDigit).ToArray());
        return digits.Length switch
        {
            10 => "+1" + digits,
            11 when digits[0] == '1' => "+" + digits,
            _ => null,
        };
    }
}
