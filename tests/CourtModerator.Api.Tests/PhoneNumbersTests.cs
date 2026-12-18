using CourtModerator.Api.Auth;

namespace CourtModerator.Api.Tests;

public class PhoneNumbersTests
{
    [Theory]
    [InlineData("(207) 555-0142")]
    [InlineData("207-555-0142")]
    [InlineData("+1 207 555 0142")]
    [InlineData("12075550142")]
    public void ValidUsNumbersNormalizeToE164(string input) =>
        Assert.Equal("+12075550142", PhoneNumbers.NormalizeUs(input));

    [Theory]
    [InlineData("555-0142")]
    [InlineData("+44 20 7946 0000")]
    [InlineData("22075550142")]
    [InlineData("")]
    [InlineData(null)]
    public void InvalidNumbersReturnNull(string? input) =>
        Assert.Null(PhoneNumbers.NormalizeUs(input));
}
