using Microsoft.Extensions.DependencyInjection;

namespace ArturRios.Heimdall.Billing.Paddle;

/// <summary>Registers Paddle as the payment provider.</summary>
public static class PaddleBillingRegistration
{
    /// <summary>The name <c>HEIMDALL_BILLING_PROVIDER</c> takes for this provider, and its webhook route's segment.</summary>
    public const string ProviderName = "paddle";

    /// <summary>
    ///     Reads Paddle's settings, failing start-up when any is missing or wrong, and registers them. Makes no network
    ///     call.
    /// </summary>
    public static IServiceCollection AddPaddleBilling(this IServiceCollection services, Func<string, string?> read)
    {
        services.AddSingleton(PaddleOptions.From(read));

        return services;
    }
}
