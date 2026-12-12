using System.Net.Mail;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using NeoBanking.Api.Auth;
using NeoBanking.Api.Company;
using NeoBanking.Application.DTOs.Auth;
using NeoBanking.Domain.Entities;

namespace NeoBanking.Api.Controllers;

public sealed partial class AuthController
{
    internal const string SignupEmailPurpose = "signup_email_verification";

    // Only this endpoint creates a placeholder. It has no login identity, provider
    // account or session, and therefore cannot authenticate or perform banking actions.
    [AllowAnonymous]
    [EnableRateLimiting("signup-code")]
    [RequireAppOrigin]
    [HttpPost("~/api/v1/mobile/auth/signup/email-code")]
    public async Task<ActionResult<object>> RequestSignupEmailCode(
        [FromBody] SignupEmailCodeRequestDto request, CancellationToken cancellationToken)
    {
        var email = request.Email?.Trim();
        if (string.IsNullOrWhiteSpace(email) || email.Length > 320 ||
            !MailAddress.TryCreate(email, out var address) || address.Address != email)
            return BadRequest(new { code = "auth.signup.email_required", message = "Enter a valid email address." });

        // Refuse throwaway inboxes before a placeholder is stored or a code is sent.
        if (BlockedEmailDomains.IsBlocked(email, emailOptions.Value))
            return BadRequest(new { code = "auth.signup.email_domain_blocked", message = "Registration is not allowed with this email provider. Use a different email address." });

        // Browsers must prove they are not a script before anything is stored or sent.
        // reCAPTCHA v3 is browser-only, so native app builds are exempt. Off when the
        // verifier is absent or not configured.
        if (recaptcha is { IsConfigured: true } && !IsNativeAppRequest())
        {
            var verdict = await recaptcha.VerifyAsync(request.RecaptchaToken, GetClientIpAddress(), cancellationToken);
            if (verdict.Outcome == RecaptchaOutcome.Refused)
                return StatusCode(403, new { code = "auth.signup.verification_failed", message = "We could not verify this request. Please try again." });
        }

        var registration = await (registrationPolicy ?? new CompanyRegistrationPolicy(proxyHoppa, companyOptions)).GetAsync(cancellationToken);
        if (!registration.Available || !registration.AllowsSelfRegistration)
            return StatusCode(registration.Available ? 403 : 503, new { code = "auth.signup.registration_unavailable", message = "Registration is not currently available." });

        var company = await dbContext.CompanyInstallations.SingleOrDefaultAsync(x => x.Slug == "default", cancellationToken);
        if (company is null) return StatusCode(503, new { code = "auth.signup.registration_unavailable", message = "Registration is not currently available." });
        var normalized = email.ToUpperInvariant();
        await using var transaction = dbContext.Database.IsRelational()
            ? await dbContext.Database.BeginTransactionAsync(cancellationToken) : null;
        var user = await dbContext.Users.SingleOrDefaultAsync(x => x.CompanyInstallationId == company.Id && x.EmailNormalized == normalized, cancellationToken);
        if (user is not null && dbContext.Database.IsNpgsql())
            user = await dbContext.Users.FromSqlInterpolated($"SELECT * FROM neobanking.users WHERE \"Id\" = {user.Id} FOR UPDATE")
                .SingleAsync(cancellationToken);

        // Existing accounts and unavailable addresses get the same response. Never
        // overwrite an existing identity or let this flow unlock a blocked account.
        if (user is not null && (user.Status != "pending_signup" || user.LockedAt is not null ||
            await dbContext.UserIdentities.AnyAsync(x => x.UserId == user.Id, cancellationToken) ||
            await dbContext.ProviderMappings.AnyAsync(x => x.InternalEntityType == "user" && x.InternalEntityId == user.Id, cancellationToken)))
            return SignupCodeAccepted();

        var now = DateTimeOffset.UtcNow;
        // Hourly cap per address: answered like any other accepted request, nothing to screen.
        if (user is not null && await dbContext.UserVerificationCodes.CountAsync(x => x.UserId == user.Id && x.Purpose == SignupEmailPurpose &&
                x.CreatedAt > now.AddHours(-1), cancellationToken) >= 3)
            return SignupCodeAccepted();

        // First point where this address would create a row or get a code: ask the platform.
        // "Could not ask" and "disabled" come back as Allow. Nothing is stored before the answer.
        var screening = signupScreening is null
            ? SignupScreeningResult.Allowed
            : await signupScreening.ScreenAsync(email, cancellationToken);
        if (screening.Decision == SignupScreeningDecision.Reject)
            return BadRequest(new { code = SignupEmailScreening.RejectedCode, message = SignupEmailScreening.RejectedMessage });

        if (user is null)
        {
            user = new ApplicationUser { CompanyInstallationId = company.Id, Email = email, EmailNormalized = normalized,
                Status = "pending_signup", CreatedAt = now, UpdatedAt = now };
            dbContext.Users.Add(user);
        }

        if (screening.Decision == SignupScreeningDecision.Suspend)
        {
            // Same answer as a clean request: the placeholder is stored and locked (LockAccountAsync saves it
            // together with the lock), no code is issued or mailed, and no platform user is created. Codes
            // issued earlier to an already pending address are retired so they cannot complete the sign-up.
            foreach (var code in await dbContext.UserVerificationCodes
                         .Where(x => x.UserId == user.Id && x.Purpose == SignupEmailPurpose && x.ConsumedAt == null)
                         .ToListAsync(cancellationToken))
                code.ConsumedAt = now;
            try
            {
                await LockAccountAsync(user, screening.Reason!, cancellationToken);
                if (transaction is not null) await transaction.CommitAsync(cancellationToken);
                logger.LogWarning("Sign-up for user {UserId} was locked by email screening.", user.Id);
            }
            catch (DbUpdateException)
            {
                dbContext.ChangeTracker.Clear();
            }
            return SignupCodeAccepted();
        }

        try
        {
            await emailNotifier.SendSignupEmailVerificationAsync(user, SignupEmailPurpose, cancellationToken);
            await dbContext.SaveChangesAsync(cancellationToken);
            if (transaction is not null) await transaction.CommitAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            // A concurrent request may have inserted this email. It receives the
            // same accepted response; only the winning transaction queues a code.
            dbContext.ChangeTracker.Clear();
        }
        return SignupCodeAccepted();
    }

    /// <summary>Same native-app rule as [RequireAppOrigin]: no Origin/Referer, Dart user agent, AppOrigin:AllowNativeApps.</summary>
    private bool IsNativeAppRequest() => AppOriginCheck.IsNativeApp(
        Request.Headers.Origin, Request.Headers.Referer, Request.Headers.UserAgent,
        HttpContext.RequestServices?.GetService<IConfiguration>()?.GetValue("AppOrigin:AllowNativeApps", true) ?? true);

    private ActionResult<object> SignupCodeAccepted() => Accepted(new
    {
        message = "If this address can register, a confirmation code has been sent.",
        expiresInMinutes = 10,
        retryAfterSeconds = 60
    });

    private ActionResult<object> SignupEmailCodeRequired() => BadRequest(new
    {
        code = "auth.signup.email_verification_required",
        message = "Enter the valid confirmation code sent to your email before creating an account."
    });
}
