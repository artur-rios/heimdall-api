using ArturRios.Heimdall.Shared.Billing;
using ArturRios.Util.Test.Attributes;

namespace ArturRios.Heimdall.WebApi.Tests;

// Unit tests for the provider-neutral billing settings (ruling 2): HEIMDALL_BILLING_PROVIDER and the grace period.
public class BillingOptionsTests
{
    private static Func<string, string?> Reader(params (string Name, string Value)[] values) =>
        key => values.Where(value => value.Name == key).Select(value => value.Value).FirstOrDefault();

    [UnitFact]
    public void GivenNoProvider_WhenRead_ThenBillingIsOff()
    {
        // When
        var options = BillingOptions.From(Reader(), "Production");

        // Then
        Assert.Null(options.Provider);
        Assert.False(options.Enabled);
    }

    [UnitFact]
    public void GivenAnUnknownProvider_WhenRead_ThenItThrows()
    {
        // When
        var exception = Assert.Throws<InvalidOperationException>(() =>
            BillingOptions.From(Reader((BillingOptions.ProviderVariable, "stripe")), "Production"));

        // Then
        Assert.Contains(BillingOptions.ProviderVariable, exception.Message);
    }

    [UnitTheory]
    [InlineData("Production")]
    [InlineData("Development")]
    [InlineData("Staging")]
    public void GivenFakeOutsideTests_WhenRead_ThenItThrows(string environment)
    {
        // Then
        Assert.Throws<InvalidOperationException>(() =>
            BillingOptions.From(Reader((BillingOptions.ProviderVariable, "fake")), environment));
    }

    [UnitTheory]
    [InlineData("local")]
    [InlineData("Testing")]
    public void GivenFakeInTests_WhenRead_ThenItIsEnabled(string environment)
    {
        // When
        var options = BillingOptions.From(Reader((BillingOptions.ProviderVariable, "fake")), environment);

        // Then
        Assert.Equal("fake", options.Provider);
        Assert.True(options.Enabled);
    }

    [UnitFact]
    public void GivenBillingOnOrOff_WhenTheConfiguredProvidersNameIsAsked_ThenItsNameOrNull()
    {
        // Given
        var on = new BillingOptions { Provider = BillingOptions.FakeProvider };
        var off = new BillingOptions();
        var provider = new Support.FakeBillingProvider { Name = "acme" };

        // When / Then — ids are held against the provider's own name; with billing off there is none
        Assert.Equal("acme", on.ConfiguredProviderName(provider));
        Assert.Null(off.ConfiguredProviderName(new NullBillingProvider()));
    }

    [UnitFact]
    public async Task GivenBillingOff_WhenCanceling_ThenUnavailable()
    {
        var result = await new NullBillingProvider().CancelSubscriptionAsync("sub_01", CancellationToken.None);

        Assert.Equal(BillingOutcomes.Unavailable, result.Outcome);
    }

    [UnitFact]
    public void GivenNoGraceDays_WhenRead_ThenFourteenDays()
    {
        // When
        var options = BillingOptions.From(Reader(), "Production");

        // Then
        Assert.Equal(TimeSpan.FromDays(14), options.GracePeriod);
    }

    [UnitTheory]
    [InlineData("0")]
    [InlineData("-3")]
    [InlineData("many")]
    public void GivenGraceDaysOfZeroOrText_WhenRead_ThenItThrows(string days)
    {
        // Then
        var exception = Assert.Throws<InvalidOperationException>(() =>
            BillingOptions.From(Reader((BillingOptions.GraceDaysVariable, days)), "Production"));
        Assert.Contains(BillingOptions.GraceDaysVariable, exception.Message);
    }

    [UnitFact]
    public void GivenGraceDays_WhenRead_ThenTheyAreUsed()
    {
        // When
        var options = BillingOptions.From(Reader((BillingOptions.GraceDaysVariable, "7")), "Production");

        // Then
        Assert.Equal(TimeSpan.FromDays(7), options.GracePeriod);
    }

    [UnitFact]
    public void GivenNoDeletionDays_WhenRead_ThenNinetyDays()
    {
        // When
        var options = BillingOptions.From(Reader(), "Production");

        // Then
        Assert.Equal(TimeSpan.FromDays(90), options.DeletionPeriod);
        Assert.Null(options.RejectedDeletionDays);
    }

    [UnitFact]
    public void GivenDeletionDays_WhenRead_ThenTheyAreUsed()
    {
        // When
        var options = BillingOptions.From(Reader((BillingOptions.DeletionDaysVariable, "30")), "Production");

        // Then
        Assert.Equal(TimeSpan.FromDays(30), options.DeletionPeriod);
        Assert.Null(options.RejectedDeletionDays);
    }

    [UnitTheory]
    [InlineData("0")]
    [InlineData("366")]
    [InlineData("-3")]
    [InlineData("many")]
    public void GivenDeletionDaysOutOfRange_WhenRead_ThenTheDefaultWithAWarning(string days)
    {
        // When
        var options = BillingOptions.From(Reader((BillingOptions.DeletionDaysVariable, days)), "Production");

        // Then — the rejected text is kept so the host can warn
        Assert.Equal(TimeSpan.FromDays(90), options.DeletionPeriod);
        Assert.Equal(days, options.RejectedDeletionDays);
    }
}
