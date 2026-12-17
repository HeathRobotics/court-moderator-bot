using CourtModerator.Api.Worker;

namespace CourtModerator.Api.Tests;

/// <summary>The short delivery receipt each sender gets for every message they send.</summary>
public sealed class DeliveryReceiptCopyTests
{
    [Fact]
    public void DeliveredReceiptNamesTheRecipient()
        => Assert.Equal("The message was delivered to Stephanie.", SmsCopy.Delivered("Stephanie"));

    [Theory]
    [InlineData(30034, "this number is still being registered with phone carriers. Please try again later.")]
    [InlineData(30032, "this number is still being registered with phone carriers. Please try again later.")]
    [InlineData(30003, "their phone is unreachable (it may be off or out of service). Please try again later.")]
    [InlineData(30004, "the message was blocked by their phone or carrier.")]
    [InlineData(30005, "their number is unknown or no longer in service.")]
    [InlineData(30006, "their number can't receive texts (it may be a landline).")]
    [InlineData(30007, "their carrier filtered it as spam.")]
    [InlineData(21610, "they have opted out of texts from this number.")]
    [InlineData(21211, "their number is not a valid mobile number.")]
    [InlineData(21614, "their number is not a valid mobile number.")]
    [InlineData(30008, "their carrier could not deliver it. Please try again later.")]
    [InlineData(null, "their carrier could not deliver it. Please try again later.")]
    public void NotDeliveredReceiptExplainsTheProblem(int? errorCode, string reason)
        => Assert.Equal($"Not delivered to Stephanie: {reason}", SmsCopy.NotDelivered("Stephanie", errorCode));

    [Fact]
    public void TemporaryProblemReceipt()
        => Assert.Equal(
            "Not delivered to Stephanie: a temporary problem on our end. Please try sending it again.",
            SmsCopy.NotDeliveredTemporary("Stephanie"));

    [Fact]
    public void ReceiptsFitInOneText()
    {
        const string longName = "Stephanie Alexandra Null";
        foreach (var code in new int?[] { 30034, 30003, 30004, 30005, 30006, 30007, 21610, 21211, null })
            Assert.True(SmsCopy.NotDelivered(longName, code).Length <= 160, $"{code} receipt is too long");
        Assert.True(SmsCopy.NotDeliveredTemporary(longName).Length <= 160);
    }
}
