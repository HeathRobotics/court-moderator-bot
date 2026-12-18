using CourtModerator.Api.Facts;

namespace CourtModerator.Api.Tests;

public sealed class RecurrenceTests
{
    [Theory]
    [InlineData("weekly:Tue,Thu")]
    [InlineData("weekly:Sun")]
    [InlineData("monthly")]
    [InlineData("monthly:1")]
    [InlineData("monthly:1,15")]
    [InlineData("monthly:31")]
    [InlineData("monthly:last")]
    [InlineData("monthly:15,last")]
    public void ValidPatterns(string pattern) => Assert.True(Recurrence.IsValid(pattern));

    [Theory]
    [InlineData("weekly")]
    [InlineData("weekly:Tuesday")]
    [InlineData("monthly:0")]
    [InlineData("monthly:32")]
    [InlineData("monthly:")]
    [InlineData("monthly:1,")]
    [InlineData("monthly:first")]
    [InlineData("monthly:01")]
    [InlineData("yearly:Jan")]
    [InlineData("every month")]
    public void InvalidPatterns(string pattern) => Assert.False(Recurrence.IsValid(pattern));

    [Theory]
    [InlineData("monthly:1", "2027-02-01", true)]
    [InlineData("monthly:1", "2027-02-02", false)]
    [InlineData("monthly:1,15", "2027-02-15", true)]
    [InlineData("monthly:last", "2027-02-28", true)]
    [InlineData("monthly:last", "2028-02-29", true)]
    [InlineData("monthly:last", "2027-02-27", false)]
    [InlineData("monthly:31", "2027-04-30", true)]  // a day past the month's end falls on its last day
    [InlineData("monthly:31", "2027-03-31", true)]
    [InlineData("monthly:31", "2027-03-30", false)]
    [InlineData("monthly:30", "2027-02-28", true)]
    [InlineData("monthly", "2027-02-17", true)]     // ongoing each month, no set day
    [InlineData("weekly:Tue,Thu", "2026-12-17", true)]
    [InlineData("weekly:Tue,Thu", "2026-12-16", false)]
    [InlineData("unknown:1", "2026-12-16", false)]
    public void Occurs(string pattern, string date, bool expected) =>
        Assert.Equal(expected, Recurrence.Occurs(pattern, DateOnly.Parse(date)));
}
