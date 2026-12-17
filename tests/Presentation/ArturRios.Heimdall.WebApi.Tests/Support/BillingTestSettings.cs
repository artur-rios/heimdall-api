using ArturRios.Billing;
using ArturRios.Heimdall.Shared.Billing;
using ArturRios.Util.Test.Functional;

namespace ArturRios.Heimdall.WebApi.Tests.Support;

/// <summary>
///     The configuration a billing test's host takes: billing on with the provider <c>fake</c>, which
///     <see cref="BillingOptions" /> accepts only in the <c>local</c> and <c>Testing</c> environments. The host then
///     registers no provider, and the test adds <see cref="FakeBillingProvider" /> in <c>ConfigureServices</c>.
/// </summary>
public static class BillingTestSettings
{
    /// <summary>Billing on, with the provider the test supplies.</summary>
    public static Dictionary<string, string?> Enabled => new() { [BillingOptions.ProviderVariable] = BillingOptions.FakeProvider };

    /// <summary>
    ///     Turns billing on in a host's options. <see cref="WebApiHostOptions.Configuration" /> has no setter, so the
    ///     settings are copied into it.
    /// </summary>
    public static WebApiHostOptions Enable(this WebApiHostOptions options)
    {
        foreach (var setting in Enabled)
        {
            options.Configuration[setting.Key] = setting.Value;
        }

        return options;
    }
}
