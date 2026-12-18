using System.Text.RegularExpressions;

namespace CourtModerator.Api.Facts;

/// <summary>
/// Repeating patterns on a <see cref="Domain.CaseFact"/>:
/// <list type="bullet">
/// <item><c>weekly:Tue,Thu</c>: the listed weekdays (Mon,Tue,Wed,Thu,Fri,Sat,Sun).</item>
/// <item><c>monthly:1,15</c>: the listed days of the month, 1–31 or <c>last</c>. A day past the end of a
/// short month falls on its last day (31 → Apr 30, Feb 28/29), as payment dates do.</item>
/// <item><c>monthly</c>: ongoing each month with no set day, e.g. "$600 a month". It applies on every day
/// of its From–To range.</item>
/// </list>
/// An unknown pattern never occurs.
/// </summary>
public static partial class Recurrence
{
    public static bool IsValid(string pattern) => Pattern().IsMatch(pattern);

    public static bool Occurs(string pattern, DateOnly date)
    {
        if (!IsValid(pattern))
            return false;
        if (pattern == "monthly")
            return true;

        var (kind, list) = (pattern[..pattern.IndexOf(':')], pattern[(pattern.IndexOf(':') + 1)..].Split(','));
        if (kind == "weekly")
            return list.Contains(date.DayOfWeek.ToString()[..3]);

        var lastDay = DateTime.DaysInMonth(date.Year, date.Month);
        foreach (var token in list)
        {
            var day = token == "last" ? lastDay : Math.Min(int.Parse(token), lastDay);
            if (date.Day == day)
                return true;
        }
        return false;
    }

    /// <summary>The longest gap between occurrences, in days: any range this long contains one.</summary>
    internal const int MaxScanDays = 62;

    private const string Weekday = "(Mon|Tue|Wed|Thu|Fri|Sat|Sun)";
    private const string MonthDay = "([1-9]|[12][0-9]|3[01]|last)";

    [GeneratedRegex($"^(weekly:{Weekday}(,{Weekday})*|monthly(:{MonthDay}(,{MonthDay})*)?)$")]
    private static partial Regex Pattern();
}
