#nullable enable
namespace NeoBanking.Infrastructure.Tandem;

/// <summary>
/// Connection to this installation's Tandem conversation. Each white-label deployment has its own
/// key and webhook, so these values live in that deployment's settings and are never shared.
/// </summary>
public sealed class TandemOptions
{
    public const string SectionName = "Tandem";

    public bool Enabled { get; init; }

    /// <summary>Tandem origin, for example https://tandem.example.com/.</summary>
    public Uri? BaseUrl { get; init; }

    /// <summary>Conversation API key (qcrm_mcp_live_…). Needs messages:send and requests:write.</summary>
    public string? ApiKey { get; init; }

    /// <summary>Signing secret of the conversation's outbound webhook (whsec_…).</summary>
    public string? WebhookSigningSecret { get; init; }

    /// <summary>Optional "service" label put on every ticket this installation opens.</summary>
    public string? Service { get; init; }

    public int TimeoutSeconds { get; init; } = 20;

    public int MaxAttempts { get; init; } = 12;

    /// <summary>True when tickets should be sent to Tandem.</summary>
    public bool CanSend => Enabled && BaseUrl is not null && IsSecret(ApiKey);

    /// <summary>True when Tandem webhooks can be verified and accepted.</summary>
    public bool CanReceive => CanSend && IsSecret(WebhookSigningSecret);

    private static bool IsSecret(string? value) =>
        !string.IsNullOrWhiteSpace(value) && !value.StartsWith("replace-with", StringComparison.OrdinalIgnoreCase);
}
