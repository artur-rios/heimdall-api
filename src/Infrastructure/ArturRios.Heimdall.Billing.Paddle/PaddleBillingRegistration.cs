using ArturRios.Heimdall.Shared.Billing;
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
        var options = PaddleOptions.From(read);
        services.AddSingleton(options);

        services.AddHttpClient<PaddleClient>(client =>
        {
            client.BaseAddress = new Uri(options.Environment == PaddleEnvironments.Production
                ? "https://api.paddle.com"
                : "https://sandbox-api.paddle.com");
            client.Timeout = PaddleClient.Timeout;
        })
            // The factory's own logging writes each request's full address, customer and subscription ids included;
            // PaddleClient logs a templated path instead.
            .RemoveAllLoggers();

        // Transient: the client it holds is the factory's, whose handlers are recycled.
        services.AddTransient<IBillingProvider, PaddleBillingProvider>();

        return services;
    }
}
