using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NeoBanking.Api.Controllers;
using NeoBanking.Api.Notifications;
using NeoBanking.Api.Support.Tandem;
using NeoBanking.Domain.Entities;
using NeoBanking.Infrastructure.Persistence;
using NeoBanking.Infrastructure.Tandem;
using Npgsql;
using Xunit;

namespace NeoBanking.Api.Tests;

public sealed class TandemSupportBridgeTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private const string Secret = "whsec_test_secret";
    private static readonly TandemOptions On = new()
    {
        Enabled = true, BaseUrl = new Uri("https://tandem.example.test/"), ApiKey = "qcrm_mcp_test_key",
        WebhookSigningSecret = Secret, Service = "Cards"
    };

    // ---- signature ----

    [Fact]
    public void Signature_AcceptsOnlyAFreshUntamperedDeliverySignedWithTheWholeSecret()
    {
        var now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
        const string body = "{\"event\":\"webhook.test\"}";
        var header = TandemWebhookSignature.Sign(body, Secret, now);

        Assert.True(TandemWebhookSignature.IsValid(body, header, Secret, now.AddMinutes(4)));
        Assert.False(TandemWebhookSignature.IsValid(body + " ", header, Secret, now));
        Assert.False(TandemWebhookSignature.IsValid(body, header, "test_secret", now));
        Assert.False(TandemWebhookSignature.IsValid(body, header, Secret, now.AddMinutes(6)));
        Assert.False(TandemWebhookSignature.IsValid(body, header, Secret, now.AddMinutes(-6)));
        Assert.False(TandemWebhookSignature.IsValid(body, "t=abc,v1=zz", Secret, now));
        Assert.False(TandemWebhookSignature.IsValid(body, "v1=00", Secret, now));
        Assert.False(TandemWebhookSignature.IsValid(body, null, Secret, now));
        Assert.False(TandemWebhookSignature.IsValid(body, header, "", now));
    }

    [Fact]
    public void Signature_MatchesTandemsDocumentedScheme()
    {
        // HMAC-SHA256 over "<t>.<raw body>", hex, keyed with the secret string as it is shown.
        var now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
        var expected = Convert.ToHexStringLower(System.Security.Cryptography.HMACSHA256.HashData(
            Encoding.UTF8.GetBytes(Secret), Encoding.UTF8.GetBytes("1800000000.{}")));
        Assert.Equal($"t=1800000000,v1={expected}", TandemWebhookSignature.Sign("{}", Secret, now));
    }

    // ---- payloads ----

    [Fact]
    public void Payloads_CarryTheCustomerAndTicketAndOnlyFieldsTandemAccepts()
    {
        var user = new ApplicationUser { Email = "jane@example.test", DisplayName = " Jane Doe " };
        var ticket = new SupportTicket { UserId = user.Id, User = user, Subject = "Card declined", Kind = "account_closure", TandemMessageId = "discussion-1" };
        var first = new SupportTicketMessage { TicketId = ticket.Id, Body = "It was declined." };
        var admin = new SupportTicketMessage { TicketId = ticket.Id, Body = "We are checking.", IsAdmin = true };

        var request = TandemSupportPayloads.Request(ticket, first, " Cards ");
        Assert.Equal(ticket.Id.ToString(), request.RequestId);
        Assert.Equal("Card declined", request.What);
        Assert.Equal("It was declined.", request.Body);
        Assert.Equal("Cards", request.Service);
        Assert.Equal(new TandemEndUser(user.Id.ToString(), "Jane Doe", "jane@example.test"), request.EndUser);
        Assert.Equal(ticket.Id.ToString(), request.Metafields!["ticketId"]);
        Assert.Equal("#" + ticket.Id.ToString()[^8..].ToUpperInvariant(), request.Metafields["ticketReference"]);
        Assert.Equal("account_closure", request.Metafields["ticketKind"]);
        Assert.Equal("customer", request.Metafields["author"]);

        var reply = TandemSupportPayloads.Reply(ticket, admin);
        Assert.Equal(admin.Id.ToString(), reply.RequestId);
        Assert.Equal("discussion-1", reply.ParentMessageId);
        Assert.StartsWith("[Reply sent to the customer from the app admin panel]", reply.Body);
        Assert.EndsWith("We are checking.", reply.Body);
        Assert.Equal("app_admin", reply.Metafields!["author"]);

        // Support sees the platform's user number when the account has one; the app's own id moves to a metafield.
        var mapped = TandemSupportPayloads.Request(ticket, first, null, " 1207 ");
        Assert.Equal(new TandemEndUser("1207", "Jane Doe", "jane@example.test"), mapped.EndUser);
        Assert.Equal(user.Id.ToString(), mapped.Metafields!["appUserId"]);
        Assert.Equal("1207", TandemSupportPayloads.Reply(ticket, admin, "1207").EndUser!.Id);
        Assert.False(request.Metafields.ContainsKey("appUserId"));

        // Tandem rejects unknown fields and bad addresses outright: nulls are dropped, odd emails are not sent.
        user.Email = "not an email";
        user.DisplayName = null;
        ticket.Kind = null;
        var json = JsonSerializer.Serialize(TandemSupportPayloads.Request(ticket, first, null), new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
        });
        using var document = JsonDocument.Parse(json);
        Assert.Equal(["requestId", "what", "body", "importance", "endUser", "metafields"], document.RootElement.EnumerateObject().Select(x => x.Name));
        Assert.Equal(["id"], document.RootElement.GetProperty("endUser").EnumerateObject().Select(x => x.Name));
    }

    // ---- queueing ----

    [SupportDatabaseFact]
    public async Task NewMessagesAreQueuedOnlyWhenTandemIsOnAndNeverWhenTheyCameFromTandem()
    {
        await using var fixture = await Database.Create();
        await using (var off = fixture.Context(new TandemOptions()))
        {
            await SeedTicket(off);
            Assert.Null((await off.SupportTicketMessages.SingleAsync()).TandemSyncStatus);
        }
        await using var on = fixture.Context(On);
        var ticket = await SeedTicket(on);
        on.SupportTicketMessages.Add(new SupportTicketMessage { TicketId = ticket.Id, IsAdmin = true, Body = "from Tandem", TandemMessageId = "discussion-in" });
        await on.SaveChangesAsync();
        var messages = await on.SupportTicketMessages.Where(x => x.TicketId == ticket.Id).OrderBy(x => x.CreatedAt).ToListAsync();
        Assert.Equal("pending", messages[0].TandemSyncStatus);
        Assert.NotNull(messages[0].TandemNextAttemptAt);
        Assert.Null(messages[1].TandemSyncStatus);
    }

    // ---- sending ----

    [SupportDatabaseFact]
    public async Task Sender_OpensATandemTicketThenPostsRepliesInItsThread()
    {
        await using var fixture = await Database.Create();
        await using var db = fixture.Context(On);
        var ticket = await SeedTicket(db);
        var reply = new SupportTicketMessage { TicketId = ticket.Id, AuthorUserId = ticket.UserId, Body = "Any news?", CreatedAt = DateTimeOffset.UtcNow.AddSeconds(1) };
        db.SupportTicketMessages.Add(reply);
        await db.SaveChangesAsync();
        var revision = ticket.Revision;
        db.ChangeTracker.Clear();
        var tandem = new FakeTandem();

        Assert.Null(await Sender(db, tandem).SendDueAsync(Ct));

        var request = Assert.Single(tandem.Requests);
        Assert.Equal(ticket.Id.ToString(), request.RequestId);
        Assert.Equal("Where is my card?", request.Body);
        Assert.Equal("Cards", request.Service);
        var posted = Assert.Single(tandem.Messages);
        Assert.Equal(reply.Id.ToString(), posted.RequestId);
        Assert.Equal("discussion-root-1", posted.ParentMessageId);

        var stored = await db.SupportTickets.AsNoTracking().Include(x => x.Messages).SingleAsync(x => x.Id == ticket.Id);
        Assert.Equal("client-ticket-1", stored.TandemSubmissionId);
        Assert.Equal("discussion-root-1", stored.TandemMessageId);
        // Sending never disturbs the revision the customer's next reply is checked against.
        Assert.Equal(revision, stored.Revision);
        Assert.All(stored.Messages, x => Assert.Equal("sent", x.TandemSyncStatus));
        Assert.Equal(["discussion-reply-1", "discussion-root-1"], stored.Messages.Select(x => x.TandemMessageId).Order());

        // Nothing is left to send.
        await Sender(db, tandem).SendDueAsync(Ct);
        Assert.Single(tandem.Requests);
        Assert.Single(tandem.Messages);
    }

    [SupportDatabaseFact]
    public async Task Sender_HoldsRepliesBehindAnUnsentOpenerAndRetriesIt()
    {
        await using var fixture = await Database.Create();
        await using var db = fixture.Context(On);
        var ticket = await SeedTicket(db);
        db.SupportTicketMessages.Add(new SupportTicketMessage { TicketId = ticket.Id, AuthorUserId = ticket.UserId, Body = "Hello?", CreatedAt = DateTimeOffset.UtcNow.AddSeconds(1) });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var tandem = new FakeTandem { Fail = new TandemApiException(HttpStatusCode.BadGateway, "Tandem answered 502: no error detail") };

        await Sender(db, tandem).SendDueAsync(Ct);

        Assert.Empty(tandem.Messages);
        var messages = await db.SupportTicketMessages.AsNoTracking().OrderBy(x => x.CreatedAt).ToListAsync();
        Assert.All(messages, x => Assert.Equal("pending", x.TandemSyncStatus));
        Assert.Equal(1, messages[0].TandemAttemptCount);
        Assert.Contains("502", messages[0].TandemError);
        Assert.True(messages[0].TandemNextAttemptAt > DateTimeOffset.UtcNow);
        // The reply waited without using up one of its attempts.
        Assert.Equal(0, messages[1].TandemAttemptCount);
        Assert.True(messages[1].TandemNextAttemptAt > DateTimeOffset.UtcNow);

        // Once both are due again and Tandem is back, the opener goes first and the reply follows.
        await db.SupportTicketMessages.ExecuteUpdateAsync(set => set.SetProperty(x => x.TandemNextAttemptAt, DateTimeOffset.UtcNow.AddMinutes(-1)));
        tandem.Fail = null;
        await Sender(db, tandem).SendDueAsync(Ct);
        Assert.Single(tandem.Requests);
        Assert.Equal("discussion-root-1", Assert.Single(tandem.Messages).ParentMessageId);
    }

    [SupportDatabaseFact]
    public async Task Sender_GivesUpOnContentTandemRefusesAndPausesWhenTheKeyIsRejected()
    {
        await using var fixture = await Database.Create();
        await using var db = fixture.Context(On);
        await SeedTicket(db);
        db.ChangeTracker.Clear();
        var tandem = new FakeTandem { Fail = new TandemApiException(HttpStatusCode.Unauthorized, "Tandem answered 401: expired (invalid_token)") };

        Assert.NotNull(await Sender(db, tandem).SendDueAsync(Ct));
        var message = await db.SupportTicketMessages.AsNoTracking().SingleAsync();
        // A rejected key is the installation's problem, not the message's: it stays queued, untouched.
        Assert.Equal("pending", message.TandemSyncStatus);
        Assert.Equal(0, message.TandemAttemptCount);

        tandem.Fail = new TandemApiException(HttpStatusCode.TooManyRequests, "Tandem answered 429: slow down (rate_limited)");
        Assert.NotNull(await Sender(db, tandem).SendDueAsync(Ct));
        Assert.Equal(0, (await db.SupportTicketMessages.AsNoTracking().SingleAsync()).TandemAttemptCount);

        tandem.Fail = new TandemApiException(HttpStatusCode.BadRequest, "Tandem answered 400: body too long");
        Assert.Null(await Sender(db, tandem).SendDueAsync(Ct));
        message = await db.SupportTicketMessages.AsNoTracking().SingleAsync();
        Assert.Equal("failed", message.TandemSyncStatus);
        Assert.Null(message.TandemNextAttemptAt);
        Assert.Contains("400", message.TandemError);
    }

    [SupportDatabaseFact]
    public async Task Sender_OpensATandemTicketFromAReplyWhenTheTicketPredatesTandem()
    {
        await using var fixture = await Database.Create();
        SupportTicket ticket;
        await using (var before = fixture.Context(new TandemOptions())) ticket = await SeedTicket(before);
        await using var db = fixture.Context(On);
        db.SupportTicketMessages.Add(new SupportTicketMessage { TicketId = ticket.Id, AuthorUserId = ticket.UserId, Body = "Still waiting." });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var tandem = new FakeTandem();

        await Sender(db, tandem).SendDueAsync(Ct);

        var request = Assert.Single(tandem.Requests);
        Assert.Equal("Card delivery", request.What);
        Assert.Equal("Still waiting.", request.Body);
        Assert.Empty(tandem.Messages);
        Assert.Equal("discussion-root-1", (await db.SupportTickets.AsNoTracking().SingleAsync()).TandemMessageId);
    }

    // ---- receiving ----

    [SupportDatabaseFact]
    public async Task Webhook_TeammateReplyReachesTheCustomerOnceAndTheAppsOwnMessagesAreIgnored()
    {
        await using var fixture = await Database.Create();
        await using var db = fixture.Context(On);
        var ticket = await SeedLinkedTicket(db);
        var processor = Processor(db, new FakeTandem());
        var reply = Message("discussion-team-1", "discussion-root-1", "Your card ships tomorrow.", "team");

        Assert.Equal("applied", await processor.HandleAsync("message.created", "d1", DateTimeOffset.UtcNow, reply, Ct));
        // Tandem delivers at least once.
        Assert.Equal("duplicate", await processor.HandleAsync("message.created", "d1", DateTimeOffset.UtcNow, reply, Ct));
        Assert.Equal("ignored", await processor.HandleAsync("message.created", "d2", DateTimeOffset.UtcNow,
            Message("discussion-own-1", "discussion-root-1", "echo of our own post", "conversation"), Ct));
        Assert.Equal("ignored", await processor.HandleAsync("message.created", "d3", DateTimeOffset.UtcNow,
            Message("discussion-top", null, "A channel-wide note", "team"), Ct));
        Assert.Equal("ignored", await processor.HandleAsync("request.created", "d4", DateTimeOffset.UtcNow, default, Ct));

        db.ChangeTracker.Clear();
        var stored = await db.SupportTickets.Include(x => x.Messages).SingleAsync(x => x.Id == ticket.Id);
        Assert.Equal("awaiting_user", stored.Status);
        Assert.NotEqual(ticket.Revision, stored.Revision);
        var added = Assert.Single(stored.Messages, x => x.TandemMessageId == "discussion-team-1");
        Assert.True(added.IsAdmin);
        Assert.Equal("Your card ships tomorrow.", added.Body);
        // What came from Tandem is never sent back to Tandem.
        Assert.Null(added.TandemSyncStatus);
        var push = await db.PushNotifications.SingleAsync();
        Assert.Equal(ticket.UserId, push.UserId);
        Assert.Equal("support.reply", push.EventType);
        Assert.Equal($"/support/{ticket.Id}", push.Route);
        Assert.DoesNotContain("ships", push.Body);
    }

    [SupportDatabaseFact]
    public async Task Webhook_FindsTheTicketThroughTheThreadAndIgnoresOtherThreads()
    {
        await using var fixture = await Database.Create();
        await using var db = fixture.Context(On);
        var ticket = await SeedLinkedTicket(db);
        // A reply to a Tandem message this app never stored, which itself answers the ticket's thread.
        var tandem = new FakeTandem { Parents = { ["discussion-unknown"] = "discussion-root-1", ["discussion-elsewhere"] = null } };
        var processor = Processor(db, tandem);

        Assert.Equal("applied", await processor.HandleAsync("message.created", "d1", DateTimeOffset.UtcNow,
            Message("discussion-team-2", "discussion-unknown", "", "contact", attachment: "label.pdf"), Ct));
        Assert.Equal("ignored", await processor.HandleAsync("message.created", "d2", DateTimeOffset.UtcNow,
            Message("discussion-team-3", "discussion-elsewhere", "Not about a ticket", "team"), Ct));
        // A reply to a reply this app did store needs no lookup.
        Assert.Equal("applied", await processor.HandleAsync("message.created", "d3", DateTimeOffset.UtcNow,
            Message("discussion-team-4", "discussion-team-2", "And the tracking number is 123.", "team"), Ct));

        db.ChangeTracker.Clear();
        var bodies = await db.SupportTicketMessages.Where(x => x.TicketId == ticket.Id && x.IsAdmin).OrderBy(x => x.TandemMessageId).Select(x => x.Body).ToListAsync();
        Assert.Equal(2, bodies.Count);
        Assert.Contains("label.pdf", bodies[0]);
        Assert.Equal("And the tracking number is 123.", bodies[1]);
        Assert.Equal(["discussion-unknown", "discussion-elsewhere"], tandem.Lookups);
    }

    [SupportDatabaseFact]
    public async Task Webhook_StatusAndProgressEventsResolveAndInformWithoutApplyingOldNews()
    {
        await using var fixture = await Database.Create();
        await using var db = fixture.Context(On);
        var ticket = await SeedLinkedTicket(db);
        var processor = Processor(db, new FakeTandem());
        var t0 = DateTimeOffset.UtcNow;

        Assert.Equal("applied", await processor.HandleAsync("request.progress_published", "p1", t0,
            Json(new { submissionId = "client-ticket-1", publicSummary = "Checking with the courier.", nextStep = "Update by Friday." }), Ct));
        db.ChangeTracker.Clear();
        Assert.Equal("awaiting_support", (await db.SupportTickets.SingleAsync()).Status);
        Assert.Equal("Checking with the courier.\n\nNext step: Update by Friday.",
            (await db.SupportTicketMessages.SingleAsync(x => x.TandemMessageId == "progress:p1")).Body);

        // Starting work says nothing to the customer.
        Assert.Equal("ignored", await processor.HandleAsync("request.status_changed", "s0", t0,
            Json(new { submissionId = "client-ticket-1", toStatus = "in_progress", closingMessage = (string?)null }), Ct));

        var completed = Json(new { messageId = "discussion-root-1", toStatus = "completed", closingMessage = "Delivered today." });
        Assert.Equal("applied", await processor.HandleAsync("request.status_changed", "s1", t0.AddMinutes(2), completed, Ct));
        Assert.Equal("stale", await processor.HandleAsync("request.status_changed", "s1", t0.AddMinutes(2), completed, Ct));
        // An older event that arrives late must not undo or repeat anything.
        Assert.Equal("stale", await processor.HandleAsync("request.status_changed", "s-old", t0.AddMinutes(1),
            Json(new { submissionId = "client-ticket-1", toStatus = "cancelled", closingMessage = "Old news." }), Ct));
        Assert.Equal("ignored", await processor.HandleAsync("request.status_changed", "s2", t0.AddMinutes(3),
            Json(new { submissionId = "someone-else", toStatus = "completed" }), Ct));

        db.ChangeTracker.Clear();
        var stored = await db.SupportTickets.Include(x => x.Messages).SingleAsync(x => x.Id == ticket.Id);
        Assert.Equal("resolved", stored.Status);
        Assert.Equal("Delivered today.", Assert.Single(stored.Messages, x => x.TandemMessageId == "closing:s1").Body);
        Assert.DoesNotContain(stored.Messages, x => x.Body == "Old news.");
        Assert.Equal(["support.status", "support.status"], await db.PushNotifications.OrderBy(x => x.CreatedAt).Select(x => x.EventType).ToListAsync());
    }

    // ---- endpoint ----

    [Fact]
    public async Task Endpoint_IsHiddenWhenTandemIsOffAndRejectsUnsignedCalls()
    {
        var off = Endpoint(new TandemOptions(), "{}", null);
        Assert.IsType<NotFoundResult>(await off.Receive(Ct));
        var unsigned = Endpoint(On, "{}", null);
        Assert.IsType<UnauthorizedObjectResult>(await unsigned.Receive(Ct));
        var forged = Endpoint(On, "{}", TandemWebhookSignature.Sign("{}", "whsec_other", DateTimeOffset.UtcNow));
        Assert.IsType<UnauthorizedObjectResult>(await forged.Receive(Ct));
    }

    [SupportDatabaseFact]
    public async Task Endpoint_AppliesASignedDelivery()
    {
        await using var fixture = await Database.Create();
        await using var db = fixture.Context(On);
        var ticket = await SeedLinkedTicket(db);
        var body = JsonSerializer.Serialize(new
        {
            id = "delivery-1", @event = "message.created", occurredAt = DateTimeOffset.UtcNow,
            data = new { message = new { id = "discussion-team-9", parentMessageId = "discussion-root-1", body = "Hi from support.", authorKind = "team" } }
        });
        var controller = Endpoint(On, body, TandemWebhookSignature.Sign(body, Secret, DateTimeOffset.UtcNow), Processor(db, new FakeTandem()));

        Assert.IsType<OkObjectResult>(await controller.Receive(Ct));
        Assert.Equal("Hi from support.", (await db.SupportTicketMessages.SingleAsync(x => x.TandemMessageId == "discussion-team-9")).Body);
        // webhook.test and events this app does not use are acknowledged, so Tandem does not retry them.
        const string test = "{\"id\":\"delivery-2\",\"event\":\"webhook.test\",\"data\":{\"message\":\"Test webhook delivery from Tandem.\"}}";
        Assert.IsType<OkObjectResult>(await Endpoint(On, test, TandemWebhookSignature.Sign(test, Secret, DateTimeOffset.UtcNow), Processor(db, new FakeTandem())).Receive(Ct));
        Assert.Equal(2, await db.SupportTicketMessages.CountAsync(x => x.TicketId == ticket.Id));
    }

    // ---- helpers ----

    private static TandemSupportSender Sender(NeoBankingDbContext db, ITandemClient tandem) =>
        new(db, tandem, Options.Create(On), NullLogger<TandemSupportSender>.Instance);

    private static TandemWebhookProcessor Processor(NeoBankingDbContext db, ITandemClient tandem) =>
        new(db, tandem, new PushNotificationOutbox(db), NullLogger<TandemWebhookProcessor>.Instance);

    private static TandemWebhookController Endpoint(TandemOptions options, string body, string? signature, TandemWebhookProcessor? processor = null)
    {
        var http = new DefaultHttpContext();
        http.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
        if (signature is not null) http.Request.Headers["X-Tandem-Signature-256"] = signature;
        return new TandemWebhookController(processor!, Options.Create(options), NullLogger<TandemWebhookController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = http }
        };
    }

    private static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value);

    private static JsonElement Message(string id, string? parent, string body, string authorKind, string? attachment = null) => Json(new
    {
        message = new
        {
            id, parentMessageId = parent, body, authorKind, createdAt = DateTimeOffset.UtcNow.AddSeconds(-1),
            attachments = attachment is null ? [] : new[] { new { id = "upload-1", name = attachment } },
            endUser = (object?)null, metafields = (object?)null
        }
    });

    private static async Task<SupportTicket> SeedTicket(NeoBankingDbContext db)
    {
        var company = new CompanyInstallation { Slug = Guid.NewGuid().ToString(), DisplayName = "Tandem test", LegalName = "Tandem test" };
        db.CompanyInstallations.Add(company);
        var email = $"{Guid.NewGuid()}@example.test";
        var user = new ApplicationUser { CompanyInstallationId = company.Id, Email = email, EmailNormalized = email.ToUpperInvariant(), DisplayName = "Test customer" };
        db.Users.Add(user);
        var ticket = new SupportTicket
        {
            CompanyInstallationId = company.Id, UserId = user.Id, Subject = "Card delivery",
            Messages = [new SupportTicketMessage { AuthorUserId = user.Id, Body = "Where is my card?" }]
        };
        db.SupportTickets.Add(ticket);
        await db.SaveChangesAsync();
        return ticket;
    }

    private static async Task<SupportTicket> SeedLinkedTicket(NeoBankingDbContext db)
    {
        var ticket = await SeedTicket(db);
        ticket.TandemSubmissionId = "client-ticket-1";
        ticket.TandemMessageId = "discussion-root-1";
        var opener = ticket.Messages.Single();
        opener.TandemMessageId = "discussion-root-1";
        opener.TandemSyncStatus = TandemSyncStatuses.Sent;
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return ticket;
    }

    private sealed class FakeTandem : ITandemClient
    {
        public List<TandemCreateRequest> Requests { get; } = [];
        public List<TandemPostMessage> Messages { get; } = [];
        public Dictionary<string, string?> Parents { get; } = [];
        public List<string> Lookups { get; } = [];
        public TandemApiException? Fail { get; set; }

        public Task<TandemRequestCreated> CreateRequestAsync(TandemCreateRequest request, CancellationToken cancellationToken)
        {
            if (Fail is not null) throw Fail;
            Requests.Add(request);
            return Task.FromResult(new TandemRequestCreated($"client-ticket-{Requests.Count}", $"discussion-root-{Requests.Count}"));
        }

        public Task<string> PostMessageAsync(TandemPostMessage message, CancellationToken cancellationToken)
        {
            if (Fail is not null) throw Fail;
            Messages.Add(message);
            return Task.FromResult($"discussion-reply-{Messages.Count}");
        }

        public Task<TandemMessageRef?> GetMessageAsync(string messageId, CancellationToken cancellationToken)
        {
            Lookups.Add(messageId);
            return Task.FromResult(Parents.TryGetValue(messageId, out var parent) ? new TandemMessageRef(messageId, parent) : null);
        }
    }

    // A fresh, disposable database per test. Never uses the application's configured database.
    private sealed class Database(string connectionString) : IAsyncDisposable
    {
        public NeoBankingDbContext Context(TandemOptions? tandem = null) =>
            new(new DbContextOptionsBuilder<NeoBankingDbContext>().UseNpgsql(connectionString)
                .AddInterceptors(new TandemSupportQueueInterceptor(Options.Create(tandem ?? new TandemOptions()))).Options);
        public static async Task<Database> Create()
        {
            var connection = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SUPPORT_TEST_POSTGRES")) {
                Database = $"support_test_{Guid.NewGuid():N}", Pooling = false
            };
            var fixture = new Database(connection.ConnectionString);
            await using var db = fixture.Context();
            await db.Database.MigrateAsync();
            return fixture;
        }
        public async ValueTask DisposeAsync()
        {
            await using var db = Context();
            await db.Database.EnsureDeletedAsync();
        }
    }
}
