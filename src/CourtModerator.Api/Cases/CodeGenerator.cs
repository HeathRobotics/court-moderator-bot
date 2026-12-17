using System.Security.Cryptography;

namespace CourtModerator.Api.Cases;

public static class CodeGenerator
{
    private const string InvitationAlphabet = "ABCDEFGHJKMNPQRSTUVWXYZ23456789";

    /// <summary>"INV-" plus 6 characters from an alphabet without look-alikes.</summary>
    public static string Invitation() =>
        "INV-" + string.Create(6, 0, (span, _) =>
        {
            for (var i = 0; i < span.Length; i++)
                span[i] = InvitationAlphabet[RandomNumberGenerator.GetInt32(InvitationAlphabet.Length)];
        });

    /// <summary>Six digits, leading zeros allowed.</summary>
    public static string Join() => RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");

    /// <summary>"1000".."9999".</summary>
    public static string ShortId() => RandomNumberGenerator.GetInt32(1000, 10000).ToString();
}
