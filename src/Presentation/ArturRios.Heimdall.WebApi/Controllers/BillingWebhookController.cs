using System.Text;
using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Output;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Heimdall.WebApi.Registration;
using ArturRios.Mediator.Command;
using ArturRios.Output;
using ArturRios.Util.WebApi.AspNetCore;
using ArturRios.Util.WebApi.Security.Attributes;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace ArturRios.Heimdall.WebApi.Controllers;

/// <summary>The payment provider's events (UC-79, FR-BI-17).</summary>
[Route("api/billing")]
public class BillingWebhookController(CommandMediator commandMediator) : Controller
{
    /// <summary>The largest body read: a provider's subscription event is a few kilobytes.</summary>
    private const int MaxBodyBytes = 65_536;

    private static readonly UTF8Encoding s_utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);

    /// <summary>
    ///     Receives one event of the payment provider <c>{provider}</c> names, the configured provider's name.
    ///     Anonymous: the provider authenticates its own request, so the raw body and the headers are handed to it
    ///     unread, never bound from JSON. 200 for every authentic event, applied or not; 401 when the signature is
    ///     refused and 400 when the body is not an event, recording nothing; 404 for a provider other than the
    ///     configured one; 503 when billing is off. A body over 64 KB is refused by the server. Limited to 300 requests a
    ///     minute per address (429 beyond), far above a provider's own rate; a provider turned away retries later.
    /// </summary>
    [HttpPost("{provider}/webhook")]
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitingConfiguration.BillingWebhookRateLimitPolicy)]
    [RequestSizeLimit(MaxBodyBytes)]
    public async Task<ActionResult<DataOutput<ReceiveBillingEventCommandOutput?>>> Receive(string provider)
    {
        string body;

        using (var reader = new StreamReader(Request.Body, s_utf8, detectEncodingFromByteOrderMarks: false))
        {
            body = await reader.ReadToEndAsync(HttpContext.RequestAborted);
        }

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (name, values) in Request.Headers)
        {
            headers[name] = string.Join(",", values.ToArray());
        }

        var command = new ReceiveBillingEventCommand { Provider = provider, Headers = headers, Body = body };
        var result = await commandMediator
            .ExecuteCommandAsync<ReceiveBillingEventCommand, ReceiveBillingEventCommandOutput>(command);

        return result.ToActionResult(statusMap: BillingMessageMap.StatusCodes);
    }
}
