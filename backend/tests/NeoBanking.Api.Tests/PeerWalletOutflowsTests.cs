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

/// <summary>Member transfers and requests fail closed on the live wallet-outflows setting.</summary>
public class PeerWalletOutflowsTests
{
    [Theory]
    [InlineData("false", 409, "peer.send.outflows_disabled")]
    [InlineData("missing", 503, "peer.send.outflow_check_unavailable")]
    [InlineData("throws", 503, "peer.send.outflow_check_unavailable")]
    public async Task Send_FailsClosed_BeforeAnyMoneyMoves(string setting, int status, string code)
    {
        await using var db = MobileIdentityTestSupport.CreateDatabase();
        var (sender, recipient, service, proxy) = await Arrange(db, setting);

        var result = await service.SendAsync(sender.CompanyInstallationId, sender.Id,
            new PeerSendRequestDto { RecipientUserId = recipient.Id.ToString(), Amount = 5, Currency = "USD", ConfirmationMethod = "biometric" },
            default);

        Assert.False(result.IsSuccess);
        Assert.Equal(status, result.Error!.StatusCode);
        Assert.Equal(code, result.Error.Code);
        Assert.DoesNotContain(proxy.Calls, call => call.Path.StartsWith("/api/v2/transfers/user-to-master", StringComparison.Ordinal));
        Assert.Empty(await db.PeerTransfers.ToListAsync());
    }

    [Theory]
    [InlineData("false", 409)]
    [InlineData("missing", 503)]
    [InlineData("throws", 503)]
    public async Task RequestMoney_FailsClosed_AndStoresNothing(string setting, int status)
    {
        await using var db = MobileIdentityTestSupport.CreateDatabase();
        var (requester, payer, service, _) = await Arrange(db, setting);

        var result = await service.RequestMoneyAsync(requester.CompanyInstallationId, requester.Id,
            new PeerRequestMoneyDto { FromUserId = payer.Id.ToString(), Amount = 5, Currency = "USD" }, default);

        Assert.False(result.IsSuccess);
        Assert.Equal(status, result.Error!.StatusCode);
        Assert.Empty(await db.PeerPaymentRequests.ToListAsync());
    }

    [Fact]
    public async Task RequestMoney_Succeeds_WhenOutflowsAreEnabled()
    {
        await using var db = MobileIdentityTestSupport.CreateDatabase();
        var (requester, payer, service, _) = await Arrange(db, "true");

        var result = await service.RequestMoneyAsync(requester.CompanyInstallationId, requester.Id,
            new PeerRequestMoneyDto { FromUserId = payer.Id.ToString(), Amount = 5, Currency = "USD" }, default);

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Single(await db.PeerPaymentRequests.ToListAsync());
    }

    [Fact]
    public async Task Send_RequiresOutflowsOnTheDebitLeg_AndMapsProviderRefusal()
    {
        await using var db = MobileIdentityTestSupport.CreateDatabase();
        var (sender, recipient, service, proxy) = await Arrange(db, "true");
        proxy.DebitRefusal = """{"errorCode":"WHITELABEL_WALLET_OUTFLOWS_DISABLED"}""";

        var result = await service.SendAsync(sender.CompanyInstallationId, sender.Id,
            new PeerSendRequestDto { RecipientUserId = recipient.Id.ToString(), Amount = 5, Currency = "USD", ConfirmationMethod = "biometric" },
            default);

        var debit = Assert.Single(proxy.Calls, call => call.Path == "/api/v2/transfers/user-to-master");
        Assert.True(JsonSerializer.SerializeToElement(debit.Body).GetProperty("RequireWalletOutflowsEnabled").GetBoolean());
        Assert.Equal(409, result.Error!.StatusCode);
        Assert.Equal("peer.send.outflows_disabled", result.Error.Code);
    }

    private static async Task<(ApplicationUser First, ApplicationUser Second, PeerTransferService Service, OutflowProxy Proxy)> Arrange(
        NeoBankingDbContext db, string setting)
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
        var proxy = new OutflowProxy(setting);
        var service = new PeerTransferService(db, proxy, new PasswordHasher<ApplicationUser>(),
            new PushNotificationOutbox(db), NullLogger<PeerTransferService>.Instance);
        return (first, second, service, proxy);
    }

    private sealed class OutflowProxy(string setting) : IProxyHoppaRequestUseCase
    {
        public List<(string Path, object? Body)> Calls { get; } = [];
        public string? DebitRefusal { get; set; }

        public Task<ApplicationResult<JsonElement?>> ExecuteAsync<T>(ProxyHoppaRequestCommand<T> command, CancellationToken cancellationToken)
        {
            Calls.Add((command.UpstreamPath, command.Request));
            if (command.UpstreamPath == "/api/v2/transfers/capabilities")
            {
                return setting switch
                {
                    "throws" => throw new HttpRequestException("platform unreachable"),
                    "missing" => Task.FromResult(ApplicationResult<JsonElement?>.Success(JsonSerializer.SerializeToElement(new { }))),
                    _ => Task.FromResult(ApplicationResult<JsonElement?>.Success(
                        JsonSerializer.SerializeToElement(new { walletOutflowsEnabled = setting == "true" })))
                };
            }
            if (command.UpstreamPath.StartsWith("/api/v2/payments/mandates", StringComparison.Ordinal))
            {
                // A valid active mandate already exists, so no temporary one is created.
                return Task.FromResult(ApplicationResult<JsonElement?>.Success(JsonSerializer.SerializeToElement(new
                {
                    total = 1,
                    mandates = new[] { new { id = 700, userId = 101, currency = "USD", status = "ACTIVE", maxAmount = "1000000" } }
                })));
            }
            if (command.UpstreamPath == "/api/v2/transfers/user-to-master" && DebitRefusal is not null)
            {
                return Task.FromResult(ApplicationResult<JsonElement?>.Failure(
                    new ApplicationError("hoppa.forbidden", "Forbidden", StatusCodes.Status403Forbidden, DebitRefusal)));
            }
            return Task.FromResult(ApplicationResult<JsonElement?>.Success(JsonSerializer.SerializeToElement(
                new { id = "t-1", status = "COMPLETED" })));
        }
    }
}
