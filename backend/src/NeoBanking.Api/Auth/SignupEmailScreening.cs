using System.Text.Json;
using Microsoft.Extensions.Options;
using NeoBanking.Application.Common;
using NeoBanking.Application.Interfaces;
using NeoBanking.Domain.Entities;

namespace NeoBanking.Api.Auth;

/// <summary>
/// Configuration section "SignupEmailScreening". Enabled defaults to true; there is no
/// appsettings entry, set SignupEmailScreening:Enabled=false (environment or config) to turn it off.
/// </summary>
public sealed class SignupEmailScreeningOptions
{
    public const string SectionName = "SignupEmailScreening";

    public bool Enabled { get; set; } = true;
}

public enum SignupScreeningDecision
{
    /// <summary>Clean, or the platform could not be asked: carry on as usual.</summary>
    Allow,
    /// <summary>Flagged: create the local account locked and silent.</summary>
    Suspend,
    /// <summary>The platform refuses the address (400 EMAIL_NOT_ALLOWED).</summary>
    Reject
}

public sealed record SignupScreeningResult(SignupScreeningDecision Decision, string? Reason = null)
{
    public static readonly SignupScreeningResult Allowed = new(SignupScreeningDecision.Allow);
}

public interface ISignupEmailScreening
{
    Task<SignupScreeningResult> ScreenAsync(string email, CancellationToken cancellationToken);
}

/// <summary>
/// Asks the platform (POST /api/v2/users/email-screening, company API key) whether a sign-up
/// address may register. Anything but a clear answer means "could not ask" and allows the sign-up.
/// </summary>
public sealed class SignupEmailScreening(
    IHoppaClient hoppa,
    IOptions<SignupEmailScreeningOptions> options,
    ILogger<SignupEmailScreening> logger,
    TimeSpan? timeout = null) : ISignupEmailScreening
{
    public const string Path = "/api/v2/users/email-screening";
    public const string RejectedCode = "EMAIL_NOT_ALLOWED";
    public const string RejectedMessage = "This email address cannot be used to register. Please contact support.";
    public const string ReasonPrefix = "signup-screening:";
    private const int MaxReasonLength = 200;

    private readonly TimeSpan _timeout = timeout ?? TimeSpan.FromSeconds(4);

    /// <summary>True for accounts the screening locked at sign-up (not for any other locked account).</summary>
    public static bool IsScreenedLock(ApplicationUser user) =>
        user.LockedAt is not null &&
        user.LockReason?.StartsWith(ReasonPrefix, StringComparison.Ordinal) == true;

    public async Task<SignupScreeningResult> ScreenAsync(string email, CancellationToken cancellationToken)
    {
        if (!options.Value.Enabled) return SignupScreeningResult.Allowed;

        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(_timeout);
        try
        {
            var result = await hoppa.SendAsync<object, JsonElement>(new HoppaRequest<object>
            {
                Method = HttpMethod.Post,
                Path = Path,
                Body = new { email },
                // The address stays out of the admin flow log.
                SuppressPayloadLogging = true,
                FailureCode = "auth.signup.screening_unavailable",
                FailureMessage = "Sign-up screening is unavailable."
            }, timeoutSource.Token);

            if (!result.IsSuccess)
            {
                if (result.Error!.StatusCode == StatusCodes.Status400BadRequest && IsRejection(result.Error.Detail))
                    return new SignupScreeningResult(SignupScreeningDecision.Reject);
                return CouldNotAsk($"status {result.Error.StatusCode}");
            }

            var root = result.Value;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("decision", out var decisionElement) ||
                decisionElement.ValueKind != JsonValueKind.String)
                return CouldNotAsk("unreadable answer");

            var decision = decisionElement.GetString();
            if (string.Equals(decision, "allow", StringComparison.OrdinalIgnoreCase)) return SignupScreeningResult.Allowed;
            if (string.Equals(decision, "suspend", StringComparison.OrdinalIgnoreCase))
            {
                var reason = root.TryGetProperty("reason", out var reasonElement) && reasonElement.ValueKind == JsonValueKind.String
                    ? reasonElement.GetString()?.Trim() : null;
                return new SignupScreeningResult(SignupScreeningDecision.Suspend, NormalizeReason(reason));
            }
            return CouldNotAsk("unknown decision");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return CouldNotAsk("timeout");
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return CouldNotAsk(exception.GetType().Name);
        }
    }

    /// <summary>The later-step equalisation keys off this prefix, so it is always present.</summary>
    private static string NormalizeReason(string? reason)
    {
        var text = string.IsNullOrWhiteSpace(reason) ? "listed mailbox" : reason;
        if (!text.StartsWith(ReasonPrefix, StringComparison.Ordinal)) text = $"{ReasonPrefix} {text}";
        return text.Length <= MaxReasonLength ? text : text[..MaxReasonLength];
    }

    private static bool IsRejection(string? detail)
    {
        if (string.IsNullOrWhiteSpace(detail)) return false;
        try
        {
            using var document = JsonDocument.Parse(detail);
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                   document.RootElement.TryGetProperty("code", out var code) &&
                   code.ValueKind == JsonValueKind.String && code.GetString() == RejectedCode;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private SignupScreeningResult CouldNotAsk(string why)
    {
        // Never log the address.
        logger.LogWarning("Sign-up email screening could not be asked ({Why}); allowing the sign-up.", why);
        return SignupScreeningResult.Allowed;
    }
}
