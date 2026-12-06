using ArturRios.Heimdall.Billing.Paddle;
using ArturRios.Heimdall.WebApi.Tests.Billing.Paddle.Support;
using ArturRios.Util.Test.Attributes;

namespace ArturRios.Heimdall.WebApi.Tests.Billing.Paddle;

// Review focus 1: forged or replayed webhooks are refused.
public class PaddleSignatureTests
{
    private const string Body = "{\"event_id\":\"evt_01\"}";
    private static readonly DateTimeOffset s_now = new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);

    [UnitFact]
    public void GivenAValidSignature_WhenChecked_ThenValid()
    {
        var header = PaddleEvents.Sign(Body, PaddleEvents.Secret, s_now);

        Assert.True(PaddleSignature.IsValid(header, Body, PaddleEvents.Secret, s_now));
    }

    [UnitFact]
    public void GivenATamperedBody_WhenChecked_ThenInvalid()
    {
        var header = PaddleEvents.Sign(Body, PaddleEvents.Secret, s_now);

        Assert.False(PaddleSignature.IsValid(header, Body + " ", PaddleEvents.Secret, s_now));
    }

    [UnitFact]
    public void GivenAWrongSecret_WhenChecked_ThenInvalid()
    {
        var header = PaddleEvents.Sign(Body, "another_secret", s_now);

        Assert.False(PaddleSignature.IsValid(header, Body, PaddleEvents.Secret, s_now));
    }

    [UnitFact]
    public void GivenATimestampSixMinutesOld_WhenChecked_ThenInvalid()
    {
        var header = PaddleEvents.Sign(Body, PaddleEvents.Secret, s_now.AddMinutes(-6));

        Assert.False(PaddleSignature.IsValid(header, Body, PaddleEvents.Secret, s_now));
    }

    [UnitFact]
    public void GivenATimestampSixMinutesAhead_WhenChecked_ThenInvalid()
    {
        var header = PaddleEvents.Sign(Body, PaddleEvents.Secret, s_now.AddMinutes(6));

        Assert.False(PaddleSignature.IsValid(header, Body, PaddleEvents.Secret, s_now));
    }

    [UnitFact]
    public void GivenATimestampFourMinutesOffEitherWay_WhenChecked_ThenValid()
    {
        Assert.True(PaddleSignature.IsValid(
            PaddleEvents.Sign(Body, PaddleEvents.Secret, s_now.AddMinutes(-4)), Body, PaddleEvents.Secret, s_now));
        Assert.True(PaddleSignature.IsValid(
            PaddleEvents.Sign(Body, PaddleEvents.Secret, s_now.AddMinutes(4)), Body, PaddleEvents.Secret, s_now));
    }

    [UnitFact]
    public void GivenTwoH1sOneValid_WhenChecked_ThenValid()
    {
        var valid = PaddleEvents.Sign(Body, PaddleEvents.Secret, s_now);
        var stale = PaddleEvents.Sign(Body, "rotated_out", s_now)[(valid.IndexOf(";h1=", StringComparison.Ordinal) + 1)..];

        Assert.True(PaddleSignature.IsValid($"{valid};{stale}", Body, PaddleEvents.Secret, s_now));
        Assert.True(PaddleSignature.IsValid(
            $"ts={s_now.ToUnixTimeSeconds()};{stale};{valid[(valid.IndexOf(';') + 1)..]}", Body, PaddleEvents.Secret, s_now));
    }

    [UnitTheory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("ts=1788000000")]
    [InlineData("h1=abcd")]
    [InlineData("ts=notanumber;h1=abcd")]
    [InlineData("ts=1788000000;h1=abc")]
    [InlineData("ts=1788000000;h1=zz")]
    [InlineData("garbage")]
    [InlineData(";;;")]
    public void GivenNoHeaderOrNoH1_WhenChecked_ThenInvalid(string? header)
    {
        Assert.False(PaddleSignature.IsValid(header, Body, PaddleEvents.Secret, s_now));
    }
}
