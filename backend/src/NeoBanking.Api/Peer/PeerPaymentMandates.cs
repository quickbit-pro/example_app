using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using NeoBanking.Application.Common;
using NeoBanking.Application.UseCases.Hoppa;

namespace NeoBanking.Api.Peer;

/// <summary>Prepare only the authorization needed for an already-confirmed peer payment.</summary>
internal sealed class PeerPaymentMandates(IProxyHoppaRequestUseCase proxy, ILogger logger)
{
    internal sealed record Authorization(string? CreatedId, ApplicationError? Error);

    public async Task<Authorization> PrepareAsync(string user, decimal amount, string currency, string reference,
        CancellationToken ct)
    {
        var list = await proxy.ExecuteAsync(new ProxyHoppaRequestCommand<object>
        {
            UpstreamPath = "/api/v2/payments/mandates",
            Query = new Dictionary<string, string?> { ["userId"] = user, ["currency"] = currency,
                ["status"] = "ACTIVE", ["pageNumber"] = "1", ["pageSize"] = "100" },
            FailureCode = "peer.mandate.lookup_failed", FailureMessage = "Could not check payment authorization. No payment was submitted."
        }, ct);
        if (!list.IsSuccess) return Failed("Could not check payment authorization. No payment was submitted.");
        var root = list.Value;
        var rows = Read(root, "mandates");
        if (rows.ValueKind != JsonValueKind.Array ||
            !int.TryParse(Text(root, "total"), out var total) || total != rows.GetArrayLength())
            return Failed("Could not verify payment authorization. No payment was submitted.");

        if (total > 0)
        {
            // The transfer API selects an active mandate itself. Every candidate must be
            // valid; creating another would not reliably override an insufficient old one.
            if (rows.EnumerateArray().Any(row => !Valid(row, user, currency, amount)))
                return Failed("An existing payment mandate is expired or below this amount. Update it in Payments, then try again.");
            return new(null, null);
        }

        var expiry = DateTimeOffset.UtcNow.AddMinutes(10);
        var created = await proxy.ExecuteAsync(new ProxyHoppaRequestCommand<object>
        {
            Method = HttpMethod.Post, UpstreamPath = "/api/v2/payments/mandates",
            Request = new { UserId = int.Parse(user, CultureInfo.InvariantCulture),
                MaxAmount = PeerTransferRules.FormatAmount(amount, currency), Currency = currency,
                Frequency = "ONE_TIME", EndDate = expiry.ToString("O", CultureInfo.InvariantCulture),
                Description = "Authorization for confirmed peer payment", ExternalReferenceId = reference },
            FailureCode = "peer.mandate.create_failed",
            FailureMessage = "Could not create payment authorization. No payment was submitted."
        }, ct);
        if (!created.IsSuccess) return Failed("Could not create payment authorization. No payment was submitted.");
        var id = Text(created.Value, "id");
        if (!int.TryParse(id, out var numericId) || numericId <= 0)
            return Failed("Could not verify payment authorization. No payment was submitted.");
        if (!Valid(created.Value, user, currency, amount) ||
            !string.Equals(Text(created.Value, "frequency"), "ONE_TIME", StringComparison.OrdinalIgnoreCase) ||
            !decimal.TryParse(Text(created.Value, "maxAmount"), NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var limit) ||
            limit != amount ||
            !DateTimeOffset.TryParse(Text(created.Value, "endDate"), CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out var end) || end > expiry.AddSeconds(1))
        {
            await ReleaseAsync(id);
            return Failed("Could not verify payment authorization. No payment was submitted.");
        }
        return new(id, null);
    }

    public async Task ReleaseAsync(string? id)
    {
        if (id is null) return;
        // A disconnected browser must not skip cleanup. Expiry bounds authorization if
        // the provider is unavailable; cleanup must never hide a completed payment.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            var result = await proxy.ExecuteAsync(new ProxyHoppaRequestCommand<object>
            {
                Method = HttpMethod.Put, UpstreamPath = $"/api/v2/payments/mandates/{id}/revoke",
                Request = new { Reason = "Confirmed peer payment attempt finished" },
                FailureCode = "peer.mandate.revoke_failed", FailureMessage = "Could not revoke temporary payment authorization."
            }, timeout.Token);
            if (!result.IsSuccess) logger.LogWarning("Temporary peer mandate {MandateId} cleanup failed; authorization has a short expiry.", id);
        }
        catch (Exception e) { logger.LogWarning("Temporary peer mandate {MandateId} cleanup failed ({Type}).", id, e.GetType().Name); }
    }

    private static bool Valid(JsonElement? row, string user, string currency, decimal amount) =>
        Text(row, "userId") == user &&
        string.Equals(Text(row, "currency"), currency, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(Text(row, "status"), "ACTIVE", StringComparison.OrdinalIgnoreCase) &&
        decimal.TryParse(Text(row, "maxAmount"), NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var limit) && limit >= amount &&
        DateValid(row, "startDate", start: true) && DateValid(row, "endDate", start: false);

    private static bool DateValid(JsonElement? row, string key, bool start)
    {
        var value = Text(row, key);
        if (string.IsNullOrEmpty(value)) return true;
        return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date) &&
            (start ? date <= DateTimeOffset.UtcNow : date > DateTimeOffset.UtcNow);
    }
    private static Authorization Failed(string message) => new(null, new ApplicationError("peer.mandate.required", message, 422));
    private static JsonElement Read(JsonElement? root, string key) => root is { ValueKind: JsonValueKind.Object }
        ? root.Value.EnumerateObject().FirstOrDefault(p => p.Name.Equals(key, StringComparison.OrdinalIgnoreCase)).Value : default;
    private static string Text(JsonElement? root, string key) => Read(root, key) is { ValueKind: JsonValueKind.String or JsonValueKind.Number } value ? value.ToString() : "";
}
