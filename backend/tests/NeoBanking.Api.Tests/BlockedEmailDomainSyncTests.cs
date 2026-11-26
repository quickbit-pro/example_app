using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NeoBanking.Api.Auth;
using NeoBanking.Application.Common;
using NeoBanking.Application.Interfaces;
using NeoBanking.Domain.Entities;
using NeoBanking.Infrastructure.Email;
using NeoBanking.Infrastructure.Persistence;
using Xunit;

namespace NeoBanking.Api.Tests;

// The synced list is process-wide; these tests only use domains no other test mentions.
public sealed class BlockedEmailDomainSyncTests
{
    [Fact]
    public async Task Sync_CopiesThePlatformListIntoTheDatabaseAndBlocksSignups()
    {
        await using var db = CreateDatabase();
        db.BlockedEmailDomains.Add(new BlockedEmailDomain { Domain = "dropped.sync-test.example" });
        await db.SaveChangesAsync();
        var platform = new Platform("""{"success":true,"data":{"count":3,"domains":["Kept.Sync-Test.example","not a domain",7,"added.sync-test.example"]}}""");

        var count = await BlockedEmailDomainSync.SyncAsync(db, platform, default);

        Assert.Equal(2, count);
        Assert.Equal(BlockedEmailDomainSync.UpstreamPath, platform.Path);
        Assert.Equal(["added.sync-test.example", "kept.sync-test.example"],
            await db.BlockedEmailDomains.Select(row => row.Domain).OrderBy(domain => domain).ToListAsync());
        Assert.True(BlockedEmailDomains.IsBlocked("someone@added.sync-test.example", new EmailOptions()));
        Assert.True(BlockedEmailDomains.IsBlocked("someone@mx.kept.sync-test.example", new EmailOptions()));
        Assert.False(BlockedEmailDomains.IsBlocked("someone@dropped.sync-test.example", new EmailOptions()));
        Assert.False(BlockedEmailDomains.IsBlocked("someone@added.sync-test.example",
            new EmailOptions { BlockDisposableSignupDomains = false }));
        Assert.True(BlockedEmailDomains.IsBlocked("someone@mailinator.com", new EmailOptions()));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("""{"success":true,"data":{"count":0,"domains":[]}}""")]
    [InlineData("""{"success":false}""")]
    [InlineData("""[]""")]
    public async Task Sync_KeepsTheStoredListWhenThePlatformFailsOrSendsNothing(string? body)
    {
        await using var db = CreateDatabase();
        db.BlockedEmailDomains.Add(new BlockedEmailDomain { Domain = "stays.sync-keep.example" });
        await db.SaveChangesAsync();
        await BlockedEmailDomainSync.LoadStoredAsync(db, new Platform(null), default);

        Assert.Null(await BlockedEmailDomainSync.SyncAsync(db, new Platform(body), default));

        Assert.Equal("stays.sync-keep.example", (await db.BlockedEmailDomains.SingleAsync()).Domain);
        Assert.True(BlockedEmailDomains.IsBlocked("someone@stays.sync-keep.example", new EmailOptions()));
    }

    private static NeoBankingDbContext CreateDatabase() => new(
        new DbContextOptionsBuilder<NeoBankingDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private sealed class Platform(string? body) : IHoppaClient
    {
        public string? Path;

        public Task<ApplicationResult<TResponse>> SendAsync<TRequest, TResponse>(HoppaRequest<TRequest> request, CancellationToken cancellationToken)
        {
            Path = request.Path;
            return Task.FromResult(body is null
                ? ApplicationResult<TResponse>.Failure(new ApplicationError("test.failure", "Unavailable", 503))
                : ApplicationResult<TResponse>.Success(JsonSerializer.Deserialize<TResponse>(body)!));
        }
    }
}
