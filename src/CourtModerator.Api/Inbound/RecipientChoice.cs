using System.Text.RegularExpressions;

namespace CourtModerator.Api.Inbound;

/// <summary>One case a user could be texting about, as shown when choosing a recipient.</summary>
public sealed record CaseOption(Guid CaseId, string ShortId, string OtherName);

/// <summary>A recipient chosen by a prefix on the message. <c>RoutedBy</c> is "case-id" or "name".</summary>
public sealed record PrefixMatch(CaseOption Option, string Remainder, string RoutedBy);

/// <summary>Pure parsing for "who is this text for?" when a user has several active cases.</summary>
public static class RecipientChoice
{
    private static readonly Regex CaseIdPrefix = new(@"^#(?<id>\d{4})(?=\s|$)", RegexOptions.Compiled);
    private static readonly Regex NamePrefix = new(@"^(?<name>[^:\n]{1,40}):", RegexOptions.Compiled);
    private static readonly Regex Whitespace = new(@"\s+", RegexOptions.Compiled);
    private static readonly Regex NumberedAnswer = new(@"^(?<n>\d+)\)?(?:\s+(?<name>.+))?$", RegexOptions.Compiled);

    /// <summary>Stable order used for both the question and the answer: by name, then short ID.</summary>
    public static IReadOnlyList<CaseOption> Order(IEnumerable<CaseOption> options) =>
        options
            .OrderBy(o => o.OtherName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(o => o.ShortId, StringComparer.Ordinal)
            .ToList();

    public static PrefixMatch? ParsePrefix(string body, IReadOnlyList<CaseOption> options)
    {
        var text = body.TrimStart();

        var idMatch = CaseIdPrefix.Match(text);
        if (idMatch.Success)
        {
            var option = options.FirstOrDefault(o => o.ShortId == idMatch.Groups["id"].Value);
            return option is null
                ? null
                : new PrefixMatch(option, text[idMatch.Length..].Trim(), "case-id");
        }

        var nameMatch = NamePrefix.Match(text);
        if (!nameMatch.Success) return null;

        var name = nameMatch.Groups["name"].Value.Trim();
        var named = options.Where(o => string.Equals(o.OtherName, name, StringComparison.OrdinalIgnoreCase)).ToList();
        return named.Count == 1
            ? new PrefixMatch(named[0], text[nameMatch.Length..].Trim(), "name")
            : null;
    }

    public static CaseOption? MatchAnswer(string reply, IReadOnlyList<CaseOption> ordered)
    {
        var normalized = Whitespace.Replace(reply.Trim(), " ").ToLowerInvariant();
        if (normalized.Length == 0) return null;

        var numbered = NumberedAnswer.Match(normalized);
        if (numbered.Success && int.TryParse(numbered.Groups["n"].Value, out var n) && n >= 1 && n <= ordered.Count)
        {
            var option = ordered[n - 1];
            var name = numbered.Groups["name"];
            return !name.Success || name.Value == option.OtherName.ToLowerInvariant() ? option : null;
        }

        var byName = ordered.Where(o => o.OtherName.ToLowerInvariant() == normalized).ToList();
        return byName.Count == 1 ? byName[0] : null;
    }
}
