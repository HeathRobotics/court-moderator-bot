using CourtModerator.Api.Auth;

namespace CourtModerator.Api.Tests;

public class PhoneNumbersTests
{
    [Theory]
    [InlineData("(603) 343-6597")]
    [InlineData("603-343-6597")]
    [InlineData("+1 603 343 6597")]
    [InlineData("16033436597")]
    public void ValidUsNumbersNormalizeToE164(string input) =>
        Assert.Equal("+16033436597", PhoneNumbers.NormalizeUs(input));

    [Theory]
    [InlineData("343-6597")]
    [InlineData("+44 20 7946 0000")]
    [InlineData("26033436597")]
    [InlineData("")]
    [InlineData(null)]
    public void InvalidNumbersReturnNull(string? input) =>
        Assert.Null(PhoneNumbers.NormalizeUs(input));
}
