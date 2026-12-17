using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using ArturRios.Heimdall.Command.Services;

namespace ArturRios.Heimdall.WebApi.Email;

/// <summary>
///     Reads Heimdall's senders from Hermes (<c>GET /api/senders</c>, FR-SR-16). Any failure answers
///     <see cref="HermesSendersState.Unavailable" />, so a scope's sender is never stored on a guess.
/// </summary>
public class HermesSenderList(HttpClient httpClient, EmailDeliveryOptions options, ILogger<HermesSenderList> logger)
    : IHermesSenderList
{
    private const string SendersPath = "/api/senders";

    public async Task<HermesSenders> ListAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"{options.HermesBaseUrl.TrimEnd('/')}{SendersPath}")
            {
                Headers = { Authorization = new AuthenticationHeaderValue("Bearer", options.HermesApiKey) }
            };

            using var response = await httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);

            if (response.StatusCode != HttpStatusCode.OK)
            {
                logger.LogWarning("Hermes did not list Heimdall's senders. Status: {Status}", (int)response.StatusCode);

                return Unavailable();
            }

            await using var content = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var document = await JsonDocument.ParseAsync(content, cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            var addresses = document.RootElement.GetProperty("data").EnumerateArray()
                .Select(sender => sender.GetProperty("address").GetString())
                .OfType<string>()
                .ToList();

            return new HermesSenders(HermesSendersState.Listed, addresses);
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException or KeyNotFoundException
                                              or InvalidOperationException or TaskCanceledException
                                          && !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("Could not list Heimdall's senders in Hermes: {Failure}", exception.GetType().Name);

            return Unavailable();
        }
    }

    private static HermesSenders Unavailable() => new(HermesSendersState.Unavailable, []);
}

/// <summary>Answers for a deployment without Hermes, where every email is logged (FR-SR-16).</summary>
public class UnconfiguredHermesSenderList : IHermesSenderList
{
    public Task<HermesSenders> ListAsync(CancellationToken cancellationToken) =>
        Task.FromResult(new HermesSenders(HermesSendersState.NotConfigured, []));
}
