using ArturRios.Billing;
using ArturRios.Billing.Moneta.Provider;
using ArturRios.Billing.Moneta.Registration;
using ArturRios.Heimdall.Command.Auditing;
using ArturRios.Heimdall.Command.Handlers;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Output;
using ArturRios.Heimdall.Domain.Entities;
using ArturRios.Heimdall.Shared.Billing;
using ArturRios.Heimdall.WebApi.Billing;

namespace ArturRios.Heimdall.WebApi.Registration;

public static class BillingRegistrationExtensions
{
    /// <summary>
    ///     Registers billing: the neutral settings, and the payment provider <c>HEIMDALL_BILLING_PROVIDER</c> chooses.
    ///     This is the one place that knows the providers there are; changing provider means a line here.
    /// </summary>
    /// <remarks>
    ///     Read from <paramref name="configuration" />, not the process environment, so a test host's configuration
    ///     reaches it. Makes no network call: a provider that is chosen but misconfigured fails the start-up, a missing
    ///     one leaves billing off, and the test provider <c>fake</c> registers nothing for the test to supply.
    /// </remarks>
    public static IServiceCollection AddBilling(
        this IServiceCollection services, IConfiguration configuration, IHostEnvironment environment)
    {
        Func<string, string?> read = key => configuration[key];
        var options = BillingOptions.From(read, environment.EnvironmentName, [MonetaBillingProvider.ProviderName]);

        services.AddSingleton(options);
        services.AddSingleton<IPlanPrices, CachedPlanPrices>();

        // FR-BI-20: the customer billing pass is scheduled whether billing is on or off; off, each run does nothing
        // (ruling J), since the customer can't pay.
        services
            .AddAuditedCommandHandler<RunCustomerBillingCommand, RunCustomerBillingCommandOutput,
                RunCustomerBillingCommandHandler>();
        services.AddHostedService<CustomerBillingService>();

        if (options.Provider == MonetaBillingProvider.ProviderName)
        {
            RequireCheckoutAddresses(read, MonetaBillingProvider.ProviderName);

            // FR-BI-19: the provider reads its own HEIMDALL_<PROVIDER>_* settings; its prices cover every plan sold.
            services.AddMonetaBilling(read, "HEIMDALL",
                new MonetaRegistrationOptions { PlanCodes = [.. Plan.SeededIds.Keys] });
        }
        else if (!options.Enabled)
        {
            services.AddSingleton<IBillingProvider, NullBillingProvider>();
        }

        return services;
    }

    /// <summary>
    ///     The provider's package takes the checkout's success and cancel addresses as optional, since an embedded
    ///     checkout needs neither; Heimdall opens only the hosted one, which the provider refuses without both. So a
    ///     start-up without one fails naming it (FR-BI-19), rather than starting with every checkout refused.
    /// </summary>
    private static void RequireCheckoutAddresses(Func<string, string?> read, string provider)
    {
        var prefix = $"HEIMDALL_{provider.ToUpperInvariant()}_";
        string[] missing =
        [
            .. new[] { $"{prefix}SUCCESS_URL", $"{prefix}CANCEL_URL" }
                .Where(name => string.IsNullOrWhiteSpace(read(name)))
        ];

        if (missing.Length > 0)
        {
            throw new InvalidOperationException(
                $"Billing through {provider} needs {string.Join(" and ", missing)}: its hosted checkout sends the customer there.");
        }
    }
}
