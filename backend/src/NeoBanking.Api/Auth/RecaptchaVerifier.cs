using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.Extensions.Options;
using System.Text.Json;

namespace NeoBanking.Api.Auth;

/// <summary>
/// Settings for the Google reCAPTCHA v3 check on the sign-up email-code request
/// (configuration section "Recaptcha"): Recaptcha:SiteKey, Recaptcha:SecretKey,
/// Recaptcha:Enabled (default true), Recaptcha:MinimumScore (default 0.5, clamped 0..1),
/// Recaptcha:VerifyUrl and Recaptcha:TimeoutSeconds (default 5).
/// With no keys the check is off and sign-up behaves as before.
/// </summary>
public sealed class RecaptchaOptions
{
    public const string SectionName = "Recaptcha";

    /// <summary>Public key; handed to browsers through the mobile config.</summary>
    public string? SiteKey { get; set; }
    public string? SecretKey { get; set; }
    public bool Enabled { get; set; } = true;
    public double MinimumScore { get; set; } = 0.5;
    public string VerifyUrl { get; set; } = "https://www.google.com/recaptcha/api/siteverify";
    public int TimeoutSeconds { get; set; } = 5;

    public bool IsConfigured => Enabled && !string.IsNullOrWhiteSpace(SiteKey) && !string.IsNullOrWhiteSpace(SecretKey);

    public double EffectiveMinimumScore => double.IsNaN(MinimumScore) ? 0.5 : Math.Clamp(MinimumScore, 0, 1);
}

public enum RecaptchaOutcome
{
    NotConfigured,
    Passed,
    /// <summary>Missing token, or Google said no (failure, low score, wrong action or hostname).</summary>
    Refused,
    /// <summary>Google could not be asked or answered unreadably; the caller lets the request through.</summary>
    Unavailable
}

public readonly record struct RecaptchaResult(RecaptchaOutcome Outcome, string? Reason = null);

public interface IRecaptchaVerifier
{
    /// <summary>True only when enabled with both keys present.</summary>
    bool IsConfigured { get; }

    /// <summary>The public site key, or null unless verification is configured.</summary>
    string? SiteKey { get; }

    Task<RecaptchaResult> VerifyAsync(string? token, string? remoteIp, CancellationToken cancellationToken);
}

/// <summary>Checks a reCAPTCHA v3 token with Google's siteverify endpoint.</summary>
public sealed class RecaptchaVerifier(
    HttpClient client,
    IOptions<RecaptchaOptions> options,
    ILogger<RecaptchaVerifier> logger,
    IOptions<CorsOptions>? cors = null) : IRecaptchaVerifier
{
    public const string ExpectedAction = "signup";

    public bool IsConfigured => options.Value.IsConfigured;

    public string? SiteKey => IsConfigured ? options.Value.SiteKey!.Trim() : null;

    public async Task<RecaptchaResult> VerifyAsync(string? token, string? remoteIp, CancellationToken cancellationToken)
    {
        var settings = options.Value;
        if (!settings.IsConfigured) return new(RecaptchaOutcome.NotConfigured);
        if (string.IsNullOrWhiteSpace(token))
            return Refuse("no token was sent", null, null, null, null);

        var form = new List<KeyValuePair<string, string>>
        {
            new("secret", settings.SecretKey!.Trim()),
            new("response", token)
        };
        if (!string.IsNullOrWhiteSpace(remoteIp)) form.Add(new("remoteip", remoteIp));

        string body;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, settings.TimeoutSeconds)));
            using var response = await client.PostAsync(settings.VerifyUrl, new FormUrlEncodedContent(form), timeout.Token);
            if (!response.IsSuccessStatusCode) return Unavailable($"Google answered HTTP {(int)response.StatusCode}");
            body = await response.Content.ReadAsStringAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or InvalidOperationException)
        {
            return Unavailable(ex.GetType().Name);
        }

        bool success;
        double? score;
        string? action, hostname;
        var errorCodes = "";
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return Unavailable("unexpected response body");
            success = root.TryGetProperty("success", out var s) && s.ValueKind == JsonValueKind.True;
            score = root.TryGetProperty("score", out var sc) && sc.ValueKind == JsonValueKind.Number ? sc.GetDouble() : null;
            action = root.TryGetProperty("action", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString() : null;
            hostname = root.TryGetProperty("hostname", out var h) && h.ValueKind == JsonValueKind.String ? h.GetString() : null;
            if (root.TryGetProperty("error-codes", out var codes) && codes.ValueKind == JsonValueKind.Array)
                errorCodes = string.Join(",", codes.EnumerateArray().Where(c => c.ValueKind == JsonValueKind.String).Select(c => c.GetString()));
        }
        catch (JsonException)
        {
            return Unavailable("unparseable response body");
        }

        // A wrong or missing secret is our own misconfiguration, not a bad visitor: Google then rejects
        // every token. Refusing would stop all browser sign-ups, so this fails open and says so loudly.
        if (!success && (errorCodes.Contains("invalid-input-secret", StringComparison.OrdinalIgnoreCase) ||
                         errorCodes.Contains("missing-input-secret", StringComparison.OrdinalIgnoreCase)))
        {
            logger.LogError("reCAPTCHA secret key is rejected by Google ({ErrorCodes}); sign-up requests are not being verified.", errorCodes);
            return new(RecaptchaOutcome.Unavailable, "secret key rejected");
        }
        if (!success) return Refuse("Google rejected the token", score, action, hostname, errorCodes);
        if (!string.Equals(action, ExpectedAction, StringComparison.OrdinalIgnoreCase))
            return Refuse("wrong action", score, action, hostname, errorCodes);
        if ((score ?? 0) < settings.EffectiveMinimumScore)
            return Refuse("score below the minimum", score, action, hostname, errorCodes);

        // The token must have been issued on one of our own web apps, not on another
        // site that happens to share the site key. No policy means nothing to compare to.
        var policy = cors?.Value.GetPolicy(RequireAppOriginAttribute.CorsPolicyName);
        if (policy is not null && (string.IsNullOrWhiteSpace(hostname) || !policy.IsOriginAllowed("https://" + hostname)))
            return Refuse("hostname is not an allowed app origin", score, action, hostname, errorCodes);

        return new(RecaptchaOutcome.Passed);
    }

    private RecaptchaResult Refuse(string reason, double? score, string? action, string? hostname, string? errorCodes)
    {
        // Never log the token or the secret.
        logger.LogInformation(
            "reCAPTCHA refused sign-up request: {Reason} (score {Score}, action {Action}, hostname {Hostname}, error-codes {ErrorCodes}).",
            reason, score, action, hostname, errorCodes);
        return new(RecaptchaOutcome.Refused, reason);
    }

    private RecaptchaResult Unavailable(string detail)
    {
        // Fail open: an outage at Google must not stop real customers registering. The
        // sign-up rate limit and the emailed code still apply.
        logger.LogWarning("reCAPTCHA verification unavailable; request allowed ({Detail}).", detail);
        return new(RecaptchaOutcome.Unavailable, detail);
    }
}
