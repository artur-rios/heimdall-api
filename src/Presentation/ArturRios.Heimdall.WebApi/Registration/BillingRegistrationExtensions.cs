using ArturRios.Heimdall.Billing.Paddle;
using ArturRios.Heimdall.Command.Auditing;
using ArturRios.Heimdall.Command.Handlers;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Output;
using ArturRios.Heimdall.Shared.Billing;
using ArturRios.Heimdall.WebApi.Billing;
using Serilog;

namespace ArturRios.Heimdall.WebApi;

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
        var options = BillingOptions.From(read, environment.EnvironmentName, [PaddleBillingRegistration.ProviderName]);

        if (options.RejectedDeletionDays is not null)
        {
            Log.Warning(
                "Ignoring unusable {Variable}={Value}; using the default of {Default} days",
                BillingOptions.DeletionDaysVariable, options.RejectedDeletionDays, BillingOptions.DefaultDeletionDays);
        }

        services.AddSingleton(options);
        services.AddSingleton<IPlanPrices, CachedPlanPrices>();

        // FR-BI-20: the customer billing pass runs whether billing is on or off; off, it cancels nothing, and an
        // account whose grace ends with a subscription still held stays PastDue (FR-BI-21).
        services
            .AddAuditedCommandHandler<RunCustomerBillingCommand, RunCustomerBillingCommandOutput,
                RunCustomerBillingCommandHandler>();
        services.AddHostedService<CustomerBillingService>();

        if (options.Provider == PaddleBillingRegistration.ProviderName)
        {
            services.AddPaddleBilling(read);
        }
        else if (!options.Enabled)
        {
            services.AddSingleton<IBillingProvider, NullBillingProvider>();
        }

        return services;
    }
}
