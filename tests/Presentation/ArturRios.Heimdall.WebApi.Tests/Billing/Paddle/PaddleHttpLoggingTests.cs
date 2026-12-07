using System.Collections.Concurrent;
using ArturRios.Heimdall.Billing.Paddle;
using ArturRios.Heimdall.WebApi.Tests.Billing.Paddle.Support;
using ArturRios.Util.Test.Attributes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace ArturRios.Heimdall.WebApi.Tests.Billing.Paddle;

// IHttpClientFactory logs every request's full address at Information by default. Paddle's addresses carry customer
// and subscription ids, which identify a paying person, so the client Paddle's registration builds logs none of its
// own: PaddleClient logs a templated path on failure only. The registration is built as the host builds it, with a
// stub handler in place of the network.
public class PaddleHttpLoggingTests
{
    private const string PortalResponse =
        "{\"data\":{\"urls\":{\"general\":{\"overview\":\"https://customer-portal.paddle.com/cpl_01\"}}}}";

    private sealed class CapturingProvider : ILoggerProvider
    {
        public ConcurrentQueue<string> Messages { get; } = new();

        public ILogger CreateLogger(string categoryName) => new Logger(categoryName, Messages);

        public void Dispose()
        {
        }

        private sealed class Logger(string category, ConcurrentQueue<string> messages) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter) =>
                messages.Enqueue($"{category}: {formatter(state, exception)}");
        }
    }

    [UnitFact]
    public async Task GivenPaddlesRegistration_WhenAPortalSessionIsOpened_ThenNoLogCarriesTheIdsOrTheAddress()
    {
        // Given Paddle's registration, logging everything, over a stub instead of the network
        var capture = new CapturingProvider();
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.SetMinimumLevel(LogLevel.Trace).AddProvider(capture));
        services.AddPaddleBilling(key => key switch
        {
            PaddleOptions.EnvironmentVariable => "sandbox",
            PaddleOptions.ApiKeyVariable => PaddleStub.ApiKey,
            PaddleOptions.WebhookSecretVariable => PaddleEvents.Secret,
            PaddleOptions.CheckoutUrlVariable => "https://checkout.example.com/checkout",
            PaddleOptions.PriceIdsVariable =>
                "starter:pri_01m93kr2f9hezakmfxhg8d805s:pri_01m93kr2pqdtxcs64knwfqqjgb,"
                + "growth:pri_01m93kr35fyn7ernhgrqr2fm5n:pri_01m93kr3c64ffsbq77j3h2vcyq,"
                + "scale:pri_01m93kr3tq0z39y4nabk80b7dv:pri_01m93kr41az3cchezhrbberwwq",
            _ => null
        });
        var stub = new PaddleStub(response: PortalResponse);
        services.AddHttpClient<PaddleClient>().ConfigurePrimaryHttpMessageHandler(() => stub);
        await using var provider = services.BuildServiceProvider();

        // When
        var result = await provider.GetRequiredService<PaddleClient>()
            .CreatePortalSessionAsync("ctm_01secret", "sub_01secret", CancellationToken.None);

        // Then — the call went through the stub, and nothing logged its address or ids
        Assert.Equal(1, stub.Calls);
        Assert.NotNull(result.Value);
        Assert.All(capture.Messages, message =>
        {
            Assert.DoesNotContain("ctm_01secret", message);
            Assert.DoesNotContain("sub_01secret", message);
            Assert.DoesNotContain("sandbox-api.paddle.com", message);
        });
    }
}
