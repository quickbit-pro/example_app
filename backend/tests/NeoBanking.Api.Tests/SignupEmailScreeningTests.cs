using System.Net.Http;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NeoBanking.Api.Auth;
using NeoBanking.Api.Controllers;
using NeoBanking.Api.Company;
using NeoBanking.Api.Email;
using NeoBanking.Application.Common;
using NeoBanking.Application.Company;
using NeoBanking.Application.DTOs.Auth;
using NeoBanking.Application.Interfaces;
using NeoBanking.Application.UseCases.Hoppa;
using NeoBanking.Domain.Entities;
using NeoBanking.Infrastructure.Email;
using NeoBanking.Infrastructure.Persistence;
using NeoBanking.Infrastructure.Security;
using Xunit;

namespace NeoBanking.Api.Tests;

/// <summary>Sign-up email screening in the two-step flow: the platform call, the pending step and what every later step answers.</summary>
public sealed class SignupEmailScreeningTests
{
    private const string Password = "Example-only-password!37";
    private const string Flagged = "someone.flagged@gmail.com";
    private const string Reason = "signup-screening: listed mailbox (confidence 76.92, base mailbox matched)";

    // ---- the platform call -------------------------------------------------------------------

    [Fact]
    public async Task Service_Allow_SendsEmailToScreeningPath()
    {
        var client = new FakeClient((200, """{"decision":"allow","reason":null,"hashPrefix":null}"""));
        var result = await Service(client).ScreenAsync("a.b+tag@gmail.com", default);
        Assert.Equal(SignupScreeningDecision.Allow, result.Decision);
        var sent = Assert.Single(client.Requests);
        Assert.Equal(HttpMethod.Post, sent.Method);
        Assert.Equal("/api/v2/users/email-screening", sent.Path);
        Assert.Equal("a.b+tag@gmail.com", JsonSerializer.SerializeToElement(sent.Body).GetProperty("email").GetString());
        Assert.True(sent.SuppressPayloadLogging);
    }

    [Fact]
    public async Task Service_Suspend_ReturnsReason()
    {
        var client = new FakeClient((200, $$"""{"decision":"suspend","reason":"{{Reason}}","hashPrefix":"d8272c59"}"""));
        var result = await Service(client).ScreenAsync(Flagged, default);
        Assert.Equal(SignupScreeningDecision.Suspend, result.Decision);
        Assert.Equal(Reason, result.Reason);
    }

    [Fact]
    public async Task Service_SuspendReasonWithoutPrefix_GetsPrefixSoLaterStepsRecogniseIt()
    {
        var client = new FakeClient((200, """{"decision":"suspend","reason":"listed mailbox"}"""));
        var result = await Service(client).ScreenAsync(Flagged, default);
        Assert.Equal("signup-screening: listed mailbox", result.Reason);
        client = new FakeClient((200, """{"decision":"suspend"}"""));
        Assert.StartsWith("signup-screening:", (await Service(client).ScreenAsync(Flagged, default)).Reason);
    }

    [Fact]
    public async Task Service_EmailNotAllowed_Rejects()
    {
        var client = new FakeClient((400, """{"code":"EMAIL_NOT_ALLOWED","message":"This email address cannot be used to register. Please contact support."}"""));
        Assert.Equal(SignupScreeningDecision.Reject, (await Service(client).ScreenAsync(Flagged, default)).Decision);
    }

    [Theory]
    [InlineData(400, """{"code":"SOMETHING_ELSE"}""")]
    [InlineData(400, "not json")]
    [InlineData(401, "")]
    [InlineData(403, "")]
    [InlineData(404, "")]
    [InlineData(500, "boom")]
    [InlineData(200, """{"decision":"banana"}""")]
    [InlineData(200, "[]")]
    public async Task Service_CouldNotAsk_Allows_AndLogsWarningWithoutAddress(int status, string body)
    {
        var client = new FakeClient((status, body));
        var logger = new CapturingLogger();
        var result = await new SignupEmailScreening(client, Options.Create(new SignupEmailScreeningOptions()), logger).ScreenAsync(Flagged, default);
        Assert.Equal(SignupScreeningDecision.Allow, result.Decision);
        var entry = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.DoesNotContain("gmail", entry.Text);
    }

    [Fact]
    public async Task Service_TransportFailure_Allows()
    {
        var client = new FakeClient { Throw = new HttpRequestException("down") };
        Assert.Equal(SignupScreeningDecision.Allow, (await Service(client).ScreenAsync(Flagged, default)).Decision);
    }

    [Fact]
    public async Task Service_Timeout_Allows()
    {
        var client = new FakeClient { HangUntilCancelled = true };
        var service = new SignupEmailScreening(client, Options.Create(new SignupEmailScreeningOptions()),
            NullLogger<SignupEmailScreening>.Instance, TimeSpan.FromMilliseconds(100));
        Assert.Equal(SignupScreeningDecision.Allow, (await service.ScreenAsync(Flagged, default)).Decision);
    }

    [Fact]
    public async Task Service_CallerCancellation_StillPropagates()
    {
        var client = new FakeClient { HangUntilCancelled = true };
        using var cts = new CancellationTokenSource(50);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Service(client).ScreenAsync(Flagged, cts.Token));
    }

    [Fact]
    public async Task Service_Disabled_MakesNoCall()
    {
        var client = new FakeClient((200, """{"decision":"suspend"}"""));
        var service = new SignupEmailScreening(client, Options.Create(new SignupEmailScreeningOptions { Enabled = false }),
            NullLogger<SignupEmailScreening>.Instance);
        Assert.Equal(SignupScreeningDecision.Allow, (await service.ScreenAsync(Flagged, default)).Decision);
        Assert.Empty(client.Requests);
        Assert.True(new SignupEmailScreeningOptions().Enabled);
    }

    // ---- pending step (signup/email-code) ------------------------------------------------------

    [Fact]
    public async Task Pending_Allow_IsTheNormalFlow()
    {
        await using var f = await Fixture.Create(SignupScreeningDecision.Allow);
        var response = await f.Auth.RequestSignupEmailCode(new() { Email = "clean@example.com" }, default);
        Assert.IsType<AcceptedResult>(response.Result);
        var user = await f.Db.Users.SingleAsync();
        Assert.Equal("pending_signup", user.Status);
        Assert.Null(user.LockedAt);
        Assert.Equal(1, f.Notifier.SignupCalls);
        Assert.Equal(1, f.Screening.Calls);
    }

    [Fact]
    public async Task Pending_NoScreeningConfigured_IsTheNormalFlow()
    {
        await using var f = await Fixture.CreateWithoutScreening();
        Assert.IsType<AcceptedResult>((await f.Auth.RequestSignupEmailCode(new() { Email = "clean@example.com" }, default)).Result);
        Assert.Equal("pending_signup", (await f.Db.Users.SingleAsync()).Status);
        Assert.Equal(1, f.Notifier.SignupCalls);
    }

    [Fact]
    public async Task Pending_Suspend_AnswersExactlyLikeAllow_LocksUser_SendsNothing_CreatesNoPlatformUser()
    {
        await using var clean = await Fixture.Create(SignupScreeningDecision.Allow);
        await using var flagged = await Fixture.Create(SignupScreeningDecision.Suspend);
        var a = Json(await clean.Auth.RequestSignupEmailCode(new() { Email = "clean@example.com" }, default));
        var b = Json(await flagged.Auth.RequestSignupEmailCode(new() { Email = Flagged }, default));
        Assert.Equal(202, b.Status);
        Assert.Equal(a.Status, b.Status);
        Assert.Equal(a.Body.ToString(), b.Body.ToString());

        var user = await flagged.Db.Users.SingleAsync();
        Assert.Equal("locked", user.Status);
        Assert.NotNull(user.LockedAt);
        Assert.Equal(Reason, user.LockReason);
        Assert.Empty(flagged.Db.UserIdentities);
        Assert.Empty(flagged.Db.UserVerificationCodes);
        Assert.Empty(flagged.Db.EmailMessages);
        Assert.Empty(flagged.Db.ProviderMappings);
        Assert.Equal(0, flagged.Notifier.SignupCalls);
        Assert.Equal(0, flagged.Proxy.Creates);
        Assert.Equal(1, clean.Notifier.SignupCalls);
    }

    [Fact]
    public async Task Pending_Reject_IsAValidationErrorWithStableCode_AndStoresNothing()
    {
        await using var f = await Fixture.Create(SignupScreeningDecision.Reject);
        var result = Json(await f.Auth.RequestSignupEmailCode(new() { Email = Flagged }, default));
        Assert.Equal(400, result.Status);
        Assert.Equal("EMAIL_NOT_ALLOWED", result.Body.GetProperty("code").GetString());
        Assert.Equal("This email address cannot be used to register. Please contact support.", result.Body.GetProperty("message").GetString());
        Assert.Empty(f.Db.Users);
        Assert.Equal(0, f.Notifier.SignupCalls);
    }

    [Theory]
    [InlineData(500, "boom")]
    [InlineData(401, "")]
    [InlineData(400, """{"code":"SOMETHING_ELSE"}""")]
    [InlineData(200, """{"decision":"banana"}""")]
    public async Task Pending_CouldNotAsk_Allows(int status, string body)
    {
        await using var f = await Fixture.Create(new SignupEmailScreening(new FakeClient((status, body)),
            Options.Create(new SignupEmailScreeningOptions()), NullLogger<SignupEmailScreening>.Instance));
        Assert.IsType<AcceptedResult>((await f.Auth.RequestSignupEmailCode(new() { Email = Flagged }, default)).Result);
        var user = await f.Db.Users.SingleAsync();
        Assert.Equal("pending_signup", user.Status);
        Assert.Equal(1, f.Notifier.SignupCalls);
    }

    [Fact]
    public async Task Pending_Timeout_Allows()
    {
        await using var f = await Fixture.Create(new SignupEmailScreening(new FakeClient { HangUntilCancelled = true },
            Options.Create(new SignupEmailScreeningOptions()), NullLogger<SignupEmailScreening>.Instance, TimeSpan.FromMilliseconds(100)));
        Assert.IsType<AcceptedResult>((await f.Auth.RequestSignupEmailCode(new() { Email = Flagged }, default)).Result);
        Assert.Equal(1, f.Notifier.SignupCalls);
    }

    [Fact]
    public async Task Pending_Disabled_MakesNoPlatformCall()
    {
        var client = new FakeClient((200, """{"decision":"suspend"}"""));
        await using var f = await Fixture.Create(new SignupEmailScreening(client,
            Options.Create(new SignupEmailScreeningOptions { Enabled = false }), NullLogger<SignupEmailScreening>.Instance));
        Assert.IsType<AcceptedResult>((await f.Auth.RequestSignupEmailCode(new() { Email = Flagged }, default)).Result);
        Assert.Empty(client.Requests);
        Assert.Equal("pending_signup", (await f.Db.Users.SingleAsync()).Status);
        Assert.Equal(1, f.Notifier.SignupCalls);
    }

    [Fact]
    public async Task Pending_ExistingAccountOrLockedUser_IsNotScreenedAndAnswersAsBefore()
    {
        await using var f = await Fixture.Create(SignupScreeningDecision.Suspend);
        var company = await f.Db.CompanyInstallations.SingleAsync();
        var active = new ApplicationUser { CompanyInstallationId = company.Id, Email = "member@example.com", EmailNormalized = "MEMBER@EXAMPLE.COM", Status = "active" };
        active.Identities.Add(new UserIdentity { CompanyInstallationId = company.Id, Provider = "local", Subject = active.EmailNormalized, PasswordHash = "x" });
        f.Db.Users.Add(active);
        await f.Db.SaveChangesAsync();
        var r = Json(await f.Auth.RequestSignupEmailCode(new() { Email = "member@example.com" }, default));
        Assert.Equal(202, r.Status);
        Assert.Equal(0, f.Screening.Calls);
        Assert.Equal(0, f.Notifier.SignupCalls);
        Assert.Null((await f.Db.Users.SingleAsync()).LockedAt);
    }

    [Fact]
    public async Task Pending_ExistingUnlockedPendingUser_StillGetsItsCode_WhenAllowed()
    {
        await using var f = await Fixture.Create(SignupScreeningDecision.Allow);
        await SignupEmailTestSeed.Prepare(f.Db, "old@example.com");
        Assert.IsType<AcceptedResult>((await f.Auth.RequestSignupEmailCode(new() { Email = "old@example.com" }, default)).Result);
        Assert.Equal(1, f.Notifier.SignupCalls);
        Assert.Equal("pending_signup", (await f.Db.Users.SingleAsync()).Status);
        // ... and its existing code still completes the sign-up.
        var done = await f.Auth.Signup(f.Request("old@example.com", SignupEmailTestSeed.Code), default);
        Assert.Equal(201, Assert.IsType<ObjectResult>(done.Result).StatusCode);
        Assert.Equal(1, f.Proxy.Creates);
        Assert.Equal("active", (await f.Db.Users.SingleAsync()).Status);
    }

    [Fact]
    public async Task Pending_ExistingPendingUserNowFlagged_IsLocked_AndItsOutstandingCodeIsRetired()
    {
        await using var f = await Fixture.Create(SignupScreeningDecision.Suspend);
        await SignupEmailTestSeed.Prepare(f.Db, Flagged);
        Assert.IsType<AcceptedResult>((await f.Auth.RequestSignupEmailCode(new() { Email = Flagged }, default)).Result);
        var user = await f.Db.Users.SingleAsync();
        Assert.Equal(Reason, user.LockReason);
        Assert.All(await f.Db.UserVerificationCodes.ToListAsync(), code => Assert.NotNull(code.ConsumedAt));
        var done = Json(await f.Auth.Signup(f.Request(Flagged, SignupEmailTestSeed.Code), default));
        Assert.Equal(400, done.Status);
        Assert.Equal(0, f.Proxy.Creates);
        Assert.Empty(f.Db.UserIdentities);
    }

    // ---- completion step (signup) --------------------------------------------------------------

    [Fact]
    public async Task Complete_ScreenedPlaceholder_AnswersLikeAPendingUserWithoutAValidCode_EvenWithACodeInHand()
    {
        await using var screened = await Fixture.Create(SignupScreeningDecision.Suspend);
        await using var genuine = await Fixture.Create(SignupScreeningDecision.Allow);
        await screened.Auth.RequestSignupEmailCode(new() { Email = Flagged }, default);
        await genuine.Auth.RequestSignupEmailCode(new() { Email = "clean@example.com" }, default);
        // Give the locked placeholder a perfectly valid code, as if one had slipped through.
        var lockedUser = await screened.Db.Users.SingleAsync();
        screened.Db.UserVerificationCodes.Add(new UserVerificationCode
        {
            CompanyInstallationId = lockedUser.CompanyInstallationId, UserId = lockedUser.Id, Purpose = SignupEmailTestSeed.Purpose,
            CodeHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"{lockedUser.Id:N}:{SignupEmailTestSeed.Purpose}:{SignupEmailTestSeed.Code}"))),
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(10)
        });
        await screened.Db.SaveChangesAsync();

        var reference = Json(await genuine.Auth.Signup(genuine.Request("clean@example.com", "000000"), default));
        foreach (var code in new[] { "000000", SignupEmailTestSeed.Code, null })
        {
            var result = Json(await screened.Auth.Signup(screened.Request(Flagged, code), default));
            Assert.Equal(400, result.Status);
            Assert.Equal(reference.Status, result.Status);
            Assert.Equal(reference.Body.ToString(), result.Body.ToString());
            Assert.Equal("auth.signup.email_verification_required", result.Body.GetProperty("code").GetString());
        }
        Assert.Equal(0, screened.Proxy.Creates);
        Assert.Empty(screened.Db.UserIdentities);
        Assert.Empty(screened.Db.RefreshSessions);
        Assert.Empty(screened.Db.ReferralSignupAttempts);
        Assert.Equal("locked", (await screened.Db.Users.SingleAsync()).Status);
    }

    [Fact]
    public async Task Complete_OrdinaryLockedUser_KeepsTheAccountExistsAnswer()
    {
        await using var f = await Fixture.Create(SignupScreeningDecision.Allow);
        var company = await f.Db.CompanyInstallations.SingleAsync();
        var user = new ApplicationUser { CompanyInstallationId = company.Id, Email = "locked@example.com", EmailNormalized = "LOCKED@EXAMPLE.COM",
            Status = "locked", LockedAt = DateTimeOffset.UtcNow, LockReason = "duress" };
        f.Db.Users.Add(user);
        await f.Db.SaveChangesAsync();
        var result = Json(await f.Auth.Signup(f.Request("locked@example.com", "000000"), default));
        Assert.Equal(409, result.Status);
        Assert.Equal("auth.signup.account_exists", result.Body.GetProperty("code").GetString());
    }

    [Fact]
    public async Task Complete_ScreenedLockThatHasAnIdentity_IsStillAnExistingAccount()
    {
        await using var f = await Fixture.Create(SignupScreeningDecision.Suspend);
        await f.Auth.RequestSignupEmailCode(new() { Email = Flagged }, default);
        var user = await f.Db.Users.SingleAsync();
        f.Db.UserIdentities.Add(new UserIdentity { CompanyInstallationId = user.CompanyInstallationId, UserId = user.Id, Provider = "local", Subject = user.EmailNormalized, PasswordHash = "x" });
        await f.Db.SaveChangesAsync();
        Assert.Equal(409, Json(await f.Auth.Signup(f.Request(Flagged, "000000"), default)).Status);
    }

    [Fact]
    public async Task Complete_PlatformRefusesUserCreation_WithEmailNotAllowed_GetsTheSameRefusal_AndNoSessionOrIdentity()
    {
        await using var f = await Fixture.Create(SignupScreeningDecision.Allow);
        await SignupEmailTestSeed.Prepare(f.Db, Flagged);
        f.Proxy.CreateError = new ApplicationError("auth.signup.hoppa_user_failed", "x", 400,
            """{"code":"EMAIL_NOT_ALLOWED","message":"This email address cannot be used to register. Please contact support."}""");
        var result = Json(await f.Auth.Signup(f.Request(Flagged, SignupEmailTestSeed.Code), default));
        Assert.Equal(400, result.Status);
        Assert.Equal("EMAIL_NOT_ALLOWED", result.Body.GetProperty("code").GetString());
        Assert.Empty(f.Db.UserIdentities);
        Assert.Empty(f.Db.RefreshSessions);
        Assert.Equal("pending_signup", (await f.Db.Users.SingleAsync()).Status);
    }

    // ---- every other step ------------------------------------------------------------------------

    [Fact]
    public async Task LaterSteps_ScreenedPlaceholder_AnswerLikeAGenuinePendingUser()
    {
        await using var screened = await Fixture.Create(SignupScreeningDecision.Suspend);
        await using var genuine = await Fixture.Create(SignupScreeningDecision.Allow);
        await screened.Auth.RequestSignupEmailCode(new() { Email = Flagged }, default);
        await genuine.Auth.RequestSignupEmailCode(new() { Email = "clean@example.com" }, default);
        var other = "clean@example.com";

        // Asking for another code again.
        var again1 = Json(await screened.Auth.RequestSignupEmailCode(new() { Email = Flagged }, default));
        var again2 = Json(await genuine.Auth.RequestSignupEmailCode(new() { Email = other }, default));
        Assert.Equal(again2.Status, again1.Status);
        Assert.Equal(again2.Body.ToString(), again1.Body.ToString());
        Assert.Equal(0, screened.Notifier.SignupCalls);

        // Login: neither has a login identity, so both are the same 401.
        var loginA = await screened.Auth.Login(new LoginRequestDto { Email = Flagged, Password = Password }, default);
        var loginB = await genuine.Auth.Login(new LoginRequestDto { Email = other, Password = Password }, default);
        Assert.IsType<UnauthorizedResult>(loginA.Result);
        Assert.IsType<UnauthorizedResult>(loginB.Result);

        // Recovery endpoints.
        var ra = screened.Recovery(); var rb = genuine.Recovery();
        var forgotA = Json((await ra.ForgotPassword(new ForgotPasswordRequestDto { Email = Flagged }, default)).Result);
        var forgotB = Json((await rb.ForgotPassword(new ForgotPasswordRequestDto { Email = other }, default)).Result);
        Assert.Equal(forgotB.Status, forgotA.Status);
        Assert.Equal(forgotB.Body.GetProperty("code").GetString(), forgotA.Body.GetProperty("code").GetString());

        var resetA = Json((await ra.ResetPassword(new ResetPasswordRequestDto { Email = Flagged, Code = "123456", NewPassword = Password }, default)).Result);
        var resetB = Json((await rb.ResetPassword(new ResetPasswordRequestDto { Email = other, Code = "123456", NewPassword = Password }, default)).Result);
        Assert.Equal(resetB.Status, resetA.Status);
        Assert.Equal(resetB.Body.GetProperty("code").GetString(), resetA.Body.GetProperty("code").GetString());

        var resendA = Json((await ra.ResendVerification(new ResendVerificationRequestDto { Email = Flagged }, default)).Result);
        var resendB = Json((await rb.ResendVerification(new ResendVerificationRequestDto { Email = other }, default)).Result);
        Assert.Equal(resendB.Status, resendA.Status);
        Assert.Equal(resendB.Body.GetProperty("message").GetString(), resendA.Body.GetProperty("message").GetString());

        var verifyA = Json((await ra.VerifyEmail(new VerifyEmailRequestDto { Email = Flagged, Code = "123456" }, default)).Result);
        var verifyB = Json((await rb.VerifyEmail(new VerifyEmailRequestDto { Email = other, Code = "123456" }, default)).Result);
        Assert.Equal(verifyB.Status, verifyA.Status);
        Assert.Equal(verifyB.Body.GetProperty("code").GetString(), verifyA.Body.GetProperty("code").GetString());

        Assert.Equal(0, screened.Notifier.ResetCalls + screened.Notifier.VerificationCalls + screened.Notifier.SignupCalls);
        Assert.Empty(screened.Db.EmailMessages);
        Assert.Empty(screened.Db.RefreshSessions);
    }

    [Fact]
    public async Task Login_OrdinaryLockedUser_StillGetsLockedAnswer()
    {
        await using var f = await Fixture.Create(SignupScreeningDecision.Allow);
        var company = await f.Db.CompanyInstallations.SingleAsync();
        var user = new ApplicationUser { CompanyInstallationId = company.Id, Email = "locked@example.com", EmailNormalized = "LOCKED@EXAMPLE.COM",
            Status = "locked", LockedAt = DateTimeOffset.UtcNow, LockReason = "duress" };
        var hasher = new PasswordHasher<ApplicationUser>();
        user.Identities.Add(new UserIdentity { User = user, CompanyInstallationId = company.Id, Provider = "local", Subject = user.EmailNormalized, PasswordHash = hasher.HashPassword(user, Password) });
        f.Db.Users.Add(user);
        await f.Db.SaveChangesAsync();
        var result = Json((await f.Auth.Login(new LoginRequestDto { Email = "locked@example.com", Password = Password }, default)).Result);
        Assert.Equal(423, result.Status);
        Assert.Equal("auth.account_locked", result.Body.GetProperty("code").GetString());
    }

    // ---- helpers -------------------------------------------------------------------------------

    private static SignupEmailScreening Service(FakeClient client) =>
        new(client, Options.Create(new SignupEmailScreeningOptions()), NullLogger<SignupEmailScreening>.Instance);

    private static (int Status, JsonElement Body) Json<T>(ActionResult<T> result) => Json(result.Result);

    private static (int Status, JsonElement Body) Json(IActionResult? result)
    {
        var objectResult = Assert.IsAssignableFrom<ObjectResult>(result);
        return (objectResult.StatusCode ?? 200, JsonSerializer.SerializeToElement(objectResult.Value, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
    }

    private sealed class FakeClient : IHoppaClient
    {
        private readonly (int Status, string Body)? _answer;
        public FakeClient() { }
        public FakeClient((int HttpStatusCode, string Body) answer) => _answer = (answer.HttpStatusCode, answer.Body);
        public Exception? Throw { get; init; }
        public bool HangUntilCancelled { get; init; }
        public List<HoppaRequest<object>> Requests { get; } = [];

        public async Task<ApplicationResult<TResponse>> SendAsync<TRequest, TResponse>(HoppaRequest<TRequest> request, CancellationToken cancellationToken)
        {
            Requests.Add(new HoppaRequest<object> { Method = request.Method, Path = request.Path, Body = request.Body, SuppressPayloadLogging = request.SuppressPayloadLogging });
            if (Throw is not null) throw Throw;
            if (HangUntilCancelled) await Task.Delay(Timeout.Infinite, cancellationToken);
            var (status, body) = _answer!.Value;
            if (status is < 200 or >= 300)
                return ApplicationResult<TResponse>.Failure(new ApplicationError("x", "x", status, body));
            return ApplicationResult<TResponse>.Success(JsonSerializer.Deserialize<TResponse>(body)!);
        }
    }

    private sealed class CapturingLogger : ILogger<SignupEmailScreening>
    {
        public List<(LogLevel Level, string Text)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
    }

    private sealed class FakeScreening(SignupScreeningDecision decision) : ISignupEmailScreening
    {
        public int Calls { get; private set; }
        public Task<SignupScreeningResult> ScreenAsync(string email, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(decision == SignupScreeningDecision.Allow ? SignupScreeningResult.Allowed : new SignupScreeningResult(decision, decision == SignupScreeningDecision.Suspend ? Reason : null));
        }
    }

    /// <summary>The sender fake: records calls instead of issuing codes or queuing mail.</summary>
    private sealed class FakeNotifier() : AuthEmailNotifier(null!, null!, Options.Create(new EmailOptions()))
    {
        public int SignupCalls { get; private set; }
        public int VerificationCalls { get; private set; }
        public int ResetCalls { get; private set; }
        public override Task<bool> SendSignupEmailVerificationAsync(ApplicationUser user, string purpose, CancellationToken cancellationToken) { SignupCalls++; return Task.FromResult(true); }
        public override Task<bool> SendEmailVerificationAsync(ApplicationUser user, CancellationToken cancellationToken) { VerificationCalls++; return Task.FromResult(true); }
        public override Task<bool> SendPasswordResetAsync(ApplicationUser user, CancellationToken cancellationToken) { ResetCalls++; return Task.FromResult(true); }
    }

    private sealed class FakeProxy : IProxyHoppaRequestUseCase
    {
        public int Creates { get; private set; }
        public ApplicationError? CreateError { get; set; }
        public Task<ApplicationResult<JsonElement?>> ExecuteAsync<TRequest>(ProxyHoppaRequestCommand<TRequest> command, CancellationToken cancellationToken)
        {
            if (command.Method == HttpMethod.Post && command.UpstreamPath == "/api/v2/users/self-registration")
            {
                Creates++;
                if (CreateError is not null) return Task.FromResult(ApplicationResult<JsonElement?>.Failure(CreateError));
            }
            var json = command.UpstreamPath switch
            {
                "/api/v2/users/registration-policy" => JsonSerializer.Serialize(new
                {
                    companyId = 1, allowsSelfRegistration = true, requireExternalWallet = false, needsReferralCode = false,
                    referralCodeOptional = true, referralProgramEnabled = true, blockedCountries = Array.Empty<string>()
                }),
                "/api/v2/users/check-referral" => """{"valid":true}""",
                _ => """{"id":"00000000-0000-7000-8000-000000000777"}"""
            };
            using var document = JsonDocument.Parse(json);
            return Task.FromResult(ApplicationResult<JsonElement?>.Success(document.RootElement.Clone()));
        }
    }

    private sealed class Fixture : IAsyncDisposable
    {
        public required NeoBankingDbContext Db { get; init; }
        public required AuthController Auth { get; init; }
        public required FakeProxy Proxy { get; init; }
        public required FakeNotifier Notifier { get; init; }
        public required FakeScreening Screening { get; init; }

        public static Task<Fixture> Create(SignupScreeningDecision decision) => Build(new FakeScreening(decision));

        public static Task<Fixture> CreateWithoutScreening() => Build(null);

        public static Task<Fixture> Create(ISignupEmailScreening real) => Build(real);

        private static async Task<Fixture> Build(ISignupEmailScreening? used)
        {
            var db = new NeoBankingDbContext(new DbContextOptionsBuilder<NeoBankingDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
            db.CompanyInstallations.Add(new CompanyInstallation { Slug = "default", DisplayName = "Test", LegalName = "Test" });
            await db.SaveChangesAsync();
            var proxy = new FakeProxy();
            var notifier = new FakeNotifier();
            var screening = used as FakeScreening ?? new FakeScreening(SignupScreeningDecision.Allow);
            var auth = new AuthController(db, new PasswordHasher<ApplicationUser>(), proxy,
                Options.Create(new JwtOptions { Issuer = "test", Audience = "test", SigningKey = "test-only-signing-key-with-at-least-32-characters" }),
                Options.Create(new CompanyOptions { Features = new CompanyFeatureOptions { ReferralsEnabled = false, EqualsMoneyEnabled = false } }),
                Options.Create(new EmailOptions()),
                notifier, new LoginAttemptTracker(), NullLogger<AuthController>.Instance,
                signupScreening: used);
            auth.ControllerContext = new() { HttpContext = new DefaultHttpContext() };
            return new Fixture { Db = db, Auth = auth, Proxy = proxy, Notifier = notifier, Screening = screening };
        }

        public AuthRecoveryController Recovery() => new(Db, new PasswordHasher<ApplicationUser>(), new UserVerificationCodeService(Db),
            new LoginAttemptTracker(), Notifier, NullLogger<AuthRecoveryController>.Instance)
        { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };

        public SignupRequestDto Request(string email, string? code) => new()
        {
            Email = email, Password = Password, FirstName = "Test", LastName = "Person", EmailVerificationCode = code
        };

        public ValueTask DisposeAsync() => Db.DisposeAsync();
    }
}
