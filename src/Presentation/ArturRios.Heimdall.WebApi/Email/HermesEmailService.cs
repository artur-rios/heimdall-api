using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using ArturRios.Heimdall.Domain.Email;
using ArturRios.Output;

namespace ArturRios.Heimdall.WebApi.Email;

/// <summary>
///     Delivers Heimdall's email through Hermes, the internal email service, at its address on the edge network.
///     Hermes holds the Mailgun credentials and the senders: this sends the key, the recipient, the subject, the body
///     and, for a scope that chose one, the sender's address and name (FR-SR-17).
/// </summary>
/// <remarks>
///     Keeps the contract of <see cref="ArturRios.Messaging.Email.MailgunEmailService" /> that every sender was written
///     against: a refusal is reported in the returned <see cref="ProcessOutput" />, and failing to reach Hermes is
///     thrown. One attempt, as Hermes does not want retries, except that a sender Hermes refuses is dropped and the
///     message sent once more from Heimdall's own. The error names the status only, so nothing from the message can
///     reach a log.
/// </remarks>
public class HermesEmailService(HttpClient httpClient, EmailDeliveryOptions options, ILogger<HermesEmailService> logger)
    : IScopeEmailService
{
    private const string EmailsPath = "/api/emails";

    /// <summary>Hermes' answer to a sender its client may not use (Hermes FR-SN-02).</summary>
    public const string SenderRefused = "This client may not send from this address.";

    /// <summary>
    ///     Hermes' answer to a body it can't read — a Hermes before 1.2.0 answers it to the sender fields it does
    ///     not know.
    /// </summary>
    public const string InvalidBody = "The request body is not a valid send request.";

    public Task<ProcessOutput> SendEmailAsync(string to, string subject, string body) =>
        SendEmailAsync(to, subject, body, null, CancellationToken.None);

    public Task<ProcessOutput> SendEmailAsync(string to, string subject, string body, CancellationToken cancellationToken) =>
        SendEmailAsync(to, subject, body, null, cancellationToken);

    public async Task<ProcessOutput> SendEmailAsync(string to, string subject, string body, EmailSender? sender,
        CancellationToken cancellationToken = default)
    {
        var (status, refusedSender) = await PostAsync(to, subject, body, sender, cancellationToken).ConfigureAwait(false);

        // FR-SR-17: a sender Hermes refuses — no longer listed, or a Hermes before 1.2.0 that knows neither field —
        // costs the scope its sender for this email, never the email itself.
        if (refusedSender && sender is { } refused && (refused.Address ?? refused.Name) is not null)
        {
            (status, _) = await PostAsync(to, subject, body, null, cancellationToken).ConfigureAwait(false);
            logger.LogWarning(
                "Hermes refused the sender of scope {ScopeId}'s email; sent again from the default sender: {Status}",
                refused.ScopeId, (int)status);
        }

        var output = new ProcessOutput();

        if (status != HttpStatusCode.Accepted)
        {
            output.AddError($"Hermes did not accept the message. Status: {(int)status}");
        }

        return output;
    }

    private async Task<(HttpStatusCode Status, bool RefusedSender)> PostAsync(string to, string subject, string body,
        EmailSender? sender, CancellationToken cancellationToken)
    {
        var message = new Dictionary<string, string> { ["to"] = to, ["subject"] = subject, ["body"] = body };

        if (sender?.Address is { } address)
        {
            message["sender"] = address;
        }

        if (sender?.Name is { } name)
        {
            message["senderName"] = name;
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, $"{options.HermesBaseUrl.TrimEnd('/')}{EmailsPath}")
        {
            Headers = { Authorization = new AuthenticationHeaderValue("Bearer", options.HermesApiKey) },
            Content = JsonContent.Create(message)
        };

        using var response = await httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);

        var refusedSender = response.StatusCode == HttpStatusCode.BadRequest && sender is not null &&
                            await NamesRefusedSenderAsync(response, cancellationToken).ConfigureAwait(false);

        return (response.StatusCode, refusedSender);
    }

    private static async Task<bool> NamesRefusedSenderAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken)
                .ConfigureAwait(false));

            return document.RootElement.TryGetProperty("errors", out var errors) &&
                   errors.ValueKind == JsonValueKind.Array &&
                   errors.EnumerateArray().Any(error => error.GetString() is SenderRefused or InvalidBody);
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
