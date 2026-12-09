using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using NeoBanking.Api.Support.Tandem;
using NeoBanking.Infrastructure.Tandem;

namespace NeoBanking.Api.Controllers;

/// <summary>Receives this installation's Tandem conversation webhook: support replies and ticket status.</summary>
[AllowAnonymous]
[Route("api/v1/webhooks/tandem")]
public sealed class TandemWebhookController(
    TandemWebhookProcessor processor, IOptions<TandemOptions> options, ILogger<TandemWebhookController> logger) : ApiControllerBase
{
    [HttpPost]
    [RequestSizeLimit(1_048_576)]
    public async Task<IActionResult> Receive(CancellationToken cancellationToken)
    {
        if (!options.Value.CanReceive) return NotFound();

        using var reader = new StreamReader(Request.Body, Encoding.UTF8);
        var rawBody = await reader.ReadToEndAsync(cancellationToken);
        // The signature covers the exact bytes sent, so it is checked before anything is parsed.
        if (!TandemWebhookSignature.IsValid(
                rawBody, Request.Headers["X-Tandem-Signature-256"].FirstOrDefault(), options.Value.WebhookSigningSecret, DateTimeOffset.UtcNow))
            return Unauthorized(new { code = "webhooks.tandem.invalid_signature", message = "The Tandem webhook signature is invalid." });

        JsonDocument document;
        try { document = JsonDocument.Parse(rawBody); }
        catch (JsonException) { return BadRequest(new { code = "webhooks.tandem.invalid_json", message = "The webhook body is not JSON." }); }
        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return BadRequest(new { code = "webhooks.tandem.invalid_json", message = "The webhook body is not an object." });
            var eventName = String(root, "event") ?? Request.Headers["X-Tandem-Event"].FirstOrDefault();
            // The delivery id stays the same across Tandem's retries, which is what makes repeats harmless.
            var deliveryId = String(root, "id") ?? Request.Headers["X-Tandem-Delivery"].FirstOrDefault();
            if (string.IsNullOrWhiteSpace(eventName) || string.IsNullOrWhiteSpace(deliveryId) || deliveryId.Length > 150)
                return BadRequest(new { code = "webhooks.tandem.invalid_event", message = "The webhook has no event name or delivery id." });
            var occurredAt = root.TryGetProperty("occurredAt", out var occurred) && occurred.TryGetDateTimeOffset(out var at) ? at : DateTimeOffset.UtcNow;
            var data = root.TryGetProperty("data", out var payload) ? payload : default;

            // A failure here answers 500 and Tandem delivers again later.
            var outcome = await processor.HandleAsync(eventName, deliveryId, occurredAt, data, cancellationToken);
            logger.LogInformation("Tandem webhook {Event} {DeliveryId}: {Outcome}", eventName, deliveryId, outcome);
            return Ok(new { received = true, outcome });
        }
    }

    private static string? String(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
