using System.Reflection;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using NeoBanking.Api.Auth;
using NeoBanking.Api.Controllers;
using NeoBanking.Api.Support;
using NeoBanking.Application.Security;
using NeoBanking.Domain.Entities;
using NeoBanking.Infrastructure.Persistence;
using Npgsql;
using Xunit;

namespace NeoBanking.Api.Tests;

/// <summary>"Request account closure" only files a support ticket; it never changes the user.</summary>
public sealed class SupportAccountClosureTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    [Fact]
    public void EndpointUsesUserPolicyAndSensitiveRateLimit()
    {
        var action = typeof(MobileSupportTicketsController).GetMethod(nameof(MobileSupportTicketsController.RequestAccountClosure))!;
        Assert.Equal(AuthorizationPolicyNames.User, action.GetCustomAttribute<AuthorizeAttribute>()?.Policy);
        Assert.Equal(RateLimitPolicies.PeerSensitive, action.GetCustomAttribute<EnableRateLimitingAttribute>()?.PolicyName);
    }

    [Fact]
    public async Task NewRequestCreatesTicketWithFixedTextAndLeavesUserUntouched()
    {
        await using var db = MobileIdentityTestSupport.CreateDatabase();
        var user = await UserNicknameTests.AddUser(db, Guid.NewGuid());
        var before = await db.Users.AsNoTracking().SingleAsync(x => x.Id == user.Id);
        var id = Guid.NewGuid();

        var response = await Controller(db, user).RequestAccountClosure(new(id), Ct);

        var detail = Assert.IsType<SupportTicketDetail>(Assert.IsType<CreatedAtActionResult>(response.Result).Value);
        Assert.Equal(id, detail.Ticket.Id);
        Assert.Equal(MobileSupportTicketsController.AccountClosureSubject, detail.Ticket.Subject);
        Assert.Equal(MobileSupportTicketsController.AccountClosureBody, Assert.Single(detail.Messages).Body);
        var ticket = await db.SupportTickets.SingleAsync();
        Assert.Equal(SupportTicketKinds.AccountClosure, ticket.Kind);
        Assert.Equal(user.Id, ticket.UserId);
        Assert.Equal(user.CompanyInstallationId, ticket.CompanyInstallationId);
        var after = await db.Users.AsNoTracking().SingleAsync(x => x.Id == user.Id);
        Assert.Equal(before.Status, after.Status);
        Assert.Equal(before.LockedAt, after.LockedAt);
    }

    [Fact]
    public async Task RepeatedCallReturnsTheSameOpenTicket_EvenWithANewRequestId()
    {
        await using var db = MobileIdentityTestSupport.CreateDatabase();
        var user = await UserNicknameTests.AddUser(db, Guid.NewGuid());
        var controller = Controller(db, user);
        var first = Assert.IsType<SupportTicketDetail>(Assert.IsType<CreatedAtActionResult>(
            (await controller.RequestAccountClosure(new(Guid.NewGuid()), Ct)).Result).Value);

        var again = Assert.IsType<SupportTicketDetail>(Assert.IsType<OkObjectResult>(
            (await controller.RequestAccountClosure(new(Guid.NewGuid()), Ct)).Result).Value);

        Assert.Equal(first.Ticket.Id, again.Ticket.Id);
        Assert.Single(await db.SupportTickets.ToListAsync());
    }

    [Fact]
    public async Task EmptyRequestIdIsRejected()
    {
        await using var db = MobileIdentityTestSupport.CreateDatabase();
        var user = await UserNicknameTests.AddUser(db, Guid.NewGuid());
        Assert.IsType<BadRequestObjectResult>((await Controller(db, user).RequestAccountClosure(new(Guid.Empty), Ct)).Result);
        Assert.Empty(await db.SupportTickets.ToListAsync());
    }

    [Fact]
    public async Task UsersAndCompaniesAreIsolated_AndAForeignRequestIdDoesNotLeak()
    {
        await using var db = MobileIdentityTestSupport.CreateDatabase();
        var company = Guid.NewGuid();
        var owner = await UserNicknameTests.AddUser(db, company);
        var sameCompany = await UserNicknameTests.AddUser(db, company);
        var otherCompany = await UserNicknameTests.AddUser(db, Guid.NewGuid());
        var id = Guid.NewGuid();
        await Controller(db, owner).RequestAccountClosure(new(id), Ct);

        // Each member gets their own ticket, never the owner's.
        var mine = Assert.IsType<SupportTicketDetail>(Assert.IsType<CreatedAtActionResult>(
            (await Controller(db, sameCompany).RequestAccountClosure(new(Guid.NewGuid()), Ct)).Result).Value);
        Assert.NotEqual(id, mine.Ticket.Id);
        Assert.IsType<CreatedAtActionResult>((await Controller(db, otherCompany).RequestAccountClosure(new(Guid.NewGuid()), Ct)).Result);
        Assert.Equal(3, await db.SupportTickets.CountAsync());

        // Replaying the owner's id as someone with no open ticket is refused without revealing it.
        var stranger = await UserNicknameTests.AddUser(db, company);
        var replay = await Controller(db, stranger).RequestAccountClosure(new(id), Ct);
        Assert.IsType<ConflictObjectResult>(replay.Result);
        Assert.Equal(3, await db.SupportTickets.CountAsync());
    }

    [Fact]
    public async Task AfterSupportResolvesIt_ANewRequestCreatesANewTicket()
    {
        await using var db = MobileIdentityTestSupport.CreateDatabase();
        var user = await UserNicknameTests.AddUser(db, Guid.NewGuid());
        var controller = Controller(db, user);
        var first = Assert.IsType<SupportTicketDetail>(Assert.IsType<CreatedAtActionResult>(
            (await controller.RequestAccountClosure(new(Guid.NewGuid()), Ct)).Result).Value);
        var ticket = await db.SupportTickets.SingleAsync();
        ticket.Status = SupportTicketStatuses.Resolved;
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var second = Assert.IsType<SupportTicketDetail>(Assert.IsType<CreatedAtActionResult>(
            (await controller.RequestAccountClosure(new(Guid.NewGuid()), Ct)).Result).Value);

        Assert.NotEqual(first.Ticket.Id, second.Ticket.Id);
        Assert.Equal(2, await db.SupportTickets.CountAsync());
    }

    [SupportDatabaseFact]
    public async Task Postgres_OneOpenClosurePerMember_RaceReturnsTheExistingTicket_AndReopenConflicts()
    {
        await using var fixture = await Database.Create();
        await using var db = fixture.Context();
        var user = await SeedUser(db);
        var controller = Controller(db, user);
        var first = Assert.IsType<SupportTicketDetail>(Assert.IsType<CreatedAtActionResult>(
            (await controller.RequestAccountClosure(new(Guid.NewGuid()), Ct)).Result).Value);

        // A second request from a stale screen: the open-ticket lookup is bypassed by a concurrent writer.
        await using var racing = fixture.Context();
        racing.SupportTickets.Add(new SupportTicket {
            CompanyInstallationId = user.CompanyInstallationId, UserId = user.Id, Subject = "x",
            Kind = SupportTicketKinds.AccountClosure });
        await Assert.ThrowsAsync<DbUpdateException>(() => racing.SaveChangesAsync());

        // Resolve, file a new one, then a customer reply on the old one would create a second open request.
        db.ChangeTracker.Clear();
        var old = await db.SupportTickets.SingleAsync();
        old.Status = SupportTicketStatuses.Resolved;
        old.Revision = Guid.NewGuid();
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var second = Assert.IsType<SupportTicketDetail>(Assert.IsType<CreatedAtActionResult>(
            (await controller.RequestAccountClosure(new(Guid.NewGuid()), Ct)).Result).Value);
        Assert.NotEqual(first.Ticket.Id, second.Ticket.Id);
        db.ChangeTracker.Clear();
        var resolved = await db.SupportTickets.AsNoTracking().SingleAsync(x => x.Id == first.Ticket.Id);

        var reopen = await controller.Reply(first.Ticket.Id, new("Still here", resolved.Revision), Ct);

        Assert.IsType<ConflictObjectResult>(reopen.Result);
        db.ChangeTracker.Clear();
        Assert.Equal("resolved", (await db.SupportTickets.SingleAsync(x => x.Id == first.Ticket.Id)).Status);
    }

    private static MobileSupportTicketsController Controller(NeoBankingDbContext db, ApplicationUser user) =>
        new(db)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext {
                User = new ClaimsPrincipal(new ClaimsIdentity([
                    new Claim("company_installation_id", user.CompanyInstallationId.ToString()),
                    new Claim("local_user_id", user.Id.ToString())
                ], "test"))
            }}
        };

    private static async Task<ApplicationUser> SeedUser(NeoBankingDbContext db)
    {
        var company = new CompanyInstallation { Slug = Guid.NewGuid().ToString(), DisplayName = "Closure test", LegalName = "Closure test" };
        db.CompanyInstallations.Add(company);
        var email = $"{Guid.NewGuid()}@example.test";
        var user = new ApplicationUser { CompanyInstallationId = company.Id, Email = email, EmailNormalized = email.ToUpperInvariant(), DisplayName = "Test customer" };
        db.Users.Add(user);
        await db.SaveChangesAsync();
        return user;
    }

    // A fresh, disposable database per test. Never uses the application's configured database.
    private sealed class Database(string connectionString) : IAsyncDisposable
    {
        public NeoBankingDbContext Context() => new(new DbContextOptionsBuilder<NeoBankingDbContext>().UseNpgsql(connectionString).Options);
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
