using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NeoBanking.Api.Notifications;
using NeoBanking.Api.Peer;
using NeoBanking.Application.Common;
using NeoBanking.Application.DTOs.Peer;
using NeoBanking.Application.UseCases.Hoppa;
using NeoBanking.Domain.Entities;
using NeoBanking.Domain.Identity;
using NeoBanking.Infrastructure.Persistence;
using Xunit;

namespace NeoBanking.Api.Tests;

/// <summary>Member payments authorize the debit with a mandate before user-to-master and clean up afterwards.</summary>
public class PeerPaymentMandateTests
{
    private const string MandateRejection =
        """{"code":"UNAUTHORIZED_TRANSFER","message":"Active payment mandate for user not found or not for this merchant."}""";

    [Fact]
    public async Task Send_CreatesBoundedOneTimeMandateBeforeDebit_AndRevokesIt()
    {
        await using var db = MobileIdentityTestSupport.CreateDatabase();
        var (sender, recipient, service, proxy) = await Arrange(db);
        proxy.HasMandate = false;

        var result = await Send(service, sender, recipient);

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal(new[] { "/api/v2/transfers/capabilities", "/api/v2/payments/mandates", "/api/v2/payments/mandates",
            "/api/v2/transfers/user-to-master", "/api/v2/transfers/master-to-user",
            "/api/v2/payments/mandates/701/revoke" }, proxy.Paths);
        var payload = proxy.CreatedMandate;
        Assert.Equal(101, payload.GetProperty("UserId").GetInt32());
        Assert.Equal("5.00", payload.GetProperty("MaxAmount").GetString());
        Assert.Equal("USD", payload.GetProperty("Currency").GetString());
        Assert.Equal("ONE_TIME", payload.GetProperty("Frequency").GetString());
        Assert.InRange(payload.GetProperty("EndDate").GetDateTimeOffset(),
            DateTimeOffset.UtcNow.AddMinutes(9), DateTimeOffset.UtcNow.AddMinutes(11));
        Assert.StartsWith("p2p_", payload.GetProperty("ExternalReferenceId").GetString());
    }

    [Fact]
    public async Task Send_ReusesExistingMandate_AndRevokesNothing()
    {
        await using var db = MobileIdentityTestSupport.CreateDatabase();
        var (sender, recipient, service, proxy) = await Arrange(db);

        Assert.True((await Send(service, sender, recipient)).IsSuccess);

        Assert.DoesNotContain(proxy.Paths, path => path.EndsWith("/revoke", StringComparison.Ordinal));
        Assert.Single(proxy.Paths, path => path == "/api/v2/payments/mandates");
    }

    [Fact]
    public async Task Send_RefusesExistingMandateBelowAmount_AndMovesNoMoney()
    {
        await using var db = MobileIdentityTestSupport.CreateDatabase();
        var (sender, recipient, service, proxy) = await Arrange(db);
        proxy.ExistingMaxAmount = "1";

        var result = await Send(service, sender, recipient);

        Assert.Equal(422, result.Error!.StatusCode);
        Assert.DoesNotContain(proxy.Paths, path => path.StartsWith("/api/v2/transfers/user-to-master", StringComparison.Ordinal));
        Assert.Empty(await db.PeerTransfers.ToListAsync());
    }

    [Theory]
    [InlineData("lookup")]
    [InlineData("create")]
    public async Task MandateFailure_SubmitsNoTransfer_AndStoresNothing(string failure)
    {
        await using var db = MobileIdentityTestSupport.CreateDatabase();
        var (sender, recipient, service, proxy) = await Arrange(db);
        proxy.HasMandate = false;
        proxy.MandateFailure = failure;

        var result = await Send(service, sender, recipient);

        Assert.False(result.IsSuccess);
        Assert.DoesNotContain(proxy.Paths, path => path.StartsWith("/api/v2/transfers/user-to-master", StringComparison.Ordinal));
        Assert.Empty(await db.PeerTransfers.ToListAsync());
    }

    [Fact]
    public async Task TemporaryMandate_IsRevokedEvenWhenDebitFails()
    {
        await using var db = MobileIdentityTestSupport.CreateDatabase();
        var (sender, recipient, service, proxy) = await Arrange(db);
        proxy.HasMandate = false;
        proxy.DebitFailure = new ApplicationError("hoppa.error", "Insufficient balance", 422, """{"message":"Insufficient balance"}""");

        var result = await Send(service, sender, recipient);

        Assert.False(result.IsSuccess);
        Assert.EndsWith("/701/revoke", proxy.Paths.Last());
        Assert.Equal("failed", (await db.PeerTransfers.SingleAsync()).Status);
    }

    [Fact]
    public async Task MissingMandateRejection_MapsTo422_AndReleasesTemporaryMandate()
    {
        await using var db = MobileIdentityTestSupport.CreateDatabase();
        var (sender, recipient, service, proxy) = await Arrange(db);
        proxy.HasMandate = false;
        proxy.DebitFailure = new ApplicationError("hoppa.unauthorized", "Unauthorized", StatusCodes.Status401Unauthorized, MandateRejection);

        var result = await Send(service, sender, recipient);

        Assert.Equal("peer.send.mandate_required", result.Error!.Code);
        Assert.Equal(422, result.Error.StatusCode);
        Assert.EndsWith("/701/revoke", proxy.Paths.Last());
    }

    [Theory]
    [InlineData(401, """{"code":"UNAUTHORIZED_TRANSFER","message":"Other rejection"}""")]
    [InlineData(502, MandateRejection)]
    public async Task OtherRejections_AreNotMappedToMandateRequired(int status, string detail)
    {
        await using var db = MobileIdentityTestSupport.CreateDatabase();
        var (sender, recipient, service, proxy) = await Arrange(db);
        proxy.DebitFailure = new ApplicationError("hoppa.error", "Rejected", status, detail);

        var result = await Send(service, sender, recipient);

        Assert.False(result.IsSuccess);
        Assert.NotEqual("peer.send.mandate_required", result.Error!.Code);
    }

    [Fact]
    public async Task PayingARequest_AuthorizesBeforeDebit()
    {
        await using var db = MobileIdentityTestSupport.CreateDatabase();
        var (payer, requester, service, proxy) = await Arrange(db);
        proxy.HasMandate = false;
        var created = await service.RequestMoneyAsync(requester.CompanyInstallationId, requester.Id,
            new PeerRequestMoneyDto { FromUserId = payer.Id.ToString(), Amount = 5, Currency = "USD" }, default);
        Assert.True(created.IsSuccess, created.Error?.Message);

        var result = await service.RespondAsync(payer.CompanyInstallationId, payer.Id, Guid.Parse(created.Value!.Id),
            new PeerRespondRequestDto { Action = "accept", ConfirmationMethod = "biometric" }, default);

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.True(proxy.Paths.IndexOf("/api/v2/payments/mandates/701/revoke") >
                    proxy.Paths.IndexOf("/api/v2/transfers/user-to-master"));
        Assert.True(proxy.Paths.IndexOf("/api/v2/transfers/user-to-master") >
                    proxy.Paths.LastIndexOf("/api/v2/payments/mandates"));
    }

    private static Task<ApplicationResult<PeerTransferDto>> Send(PeerTransferService service, ApplicationUser sender, ApplicationUser recipient) =>
        service.SendAsync(sender.CompanyInstallationId, sender.Id,
            new PeerSendRequestDto { RecipientUserId = recipient.Id.ToString(), Amount = 5, Currency = "USD", ConfirmationMethod = "biometric" },
            default);

    private static async Task<(ApplicationUser First, ApplicationUser Second, PeerTransferService Service, MandateProxy Proxy)> Arrange(
        NeoBankingDbContext db)
    {
        var first = await MobileIdentityTestSupport.SeedUserAsync(db);
        var second = await UserNicknameTests.AddUser(db, first.CompanyInstallationId);
        foreach (var (user, providerId) in new[] { (first, "101"), (second, "102") })
        {
            db.ProviderMappings.Add(new()
            {
                CompanyInstallationId = user.CompanyInstallationId, InternalEntityType = "user",
                InternalEntityId = user.Id, Provider = "hoppa", ProviderEntityType = "user", ProviderEntityId = providerId
            });
        }
        await db.SaveChangesAsync();
        var proxy = new MandateProxy();
        var service = new PeerTransferService(db, proxy, new PasswordHasher<ApplicationUser>(),
            new PushNotificationOutbox(db), NullLogger<PeerTransferService>.Instance);
        return (first, second, service, proxy);
    }

    private sealed class MandateProxy : IProxyHoppaRequestUseCase
    {
        public List<string> Paths { get; } = [];
        public bool HasMandate { get; set; } = true;
        public string ExistingMaxAmount { get; set; } = "1000000";
        public string? MandateFailure { get; set; }
        public ApplicationError? DebitFailure { get; set; }
        public JsonElement CreatedMandate { get; private set; }

        public Task<ApplicationResult<JsonElement?>> ExecuteAsync<T>(ProxyHoppaRequestCommand<T> command, CancellationToken cancellationToken)
        {
            Paths.Add(command.UpstreamPath);
            if (command.UpstreamPath == "/api/v2/transfers/capabilities")
                return Ok(new { walletOutflowsEnabled = true });
            if (command.UpstreamPath.StartsWith("/api/v2/payments/mandates", StringComparison.Ordinal))
            {
                if (command.Method == HttpMethod.Get)
                {
                    if (MandateFailure == "lookup") return Fail();
                    return Ok(new
                    {
                        total = HasMandate ? 1 : 0,
                        mandates = HasMandate
                            ? new[] { new { id = 700, userId = 101, currency = "USD", status = "ACTIVE", maxAmount = ExistingMaxAmount } }
                            : []
                    });
                }
                if (command.Method == HttpMethod.Post)
                {
                    if (MandateFailure == "create") return Fail();
                    CreatedMandate = JsonSerializer.SerializeToElement(command.Request);
                    return Ok(new
                    {
                        id = 701, userId = 101, currency = "USD", status = "ACTIVE",
                        maxAmount = CreatedMandate.GetProperty("MaxAmount").GetString(),
                        frequency = "ONE_TIME", endDate = CreatedMandate.GetProperty("EndDate").GetString()
                    });
                }
                return Ok(new { id = 701, status = "REVOKED" });
            }
            if (command.UpstreamPath == "/api/v2/transfers/user-to-master" && DebitFailure is not null)
                return Task.FromResult(ApplicationResult<JsonElement?>.Failure(DebitFailure));
            return Ok(new { id = "t-1", status = "COMPLETED" });
        }

        private static Task<ApplicationResult<JsonElement?>> Ok(object value) =>
            Task.FromResult(ApplicationResult<JsonElement?>.Success(JsonSerializer.SerializeToElement(value)));

        private static Task<ApplicationResult<JsonElement?>> Fail() =>
            Task.FromResult(ApplicationResult<JsonElement?>.Failure(new ApplicationError("unavailable", "Unavailable", 502)));
    }
}
