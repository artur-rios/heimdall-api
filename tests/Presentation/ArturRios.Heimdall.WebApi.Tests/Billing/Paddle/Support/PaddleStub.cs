using System.Net;
using System.Text;
using ArturRios.Heimdall.Billing.Paddle;
using Microsoft.Extensions.Logging;

namespace ArturRios.Heimdall.WebApi.Tests.Billing.Paddle.Support;

/// <summary>A stub for Paddle's API: records the request it receives and answers what the test set. Reaches no network.</summary>
public sealed class PaddleStub(HttpStatusCode status = HttpStatusCode.OK, string response = "{}", bool hang = false)
    : HttpMessageHandler
{
    public const string ApiKey = "pdl_sdbx_apikey_placeholder";

    public int Calls { get; private set; }
    public HttpMethod? Method { get; private set; }
    public Uri? Uri { get; private set; }
    public string? Authorization { get; private set; }
    public string? Content { get; private set; }

    public static PaddleOptions Options { get; } = PaddleOptions.From(key => key switch
    {
        PaddleOptions.EnvironmentVariable => "sandbox",
        PaddleOptions.ApiKeyVariable => ApiKey,
        PaddleOptions.WebhookSecretVariable => PaddleEvents.Secret,
        PaddleOptions.CheckoutUrlVariable => "https://checkout.example.com/checkout",
        PaddleOptions.PriceIdsVariable =>
            "starter:pri_01m93kr2f9hezakmfxhg8d805s:pri_01m93kr2pqdtxcs64knwfqqjgb,"
            + "growth:pri_01m93kr35fyn7ernhgrqr2fm5n:pri_01m93kr3c64ffsbq77j3h2vcyq,"
            + "scale:pri_01m93kr3tq0z39y4nabk80b7dv:pri_01m93kr41az3cchezhrbberwwq",
        _ => null
    });

    public PaddleClient Client(ILogger<PaddleClient>? logger = null, TimeSpan? timeout = null) =>
        new(new HttpClient(this)
        {
            BaseAddress = new Uri("https://sandbox-api.paddle.com"),
            Timeout = timeout ?? TimeSpan.FromSeconds(15)
        }, Options, logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<PaddleClient>.Instance);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Calls++;
        Method = request.Method;
        Uri = request.RequestUri;
        Authorization = request.Headers.Authorization?.ToString();
        Content = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);

        if (hang)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }

        return new HttpResponseMessage(status) { Content = new StringContent(response, Encoding.UTF8, "application/json") };
    }
}
