using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NeoBanking.Api.Auth;
using NeoBanking.Api.Company;
using NeoBanking.Api.Controllers;
using NeoBanking.Api.Email;
using NeoBanking.Application.Common;
using NeoBanking.Application.Company;
using NeoBanking.Application.UseCases.Hoppa;
using NeoBanking.Domain.Entities;
using NeoBanking.Infrastructure.Email;
using NeoBanking.Infrastructure.Persistence;
using NeoBanking.Infrastructure.Security;
using Xunit;

namespace NeoBanking.Api.Tests;

public sealed class SignupRecaptchaTests
{
    private const string Email = "new@example.test";
    private const string NativeAgent = "Dart/3.5 (dart:io)";

    [Fact]
    public async Task NotConfigured_WorksWithoutToken()
    {
        await using var db = await Database();
        var result = await Controller(db, null).RequestSignupEmailCode(new() { Email = Email }, default);
        Assert.IsType<AcceptedResult>(result.Result);
        var unconfigured = new FakeVerifier { Configured = false };
        var again = await Controller(db, unconfigured).RequestSignupEmailCode(new() { Email = "other@example.test" }, default);
        Assert.IsType<AcceptedResult>(again.Result);
        Assert.Equal(0, unconfigured.Calls);
    }

    [Fact]
    public async Task Configured_BrowserWithoutToken_Gets403_AndNothingIsStoredOrSent()
    {
        await using var db = await Database();
        var verifier = new FakeVerifier { Verdict = new(RecaptchaOutcome.Refused, "no token was sent") };
        var result = await Controller(db, verifier, origin: "https://app.example.test").RequestSignupEmailCode(new() { Email = Email }, default);
        var refusal = Assert.IsType<ObjectResult>(result.Result);
        Assert.Equal(403, refusal.StatusCode);
        var body = JsonSerializer.Serialize(refusal.Value);
        Assert.Contains("auth.signup.verification_failed", body);
        Assert.Contains("We could not verify this request. Please try again.", body);
        Assert.Empty(await db.Users.ToListAsync());
        Assert.Empty(await db.EmailMessages.ToListAsync());
    }

    [Theory]
    [InlineData(RecaptchaOutcome.Passed)]
    [InlineData(RecaptchaOutcome.Unavailable)]
    public async Task Configured_PassedOrUnavailable_Proceeds(RecaptchaOutcome outcome)
    {
        await using var db = await Database();
        var verifier = new FakeVerifier { Verdict = new(outcome) };
        var result = await Controller(db, verifier, origin: "https://app.example.test")
            .RequestSignupEmailCode(new() { Email = Email, RecaptchaToken = "token-1" }, default);
        Assert.IsType<AcceptedResult>(result.Result);
        Assert.Equal("token-1", verifier.LastToken);
        Assert.Single(await db.EmailMessages.ToListAsync());
    }

    [Fact]
    public async Task Configured_NativeAppWithoutToken_Proceeds_WithoutAskingGoogle()
    {
        await using var db = await Database();
        var verifier = new FakeVerifier { Verdict = new(RecaptchaOutcome.Refused) };
        var result = await Controller(db, verifier, userAgent: NativeAgent).RequestSignupEmailCode(new() { Email = Email }, default);
        Assert.IsType<AcceptedResult>(result.Result);
        Assert.Equal(0, verifier.Calls);
    }

    [Fact]
    public async Task Configured_RequestWithNoOriginAndNoDartAgent_IsStillChecked()
    {
        await using var db = await Database();
        var verifier = new FakeVerifier { Verdict = new(RecaptchaOutcome.Refused) };
        var result = await Controller(db, verifier, userAgent: "curl/8").RequestSignupEmailCode(new() { Email = Email }, default);
        Assert.Equal(403, Assert.IsType<ObjectResult>(result.Result).StatusCode);
        Assert.Equal(1, verifier.Calls);
    }

    [Fact]
    public async Task Configured_InvalidEmailStillFailsBeforeVerification()
    {
        await using var db = await Database();
        var verifier = new FakeVerifier { Verdict = new(RecaptchaOutcome.Refused) };
        var result = await Controller(db, verifier).RequestSignupEmailCode(new() { Email = "not-an-email" }, default);
        Assert.IsType<BadRequestObjectResult>(result.Result);
        Assert.Equal(0, verifier.Calls);
    }

    // ---- Verifier ----

    private static RecaptchaVerifier Verifier(HttpMessageHandler handler, ILogger<RecaptchaVerifier>? logger = null,
        Action<RecaptchaOptions>? tweak = null, bool withCors = true)
    {
        var options = new RecaptchaOptions { SiteKey = "site", SecretKey = "very-secret", MinimumScore = 0.5 };
        tweak?.Invoke(options);
        IOptions<CorsOptions>? cors = null;
        if (withCors)
        {
            var corsOptions = new CorsOptions();
            corsOptions.AddPolicy(RequireAppOriginAttribute.CorsPolicyName, p => p.WithOrigins("https://app.example.test"));
            cors = Options.Create(corsOptions);
        }
        return new RecaptchaVerifier(new HttpClient(handler), Options.Create(options), logger ?? NullLogger<RecaptchaVerifier>.Instance, cors);
    }

    private static string Google(bool success = true, double score = 0.9, string action = "signup", string host = "app.example.test") =>
        JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["success"] = success, ["score"] = score, ["action"] = action, ["hostname"] = host,
            ["error-codes"] = success ? Array.Empty<string>() : new[] { "invalid-input-response" }
        });

    [Fact]
    public async Task Verifier_GoodResponse_Passes_AndSendsSecretTokenAndIpInFormBody()
    {
        var handler = new FakeHandler(_ => Json(Google()));
        var result = await Verifier(handler).VerifyAsync("the-token", "203.0.113.9", default);
        Assert.Equal(RecaptchaOutcome.Passed, result.Outcome);
        Assert.Equal(HttpMethod.Post, handler.Request!.Method);
        var form = System.Web.HttpUtility.ParseQueryString(handler.Body!);
        Assert.Equal("very-secret", form["secret"]);
        Assert.Equal("the-token", form["response"]);
        Assert.Equal("203.0.113.9", form["remoteip"]);
        Assert.DoesNotContain("the-token", handler.Request.RequestUri!.ToString());
    }

    [Fact]
    public async Task Verifier_OmitsRemoteIpWhenUnknown()
    {
        var handler = new FakeHandler(_ => Json(Google()));
        await Verifier(handler).VerifyAsync("t", null, default);
        Assert.Null(System.Web.HttpUtility.ParseQueryString(handler.Body!)["remoteip"]);
    }

    [Theory]
    [InlineData(false, 0.9, "signup", "app.example.test")]
    [InlineData(true, 0.2, "signup", "app.example.test")]
    [InlineData(true, 0.9, "login", "app.example.test")]
    [InlineData(true, 0.9, "signup", "evil.example.test")]
    public async Task Verifier_Refuses(bool success, double score, string action, string host)
    {
        var result = await Verifier(new FakeHandler(_ => Json(Google(success, score, action, host)))).VerifyAsync("t", null, default);
        Assert.Equal(RecaptchaOutcome.Refused, result.Outcome);
    }

    [Fact]
    public async Task Verifier_ActionComparisonIgnoresCase_AndHostnameCheckSkippedWithoutPolicy()
    {
        var handler = new FakeHandler(_ => Json(Google(action: "SignUp", host: "anything.example")));
        var result = await Verifier(handler, withCors: false).VerifyAsync("t", null, default);
        Assert.Equal(RecaptchaOutcome.Passed, result.Outcome);
    }

    [Fact]
    public async Task Verifier_MissingToken_IsRefused_WithoutCallingGoogle()
    {
        var handler = new FakeHandler(_ => Json(Google()));
        var result = await Verifier(handler).VerifyAsync("  ", null, default);
        Assert.Equal(RecaptchaOutcome.Refused, result.Outcome);
        Assert.Null(handler.Request);
    }

    [Fact]
    public async Task Verifier_NotConfigured_ReportsNotConfigured()
    {
        var verifier = Verifier(new FakeHandler(_ => Json(Google())), tweak: o => o.SecretKey = "");
        Assert.False(verifier.IsConfigured);
        Assert.Null(verifier.SiteKey);
        Assert.Equal(RecaptchaOutcome.NotConfigured, (await verifier.VerifyAsync("t", null, default)).Outcome);
        Assert.False(Verifier(new FakeHandler(_ => Json(Google())), tweak: o => o.Enabled = false).IsConfigured);
    }

    [Fact]
    public async Task Verifier_Unavailable_OnHttp500_Exception_Timeout_AndBadJson()
    {
        var cases = new Func<HttpRequestMessage, HttpResponseMessage>[]
        {
            _ => new HttpResponseMessage(HttpStatusCode.InternalServerError),
            _ => throw new HttpRequestException("down"),
            _ => throw new TaskCanceledException("timeout"),
            _ => Json("not json"),
            _ => Json("[]")
        };
        foreach (var respond in cases)
        {
            var logger = new CapturingLogger<RecaptchaVerifier>();
            var result = await Verifier(new FakeHandler(respond), logger).VerifyAsync("the-token", null, default);
            Assert.Equal(RecaptchaOutcome.Unavailable, result.Outcome);
            Assert.Contains(logger.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("request allowed"));
        }
    }

    [Fact]
    public async Task Verifier_NeverLogsTokenOrSecret()
    {
        var logger = new CapturingLogger<RecaptchaVerifier>();
        await Verifier(new FakeHandler(_ => Json(Google(false))), logger).VerifyAsync("the-token", null, default);
        await Verifier(new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.BadGateway)), logger).VerifyAsync("the-token", null, default);
        Assert.NotEmpty(logger.Entries);
        Assert.All(logger.Entries, e =>
        {
            Assert.DoesNotContain("the-token", e.Message);
            Assert.DoesNotContain("very-secret", e.Message);
        });
        Assert.Contains(logger.Entries, e => e.Message.Contains("invalid-input-response"));
    }

    [Fact]
    public void Options_ClampMinimumScore_AndDefaults()
    {
        Assert.Equal(1, new RecaptchaOptions { MinimumScore = 7 }.EffectiveMinimumScore);
        Assert.Equal(0, new RecaptchaOptions { MinimumScore = -1 }.EffectiveMinimumScore);
        var defaults = new RecaptchaOptions();
        Assert.True(defaults.Enabled);
        Assert.Equal(0.5, defaults.MinimumScore);
        Assert.Equal(5, defaults.TimeoutSeconds);
        Assert.Equal("https://www.google.com/recaptcha/api/siteverify", defaults.VerifyUrl);
    }

    // ---- Mobile config ----

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MobileConfig_ReturnsSiteKeyOnlyWhenConfigured(bool configured)
    {
        var proxy = new PolicyProxy();
        var company = Options.Create(new CompanyOptions { Name = "Songs" });
        var verifier = Verifier(new FakeHandler(_ => Json(Google())), tweak: o => { if (!configured) o.SiteKey = null; });
        var controller = new MobileConfigurationController(company, new CompanyRegistrationPolicy(proxy, company), null, verifier)
            { ControllerContext = new() { HttpContext = new DefaultHttpContext() } };
        var ok = Assert.IsType<OkObjectResult>((await controller.Get()).Result);
        var body = JsonSerializer.SerializeToElement(ok.Value, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var key = body.GetProperty("security").GetProperty("recaptchaSiteKey");
        if (configured) Assert.Equal("site", key.GetString());
        else Assert.Equal(JsonValueKind.Null, key.ValueKind);
    }

    // ---- Harness ----

    private static HttpResponseMessage Json(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };

    private static async Task<NeoBankingDbContext> Database()
    {
        var db = new NeoBankingDbContext(new DbContextOptionsBuilder<NeoBankingDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        db.CompanyInstallations.Add(new() { Slug = "default", DisplayName = "Test", LegalName = "Test" }); await db.SaveChangesAsync(); return db;
    }

    private static AuthController Controller(NeoBankingDbContext db, IRecaptchaVerifier? verifier, string? origin = null, string? userAgent = null)
    {
        var notifier = new AuthEmailNotifier(new EmailOutbox(db, new EmailTemplateStore(db), new ContextAccessor(), NullLogger<EmailOutbox>.Instance),
            new UserVerificationCodeService(db), Options.Create(new EmailOptions()));
        var http = new DefaultHttpContext();
        if (origin is not null) http.Request.Headers.Origin = origin;
        if (userAgent is not null) http.Request.Headers.UserAgent = userAgent;
        return new AuthController(db, new PasswordHasher<ApplicationUser>(), new PolicyProxy(),
            Options.Create(new JwtOptions { Issuer = "test", Audience = "test", SigningKey = "test-only-signing-key-with-at-least-32-characters" }),
            Options.Create(new CompanyOptions { Features = new() { EqualsMoneyEnabled = false, ReferralsEnabled = false } }),
            Options.Create(new EmailOptions()), notifier, new LoginAttemptTracker(), NullLogger<AuthController>.Instance,
            recaptcha: verifier)
            { ControllerContext = new() { HttpContext = http } };
    }

    private sealed class FakeVerifier : IRecaptchaVerifier
    {
        public bool Configured { get; init; } = true;
        public RecaptchaResult Verdict { get; init; } = new(RecaptchaOutcome.Passed);
        public int Calls { get; private set; }
        public string? LastToken { get; private set; }
        public bool IsConfigured => Configured;
        public string? SiteKey => Configured ? "site" : null;
        public Task<RecaptchaResult> VerifyAsync(string? token, string? remoteIp, CancellationToken cancellationToken)
        {
            Calls++; LastToken = token; return Task.FromResult(Verdict);
        }
    }

    private sealed class FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public HttpRequestMessage? Request { get; private set; }
        public string? Body { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Request = request;
            Body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            return respond(request);
        }
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
    }

    private sealed class PolicyProxy : IProxyHoppaRequestUseCase
    {
        public Task<ApplicationResult<JsonElement?>> ExecuteAsync<T>(ProxyHoppaRequestCommand<T> command, CancellationToken cancellationToken)
        {
            var json = command.UpstreamPath == "/api/v2/users/registration-policy"
                ? JsonSerializer.Serialize(new
                {
                    companyId = 1, allowsSelfRegistration = true, requireExternalWallet = false, needsReferralCode = false,
                    referralCodeOptional = true, referralProgramEnabled = true, blockedCountries = Array.Empty<string>()
                })
                : """{"id":"00000000-0000-7000-8000-000000000777"}""";
            return Task.FromResult(ApplicationResult<JsonElement?>.Success(JsonSerializer.Deserialize<JsonElement>(json)));
        }
    }

    private sealed class ContextAccessor : ICompanyContextAccessor
    {
        public ICompanyContext Current => CompanyContext.Empty;
        public void SetCurrent(ICompanyContext context) { }
        public void Clear() { }
    }
}
