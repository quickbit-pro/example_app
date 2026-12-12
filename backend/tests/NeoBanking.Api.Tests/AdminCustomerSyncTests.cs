using System.Text.Json;
using System.Text;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using NeoBanking.Api.Controllers;
using NeoBanking.Api.Notifications;
using NeoBanking.Infrastructure.Hoppa;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NeoBanking.Application.Common;
using NeoBanking.Application.Interfaces;
using NeoBanking.Domain.Entities;
using NeoBanking.Infrastructure.Admin;
using NeoBanking.Infrastructure.Persistence;
using Xunit;

namespace NeoBanking.Api.Tests;

public sealed class AdminCustomerSyncTests
{
    [Fact]
    public async Task WorkerCachesCustomers_ThenRefreshesOnlyChangedOrExpiredCustomers()
    {
        await using var db = Database();
        var (company, first) = await Seed(db);
        var second = await AddUser(db, company, "202");
        var clock = new TestClock();
        var hoppa = new FakeHoppa();
        var service = Service(db, hoppa, clock);
        await service.SyncCompanyAsync(company, default);
        Assert.Equal(2, hoppa.CardCalls);
        Assert.Equal(0, hoppa.DiscoveryCalls);

        clock.Advance(1);
        // A new scope/restart still uses the persisted per-customer cache.
        db.ChangeTracker.Clear();
        await Service(db, hoppa, clock).SyncCompanyAsync(company, default);
        Assert.Equal(2, hoppa.CardCalls);
        Assert.Equal(0, hoppa.DiscoveryCalls);

        var changed = await db.AdminCustomerSnapshots.SingleAsync(s => s.UserId == first);
        changed.SyncRequestedAt = clock.GetUtcNow();
        await db.SaveChangesAsync();
        await service.SyncCompanyAsync(company, default);
        Assert.Equal(3, hoppa.CardCalls);
        Assert.Equal(clock.GetUtcNow(), changed.LastSyncAttemptAt);
        Assert.NotEqual(clock.GetUtcNow(), (await db.AdminCustomerSnapshots.SingleAsync(s => s.UserId == second)).LastSyncAttemptAt);

        clock.Advance(15);
        await service.SyncCompanyAsync(company, default);
        Assert.Equal(5, hoppa.CardCalls);
        Assert.Equal(0, hoppa.DiscoveryCalls);
    }

    [Theory]
    [InlineData(429)]
    [InlineData(503)]
    public async Task FailuresKeepGoodData_AndBackOffDespiteManualRefreshAndDirtyEvents(int status)
    {
        await using var db = Database();
        var (company, user) = await Seed(db);
        var clock = new TestClock();
        var hoppa = new FakeHoppa();
        var service = Service(db, hoppa, clock);
        await service.SyncCustomerAsync(company, user, default);
        var snapshot = await db.AdminCustomerSnapshots.SingleAsync();
        var cards = snapshot.CardSummaryJson;
        var ledger = await db.AdminTransactions.CountAsync();
        var inflow = snapshot.TransactionInflow30dJson;
        var balances = snapshot.BalanceSummaryJson;
        var accounts = snapshot.AccountSummaryJson;
        var lastSuccess = snapshot.LastSyncedAt;
        Assert.Equal(1, snapshot.TotalCardCount);

        clock.Advance(1);
        hoppa.FailureStatus = status;
        await service.SyncCustomerAsync(company, user, default);
        Assert.Equal(cards, snapshot.CardSummaryJson);
        Assert.Equal(inflow, snapshot.TransactionInflow30dJson);
        Assert.Equal(accounts, snapshot.AccountSummaryJson);
        Assert.Equal(balances, snapshot.BalanceSummaryJson);
        Assert.Equal(ledger, await db.AdminTransactions.CountAsync());
        Assert.Equal(1, snapshot.TotalCardCount);
        Assert.Equal(lastSuccess, snapshot.LastSyncedAt);
        Assert.Equal(clock.GetUtcNow().AddMinutes(2), snapshot.NextSyncAt);
        var calls = hoppa.CardCalls;
        snapshot.SyncRequestedAt = clock.GetUtcNow().AddSeconds(1);
        await db.SaveChangesAsync();
        clock.Advance(1);
        await service.SyncCustomerAsync(company, user, default);
        await service.SyncCompanyAsync(company, default);
        Assert.Equal(calls, hoppa.CardCalls);

        clock.Advance(1);
        await service.SyncCompanyAsync(company, default);
        Assert.Equal(calls + 1, hoppa.CardCalls);
        Assert.Equal(clock.GetUtcNow().AddMinutes(4), snapshot.NextSyncAt);
        Assert.Equal(2, snapshot.ConsecutiveSyncFailures);

        clock.Advance(4);
        hoppa.FailureStatus = null;
        await service.SyncCompanyAsync(company, default);
        Assert.Equal(0, snapshot.ConsecutiveSyncFailures);
        Assert.Null(snapshot.LastSyncError);
        Assert.Equal(clock.GetUtcNow().AddMinutes(15), snapshot.NextSyncAt);
    }

    [Fact]
    public async Task ManualRefreshBypassesFreshCache_ButCannotReadAnotherCompany()
    {
        await using var db = Database();
        var (company, user) = await Seed(db);
        var clock = new TestClock();
        var hoppa = new FakeHoppa();
        var service = Service(db, hoppa, clock);
        await service.SyncCustomerAsync(company, user, default);
        clock.Advance(1);
        await service.SyncCustomerAsync(company, user, default);
        Assert.Equal(2, hoppa.CardCalls);
        Assert.False(await service.SyncCustomerAsync(Guid.NewGuid(), user, default));
        Assert.Equal(2, hoppa.CardCalls);
    }

    [Fact]
    public async Task ConcurrentRefreshesShareOneFetch_AndEventDuringFetchIsNotLost()
    {
        var options = new DbContextOptionsBuilder<NeoBankingDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var firstDb = new NeoBankingDbContext(options);
        var (company, user) = await Seed(firstDb);
        var clock = new TestClock();
        var hoppa = new FakeHoppa();
        await Service(firstDb, hoppa, clock).SyncCustomerAsync(company, user, default);
        clock.Advance(1);
        hoppa.Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        hoppa.Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var first = Service(firstDb, hoppa, clock).SyncCustomerAsync(company, user, timeout.Token);
        await hoppa.Started.Task.WaitAsync(timeout.Token);
        clock.Advance(1); // second request arrives after the first fetch started
        await using var secondDb = new NeoBankingDbContext(options);
        var second = Service(secondDb, hoppa, clock).SyncCustomerAsync(company, user, timeout.Token);
        await using (var eventDb = new NeoBankingDbContext(options))
        {
            var snapshot = await eventDb.AdminCustomerSnapshots.SingleAsync();
            snapshot.SyncRequestedAt = clock.GetUtcNow().AddSeconds(1);
            await eventDb.SaveChangesAsync();
        }
        hoppa.Release.SetResult();
        await Task.WhenAll(first, second);
        Assert.Equal(2, hoppa.CardCalls); // initial fetch plus the shared refresh
        clock.Advance(1);
        await Service(secondDb, hoppa, clock).SyncCompanyAsync(company, default);
        Assert.Equal(3, hoppa.CardCalls);
    }

    [Fact]
    public async Task CancellationDoesNotEraseCacheOrRecordFailure()
    {
        await using var db = Database();
        var (company, user) = await Seed(db);
        var hoppa = new FakeHoppa();
        var clock = new TestClock();
        var service = Service(db, hoppa, clock);
        await service.SyncCustomerAsync(company, user, default);
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.SyncCustomerAsync(company, user, canceled.Token));
        Assert.Equal(1, hoppa.CardCalls);
        Assert.Equal(0, (await db.AdminCustomerSnapshots.SingleAsync()).ConsecutiveSyncFailures);
    }

    [Fact]
    public async Task CustomerWithoutBudgetsStillProjectsBankAccounts()
    {
        await using var db = Database();
        var (company, user) = await Seed(db);
        var hoppa = new FakeHoppa { MissingBudgets = true };
        await Service(db, hoppa, new TestClock()).SyncCustomerAsync(company, user, default);
        var snapshot = await db.AdminCustomerSnapshots.SingleAsync();
        Assert.Equal(1, snapshot.AccountCount);
        Assert.Contains("EUR", snapshot.BalanceSummaryJson);
        Assert.Null(snapshot.LastSyncError);
    }

    private const string CompanyNotEnabled =
        """{"message":"EqualsMoney is not enabled for the authenticated company","code":"NOT_FOUND","status":404}""";

    private const string CompanyNoCredentials =
        """{"message":"EqualsMoney credentials not configured","code":"NOT_FOUND","status":404}""";

    [Theory]
    [InlineData(CompanyNotEnabled)]
    [InlineData(CompanyNoCredentials)]
    public async Task CompanyLevelEqualsUnavailable_SuppressesBudgetsForOtherCustomers(string detail)
    {
        await using var db = Database();
        var (company, first) = await Seed(db);
        var second = await AddUser(db, company, "202");
        var hoppa = new FakeHoppa { MissingBudgets = true, MissingBudgetsDetail = detail };
        var service = Service(db, hoppa, new TestClock());
        await service.SyncCustomerAsync(company, first, default);
        Assert.Single(hoppa.BudgetRequests);
        await service.SyncCustomerAsync(company, second, default);
        Assert.Single(hoppa.BudgetRequests);
        // Rest of the sync is unaffected: accounts still project, no error recorded.
        var snapshot = await db.AdminCustomerSnapshots.SingleAsync(s => s.UserId == second);
        Assert.Equal(1, snapshot.AccountCount);
        Assert.Null(snapshot.LastSyncError);
    }

    [Fact]
    public async Task WithNothingSuppressed_BudgetsAreRequestedAndProjected()
    {
        // Replaces the removed local-flag test: no local flag gates budgets, only learned platform suppression.
        await using var db = Database();
        var (company, user) = await Seed(db);
        var hoppa = new FakeHoppa();
        await Service(db, hoppa, new TestClock()).SyncCustomerAsync(company, user, default);
        Assert.Single(hoppa.BudgetRequests);
        Assert.Equal(1, (await db.AdminCustomerSnapshots.SingleAsync()).AccountCount);
    }

    [Fact]
    public async Task UserLevelBudgets404_DoesNotSuppressNextCustomer()
    {
        await using var db = Database();
        var (company, first) = await Seed(db);
        var second = await AddUser(db, company, "202");
        var hoppa = new FakeHoppa { MissingBudgets = true,
            MissingBudgetsDetail = """{"message":"EqualsMoney account link not found for user 101","code":"NOT_FOUND","status":404}""" };
        var service = Service(db, hoppa, new TestClock());
        await service.SyncCustomerAsync(company, first, default);
        await service.SyncCustomerAsync(company, second, default);
        Assert.Equal(2, hoppa.BudgetRequests.Count);
    }

    private const string UserLinkMissing =
        """{"message":"EqualsMoney account link not found for user 101","code":"NOT_FOUND","status":404}""";

    [Fact]
    public async Task CustomerWithoutEqualsLink_IsNotAskedForBudgetsAgainUntilReprobe_OthersStillAre()
    {
        await using var db = Database();
        var (company, first) = await Seed(db);
        var second = await AddUser(db, company, "202");
        var clock = new TestClock();
        var hoppa = new FakeHoppa { MissingBudgets = true, MissingBudgetsDetail = UserLinkMissing };
        var service = Service(db, hoppa, clock);
        await service.SyncCustomerAsync(company, first, default);
        Assert.Single(hoppa.BudgetRequests);

        clock.Advance(11);
        await service.SyncCustomerAsync(company, first, default, bypassBudgetsSuppression: false);
        Assert.Single(hoppa.BudgetRequests); // skipped, not re-asked
        var snapshot = await db.AdminCustomerSnapshots.SingleAsync(s => s.UserId == first);
        Assert.Equal(1, snapshot.AccountCount); // accounts still projected from banking/accounts
        Assert.Contains("EUR", snapshot.BalanceSummaryJson);
        Assert.Null(snapshot.LastSyncError);

        await service.SyncCustomerAsync(company, second, default);
        Assert.Equal(2, hoppa.BudgetRequests.Count); // other customers unaffected

        clock.Advance(360);
        await service.SyncCustomerAsync(company, first, default);
        Assert.Equal(3, hoppa.BudgetRequests.Count); // re-probed after the interval
    }

    [Fact]
    public async Task CustomerLevelSuppression_ClearsWhenCustomerGetsBudgets_AndIsBypassedByForcedRefresh()
    {
        await using var db = Database();
        var (company, user) = await Seed(db);
        var clock = new TestClock();
        var hoppa = new FakeHoppa { MissingBudgets = true, MissingBudgetsDetail = UserLinkMissing };
        var service = Service(db, hoppa, clock);
        await service.SyncCustomerAsync(company, user, default);
        Assert.Single(hoppa.BudgetRequests);

        hoppa.MissingBudgets = false; // customer got an Equals account
        clock.Advance(1);
        await service.SyncCustomerAsync(company, user, default, bypassBudgetsSuppression: true);
        Assert.Equal(2, hoppa.BudgetRequests.Count); // bypass probes despite suppression, success clears it
        clock.Advance(11);
        await service.SyncCustomerAsync(company, user, default);
        Assert.Equal(3, hoppa.BudgetRequests.Count);
    }

    private const string PlatformRefusesUser =
        """{"message":"User not found in the authenticated company","code":"NOT_FOUND","status":404}""";

    private static FakeHoppa RefusingHoppa() => new()
    {
        MissingBudgets = true, MissingBudgetsDetail = PlatformRefusesUser,
        MissingAccounts = true, MissingAccountsDetail = PlatformRefusesUser
    };

    [Fact]
    public async Task PlatformRefusedCustomer_IsNotAskedForAccountsOrBudgetsAgainUntilReprobe()
    {
        await using var db = Database();
        var (company, user) = await Seed(db);
        var other = await AddUser(db, company, "202");
        var clock = new TestClock();
        var hoppa = RefusingHoppa();
        var service = Service(db, hoppa, clock);
        await service.SyncCustomerAsync(company, user, default);
        Assert.Single(hoppa.AccountRequests);
        Assert.Single(hoppa.BudgetRequests);

        clock.Advance(11);
        await service.SyncCustomerAsync(company, user, default, bypassBudgetsSuppression: false);
        Assert.Single(hoppa.AccountRequests);
        Assert.Single(hoppa.BudgetRequests);
        // Same outcome as the real 404: no error recorded.
        Assert.Null((await db.AdminCustomerSnapshots.SingleAsync(s => s.UserId == user)).LastSyncError);

        await service.SyncCustomerAsync(company, other, default);
        Assert.Equal(2, hoppa.AccountRequests.Count); // other customers unaffected
        Assert.Equal(2, hoppa.BudgetRequests.Count);

        clock.Advance(360);
        await service.SyncCustomerAsync(company, user, default);
        Assert.Equal(3, hoppa.AccountRequests.Count); // re-probed after the interval
        Assert.Equal(3, hoppa.BudgetRequests.Count);
    }

    [Fact]
    public async Task PlatformRefusedCustomer_IsProbedByChangeSignalAndExplicitRefresh()
    {
        await using var db = Database();
        var (company, user) = await Seed(db);
        var clock = new TestClock();
        var hoppa = RefusingHoppa();
        var service = Service(db, hoppa, clock);
        await service.SyncCustomerAsync(company, user, default);

        clock.Advance(11);
        await RequestSync(db, user, clock.GetUtcNow());
        await service.SyncCompanyAsync(company, default);
        Assert.Equal(2, hoppa.AccountRequests.Count);
        Assert.Equal(2, hoppa.BudgetRequests.Count);

        clock.Advance(1);
        await service.SyncCustomerAsync(company, user, default, bypassBudgetsSuppression: true);
        Assert.Equal(3, hoppa.AccountRequests.Count);
        Assert.Equal(3, hoppa.BudgetRequests.Count);

        // Still refused: the entry is re-armed, so a plain sync skips again.
        clock.Advance(1);
        await service.SyncCustomerAsync(company, user, default);
        Assert.Equal(3, hoppa.AccountRequests.Count);
        Assert.Equal(3, hoppa.BudgetRequests.Count);
    }

    [Fact]
    public async Task PlatformRefusedCustomer_EntryClearsWhenPlatformAcceptsAgain()
    {
        await using var db = Database();
        var (company, user) = await Seed(db);
        var clock = new TestClock();
        var hoppa = RefusingHoppa();
        var service = Service(db, hoppa, clock);
        await service.SyncCustomerAsync(company, user, default);

        hoppa.MissingAccounts = false;
        hoppa.MissingBudgets = false; // customer reinstated
        clock.Advance(1);
        await service.SyncCustomerAsync(company, user, default, bypassBudgetsSuppression: true);
        Assert.Equal(2, hoppa.AccountRequests.Count);
        Assert.Equal(2, hoppa.BudgetRequests.Count);

        clock.Advance(11);
        await service.SyncCustomerAsync(company, user, default); // no bypass: entry is gone, so both are asked
        Assert.Equal(3, hoppa.AccountRequests.Count);
        Assert.Equal(3, hoppa.BudgetRequests.Count);
    }

    private const string BudgetsPayload =
        """[{"budgetId":"b-1","name":"Main","status":"active","balances":[{"currency":"GBP","availableBalance":42}]}]""";

    private static async Task RequestSync(NeoBankingDbContext db, Guid user, DateTimeOffset at)
    {
        // What WebhooksController does for account.created / budget.* events.
        var snapshot = await db.AdminCustomerSnapshots.SingleAsync(s => s.UserId == user);
        snapshot.SyncRequestedAt = at;
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task ChangeSignal_BypassesCustomerSuppression_OnWorkerPass_AndClearsItWhenLinked()
    {
        await using var db = Database();
        var (company, user) = await Seed(db);
        var clock = new TestClock();
        var hoppa = new FakeHoppa { MissingBudgets = true, MissingBudgetsDetail = UserLinkMissing };
        var service = Service(db, hoppa, clock);
        await service.SyncCustomerAsync(company, user, default);
        Assert.Single(hoppa.BudgetRequests);

        // Customer gets provisioned; the webhook asks for a re-sync and the worker picks it up.
        hoppa.MissingBudgets = false;
        hoppa.BudgetsBody = BudgetsPayload;
        clock.Advance(11);
        await RequestSync(db, user, clock.GetUtcNow());
        await service.SyncCompanyAsync(company, default);
        Assert.Equal(2, hoppa.BudgetRequests.Count);
        var snapshot = await db.AdminCustomerSnapshots.SingleAsync();
        Assert.Contains("GBP", snapshot.BalanceSummaryJson);

        // Suppression is cleared: a forced non-bypass sync with no signal still probes.
        clock.Advance(1);
        await service.SyncCustomerAsync(company, user, default);
        Assert.Equal(3, hoppa.BudgetRequests.Count);
    }

    [Fact]
    public async Task ChangeSignal_WhenStillUnlinked_ProbesOnceAndReArms()
    {
        await using var db = Database();
        var (company, user) = await Seed(db);
        var clock = new TestClock();
        var hoppa = new FakeHoppa { MissingBudgets = true, MissingBudgetsDetail = UserLinkMissing };
        var service = Service(db, hoppa, clock);
        await service.SyncCustomerAsync(company, user, default);
        Assert.Single(hoppa.BudgetRequests);

        clock.Advance(11);
        await RequestSync(db, user, clock.GetUtcNow());
        await service.SyncCompanyAsync(company, default);
        Assert.Equal(2, hoppa.BudgetRequests.Count); // exactly one extra probe

        clock.Advance(11);
        await service.SyncCompanyAsync(company, default); // refresh interval elapsed, no new signal
        Assert.Equal(2, hoppa.BudgetRequests.Count);
    }

    [Fact]
    public async Task WorkerPassWithoutChangeSignal_DoesNotProbeSuppressedCustomer()
    {
        await using var db = Database();
        var (company, user) = await Seed(db);
        var clock = new TestClock();
        var hoppa = new FakeHoppa { MissingBudgets = true, MissingBudgetsDetail = UserLinkMissing };
        var service = Service(db, hoppa, clock);
        await service.SyncCustomerAsync(company, user, default);
        for (var i = 0; i < 3; i++)
        {
            clock.Advance(11);
            await service.SyncCompanyAsync(company, default);
        }
        Assert.Single(hoppa.BudgetRequests);
        Assert.Equal(1, (await db.AdminCustomerSnapshots.SingleAsync()).AccountCount); // worker really re-synced
    }

    [Fact]
    public async Task ChangeSignal_DoesNotBypassCompanyLevelSuppression()
    {
        await using var db = Database();
        var (company, first) = await Seed(db);
        var second = await AddUser(db, company, "202");
        var clock = new TestClock();
        var hoppa = new FakeHoppa { MissingBudgets = true, MissingBudgetsDetail = CompanyNotEnabled };
        var service = Service(db, hoppa, clock);
        await service.SyncCustomerAsync(company, first, default); // arms company suppression
        await service.SyncCustomerAsync(company, second, default);
        Assert.Single(hoppa.BudgetRequests);

        clock.Advance(11);
        await RequestSync(db, second, clock.GetUtcNow());
        await service.SyncCompanyAsync(company, default);
        Assert.Single(hoppa.BudgetRequests); // signalled customer still skipped at company level
    }

    [Fact]
    public async Task BudgetsAreReprobedAfterInterval_AndSuccessfulProbeClearsSuppressionForOtherCustomers()
    {
        await using var db = Database();
        var (company, first) = await Seed(db);
        var second = await AddUser(db, company, "202");
        var third = await AddUser(db, company, "303");
        var clock = new TestClock();
        var hoppa = new FakeHoppa { MissingBudgets = true, MissingBudgetsDetail = CompanyNotEnabled };
        var service = Service(db, hoppa, clock);
        await service.SyncCustomerAsync(company, first, default);
        clock.Advance(359);
        await service.SyncCustomerAsync(company, second, default);
        Assert.Single(hoppa.BudgetRequests);

        clock.Advance(2); // past the 6 hour default
        hoppa.MissingBudgets = false; // Equals got enabled on the platform
        await service.SyncCustomerAsync(company, second, default);
        Assert.Equal(2, hoppa.BudgetRequests.Count);
        await service.SyncCustomerAsync(company, third, default);
        Assert.Equal(3, hoppa.BudgetRequests.Count); // suppression cleared
    }

    [Fact]
    public async Task ReprobeThatStillGetsCompanyLevel404_ReArmsSuppression()
    {
        await using var db = Database();
        var (company, first) = await Seed(db);
        var second = await AddUser(db, company, "202");
        var third = await AddUser(db, company, "303");
        var clock = new TestClock();
        var hoppa = new FakeHoppa { MissingBudgets = true, MissingBudgetsDetail = CompanyNotEnabled };
        var service = Service(db, hoppa, clock);
        await service.SyncCustomerAsync(company, first, default);
        clock.Advance(361);
        await service.SyncCustomerAsync(company, second, default); // re-probe, still not enabled
        Assert.Equal(2, hoppa.BudgetRequests.Count);
        await service.SyncCustomerAsync(company, third, default);
        Assert.Equal(2, hoppa.BudgetRequests.Count); // re-armed: no new request
    }

    [Fact]
    public async Task ForcedSingleCustomerRefresh_ProbesDespiteSuppression_AndReArmsOnCompanyLevel404()
    {
        await using var db = Database();
        var (company, first) = await Seed(db);
        var second = await AddUser(db, company, "202");
        var third = await AddUser(db, company, "303");
        var hoppa = new FakeHoppa { MissingBudgets = true, MissingBudgetsDetail = CompanyNotEnabled };
        var service = Service(db, hoppa, new TestClock());
        await service.SyncCustomerAsync(company, first, default); // arms suppression
        Assert.Single(hoppa.BudgetRequests);

        // Single-customer admin refresh bypasses the suppression window.
        await service.SyncCustomerAsync(company, second, default, bypassBudgetsSuppression: true);
        Assert.Equal(2, hoppa.BudgetRequests.Count); // probed despite suppression
        await service.SyncCustomerAsync(company, third, default);
        Assert.Equal(2, hoppa.BudgetRequests.Count); // still armed after the forced probe's company-level 404
    }


    [Fact]
    public async Task InactiveCustomer_IsNotAskedForAccountsOrBudgets_AndKeepsStoredValues()
    {
        await using var db = Database();
        var (company, user) = await Seed(db);
        var clock = new TestClock();
        var hoppa = new FakeHoppa();
        var service = Service(db, hoppa, clock);
        await service.SyncCustomerAsync(company, user, default); // active: stores accounts and balances
        var snapshot = await db.AdminCustomerSnapshots.SingleAsync();
        var accounts = snapshot.AccountSummaryJson;
        var balances = snapshot.BalanceSummaryJson;
        Assert.Equal(1, snapshot.AccountCount);
        Assert.Single(hoppa.AccountRequests);
        Assert.Single(hoppa.BudgetRequests);

        hoppa.Inactive = true;
        for (var i = 0; i < 3; i++)
        {
            clock.Advance(16);
            await service.SyncCustomerAsync(company, user, default, bypassBudgetsSuppression: true);
        }

        Assert.Single(hoppa.AccountRequests);
        Assert.Single(hoppa.BudgetRequests);
        Assert.Equal(accounts, snapshot.AccountSummaryJson);
        Assert.Equal(balances, snapshot.BalanceSummaryJson);
        Assert.Equal(1, snapshot.AccountCount);
        Assert.Null(snapshot.LastSyncError);
        Assert.Equal(clock.GetUtcNow(), snapshot.LastSyncAttemptAt); // the run itself still happened
    }

    [Fact]
    public async Task NeverActiveCustomer_MakesNoBankingRequests_AndBecomingActiveResumesInSameRun()
    {
        await using var db = Database();
        var (company, user) = await Seed(db);
        var clock = new TestClock();
        var hoppa = new FakeHoppa { Inactive = true };
        var service = Service(db, hoppa, clock);
        await service.SyncCustomerAsync(company, user, default);
        clock.Advance(16);
        await service.SyncCompanyAsync(company, default);
        Assert.Empty(hoppa.AccountRequests);
        Assert.Empty(hoppa.BudgetRequests);
        Assert.Equal(2, hoppa.CardCalls); // the rest of the sync still runs

        hoppa.Inactive = false; // verified and provisioned on the platform
        clock.Advance(16);
        await service.SyncCompanyAsync(company, default);
        Assert.Single(hoppa.AccountRequests);
        Assert.Single(hoppa.BudgetRequests);
        Assert.Equal(1, (await db.AdminCustomerSnapshots.SingleAsync()).AccountCount);
    }

    [Theory]
    [InlineData(404)]
    [InlineData(403)]
    public async Task ActiveCustomerWith404Or403_IsNotAskedAgainUntilIntervalPasses(int status)
    {
        await using var db = Database();
        var (company, user) = await Seed(db);
        var clock = new TestClock();
        var hoppa = new FakeHoppa { AccountsStatus = status, BudgetsStatus = status };
        var service = Service(db, hoppa, clock);
        await service.SyncCustomerAsync(company, user, default);
        Assert.Single(hoppa.AccountRequests);
        Assert.Single(hoppa.BudgetRequests);

        for (var i = 0; i < 3; i++)
        {
            clock.Advance(16);
            await service.SyncCompanyAsync(company, default);
        }
        Assert.Single(hoppa.AccountRequests);
        Assert.Single(hoppa.BudgetRequests);

        clock.Advance(360);
        await service.SyncCompanyAsync(company, default);
        Assert.Equal(2, hoppa.AccountRequests.Count);
        Assert.Equal(2, hoppa.BudgetRequests.Count);
    }

    [Fact]
    public async Task Unavailable404_IsKeptPerCustomer()
    {
        await using var db = Database();
        var (company, first) = await Seed(db);
        var second = await AddUser(db, company, "202");
        var hoppa = new FakeHoppa { AccountsStatus = 404 };
        var service = Service(db, hoppa, new TestClock());
        await service.SyncCustomerAsync(company, first, default);
        await service.SyncCustomerAsync(company, second, default);
        Assert.Equal(2, hoppa.AccountRequests.Count); // second customer is not suppressed by the first
    }

    [Fact]
    public async Task ServerErrors_DoNotStartResourceBackoff()
    {
        await using var db = Database();
        var (company, user) = await Seed(db);
        var clock = new TestClock();
        var hoppa = new FakeHoppa { AccountsStatus = 503, BudgetsStatus = 500 };
        var service = Service(db, hoppa, clock);
        await service.SyncCustomerAsync(company, user, default);
        Assert.Single(hoppa.AccountRequests);

        clock.Advance(3); // past the failure retry delay
        await service.SyncCompanyAsync(company, default);
        Assert.Equal(2, hoppa.AccountRequests.Count);
        Assert.Equal(2, hoppa.BudgetRequests.Count);
    }

    [Fact]
    public async Task SignedWebhookInvalidatesOnlyItsCustomer_AndKeepsRetrySchedule()
    {
        await using var db = Database();
        var (company, user) = await Seed(db);
        var other = await AddUser(db, company, "202");
        var future = DateTimeOffset.UtcNow.AddMinutes(10);
        db.AdminCustomerSnapshots.AddRange(
            new AdminCustomerSnapshot { CompanyInstallationId = company, UserId = user,
                LastSyncAttemptAt = DateTimeOffset.UtcNow.AddMinutes(-1), NextSyncAt = future, ConsecutiveSyncFailures = 1 },
            new AdminCustomerSnapshot { CompanyInstallationId = company, UserId = other, NextSyncAt = future });
        await db.SaveChangesAsync();
        const string secret = "test-only-webhook-secret";
        const string body = """{"eventId":"evt-1","eventType":"card.updated","data":{"userId":"101","cardId":"card-1","status":"active"}}""";
        var context = new DefaultHttpContext();
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
        context.Request.Headers["X-Hoppacard-Signature"] = Convert.ToHexString(
            HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(body)));
        var controller = new WebhooksController(db, Options.Create(new HoppaOptions { WebhookSecret = secret }),
            new PushNotificationOutbox(db), NullLogger<WebhooksController>.Instance)
        { ControllerContext = new ControllerContext { HttpContext = context } };

        await controller.ReceiveHoppaWebhook(default);
        db.ChangeTracker.Clear();
        var snapshot = await db.AdminCustomerSnapshots.SingleAsync(s => s.UserId == user);
        Assert.True(snapshot.SyncRequestedAt > snapshot.LastSyncAttemptAt);
        Assert.Equal(future, snapshot.NextSyncAt);
        Assert.Equal(1, snapshot.ConsecutiveSyncFailures);
        Assert.Null((await db.AdminCustomerSnapshots.SingleAsync(s => s.UserId == other)).SyncRequestedAt);
        Assert.Equal("processed", (await db.WebhookDeliveries.SingleAsync()).Status);
    }

    [Fact]
    public void BackoffIsCappedAndConfigurationIsBounded()
    {
        var settings = new AdminCustomerSyncOptions();
        Assert.Equal(TimeSpan.FromMinutes(60), settings.Backoff(30));
        settings.InitialBackoffMinutes = -1;
        settings.MaxBackoffMinutes = -1;
        Assert.Equal(TimeSpan.FromMinutes(1), settings.Backoff(1));
    }

    [Theory]
    [InlineData(429)]
    [InlineData(503)]
    public async Task WorkerPass_StopsOnThrottle_WaitsRetryAfter_ThenContinues(int status)
    {
        await using var db = Database();
        var (company, first) = await Seed(db);
        var second = await AddUser(db, company, "202");
        var clock = new TestClock();
        var hoppa = new FakeHoppa { FailureStatus = status, FailureRetryAfter = TimeSpan.FromSeconds(30) };
        var throttle = new AdminCustomerSyncThrottle(Options.Create(new AdminCustomerSyncOptions()), clock, (_, _) => Task.CompletedTask);
        var service = ThrottledService(db, hoppa, clock, throttle);

        await service.SyncCompanyAsync(company, default);

        // One throttled answer: no further platform call in this pass, for this
        // customer's remaining fetches or for the next customer.
        Assert.Equal(1, hoppa.TotalCalls);
        Assert.True(throttle.IsPaused);
        Assert.Equal(TimeSpan.FromSeconds(30), throttle.RemainingPause);
        Assert.Equal(TimeSpan.FromSeconds(30), AdminCustomerSyncWorker.NextDelay(throttle));
        Assert.Null(await db.AdminCustomerSnapshots.SingleOrDefaultAsync(s => s.UserId == second));

        // Still paused: a new pass makes no call at all.
        await ThrottledService(db, hoppa, clock, throttle).SyncCompanyAsync(company, default);
        Assert.Equal(1, hoppa.TotalCalls);

        // After the pause the next pass continues with the customer it never reached.
        clock.Advance(1);
        hoppa.FailureStatus = null;
        Assert.False(throttle.IsPaused);
        Assert.Equal(TimeSpan.FromMinutes(5), AdminCustomerSyncWorker.NextDelay(throttle));
        await ThrottledService(db, hoppa, clock, throttle).SyncCompanyAsync(company, default);
        Assert.Equal(1, hoppa.CardCalls);
        Assert.NotNull((await db.AdminCustomerSnapshots.SingleAsync(s => s.UserId == second)).LastSyncedAt);
        Assert.NotNull(await db.AdminCustomerSnapshots.SingleAsync(s => s.UserId == first));
    }

    [Fact]
    public async Task ManualRefresh_ReportsThrottle_ButIsNotPacedOrBlocked()
    {
        await using var db = Database();
        var (company, user) = await Seed(db);
        var clock = new TestClock();
        var hoppa = new FakeHoppa { FailureStatus = 429 };
        var waits = new List<TimeSpan>();
        var throttle = new AdminCustomerSyncThrottle(Options.Create(new AdminCustomerSyncOptions()), clock,
            (wait, _) => { waits.Add(wait); return Task.CompletedTask; });

        await ThrottledService(db, hoppa, clock, throttle).SyncCustomerAsync(company, user, default);

        Assert.Equal(5, hoppa.TotalCalls);
        Assert.Empty(waits);
        // No Retry-After: the worker still backs off for the fallback pause.
        Assert.Equal(TimeSpan.FromSeconds(60), throttle.RemainingPause);
    }

    [Fact]
    public async Task Throttle_SpacesRequestsUnderTheConfiguredRate()
    {
        var clock = new TestClock();
        var waits = new List<TimeSpan>();
        var throttle = new AdminCustomerSyncThrottle(Options.Create(new AdminCustomerSyncOptions()), clock,
            (wait, _) => { waits.Add(wait); return Task.CompletedTask; });

        for (var i = 0; i < 4; i++) Assert.True(await throttle.TryAcquireAsync(default));

        // Default 300/min: one request every 200 ms.
        Assert.Equal(new[] { 200, 400, 600 }, waits.Select(w => (int)w.TotalMilliseconds));
        Assert.Equal(TimeSpan.FromMilliseconds(200), new AdminCustomerSyncOptions().PlatformRequestSpacing);
        Assert.Equal(TimeSpan.FromMilliseconds(50), new AdminCustomerSyncOptions { PlatformRequestsPerMinute = 5000 }.PlatformRequestSpacing);
    }

    [Fact]
    public async Task Throttle_PauseFollowsRetryAfter_BoundedWithFallback()
    {
        var clock = new TestClock();
        var throttle = new AdminCustomerSyncThrottle(Options.Create(new AdminCustomerSyncOptions()), clock, (_, _) => Task.CompletedTask);

        Assert.Equal(TimeSpan.FromSeconds(90), throttle.ReportThrottled(TimeSpan.FromSeconds(90)));
        Assert.False(await throttle.TryAcquireAsync(default));
        clock.Advance(2);
        Assert.True(await throttle.TryAcquireAsync(default));

        var settings = new AdminCustomerSyncOptions();
        Assert.Equal(TimeSpan.FromSeconds(60), settings.ThrottlePause(null));
        Assert.Equal(TimeSpan.FromSeconds(600), settings.ThrottlePause(TimeSpan.FromHours(2)));
        Assert.Equal(TimeSpan.FromSeconds(1), settings.ThrottlePause(TimeSpan.Zero));

        // A shorter Retry-After never shortens a pause already in force.
        throttle.ReportThrottled(TimeSpan.FromSeconds(300));
        throttle.ReportThrottled(TimeSpan.FromSeconds(5));
        Assert.Equal(TimeSpan.FromSeconds(300), throttle.RemainingPause);
    }

    [Theory]
    [InlineData(429)]
    [InlineData(503)]
    public async Task HoppaClient_SurfacesRetryAfterOnThrottledResponses(int status)
    {
        using var http = new HttpClient(new RetryAfterHandler(status, TimeSpan.FromSeconds(42)))
        {
            BaseAddress = new Uri("https://provider.invalid")
        };
        var client = new HoppaClient(http, Options.Create(new HoppaOptions { ApiKey = "test-key" }), new NeoBanking.Api.HoppaLogging.HoppaFlowLogCollector());

        var result = await client.SendAsync<object?, JsonElement?>(new HoppaRequest<object?>
        {
            Method = HttpMethod.Get,
            Path = "/api/v2/cards",
            FailureCode = "admin.sync.failed",
            FailureMessage = "Customer data could not be refreshed."
        }, default);

        Assert.Equal(status, result.Error!.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(42), result.Error.RetryAfter);
    }

    private sealed class RetryAfterHandler(int status, TimeSpan retryAfter) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage((System.Net.HttpStatusCode)status) { Content = new StringContent("{}") };
            response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(retryAfter);
            return Task.FromResult(response);
        }
    }

    private static AdminCustomerSyncService ThrottledService(
        NeoBankingDbContext db, FakeHoppa hoppa, TestClock clock, AdminCustomerSyncThrottle throttle) =>
        new(db, hoppa, NullLogger<AdminCustomerSyncService>.Instance, Options.Create(new AdminCustomerSyncOptions()), clock, throttle);

    private static NeoBankingDbContext Database() => new(new DbContextOptionsBuilder<NeoBankingDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private static async Task<(Guid Company, Guid User)> Seed(NeoBankingDbContext db)
    {
        var company = new CompanyInstallation { Slug = "default", Status = "active" };
        db.CompanyInstallations.Add(company);
        await db.SaveChangesAsync();
        return (company.Id, await AddUser(db, company.Id, "101"));
    }

    internal static async Task<Guid> AddUser(NeoBankingDbContext db, Guid company, string provider)
    {
        var user = new ApplicationUser { CompanyInstallationId = company, Email = $"{provider}@example.test", EmailNormalized = $"{provider}@EXAMPLE.TEST" };
        db.Users.Add(user);
        db.ProviderMappings.Add(new ProviderMapping { CompanyInstallationId = company, Provider = "hoppa",
            ProviderEntityType = "user", ProviderEntityId = provider, InternalEntityType = "user", InternalEntityId = user.Id });
        await db.SaveChangesAsync();
        return user.Id;
    }

    internal static AdminCustomerSyncService Service(NeoBankingDbContext db, FakeHoppa hoppa, TestClock clock) =>
        new(db, hoppa, NullLogger<AdminCustomerSyncService>.Instance, Options.Create(new AdminCustomerSyncOptions()), clock);

    internal sealed class TestClock : TimeProvider
    {
        private DateTimeOffset now = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(int minutes) => now = now.AddMinutes(minutes);
    }

    internal sealed class FakeHoppa : IHoppaClient
    {
        public int CardCalls;
        public int DiscoveryCalls;
        public int? FailureStatus;
        public TimeSpan? FailureRetryAfter;
        public int TotalCalls;
        public bool MissingBudgets;
        public string? MissingBudgetsDetail;
        public string? BudgetsBody;
        public bool MissingAccounts;
        public string? MissingAccountsDetail;
        /// <summary>Platform user not onboarded/verified: user/verification say so and banking calls would 404.</summary>
        public bool Inactive;
        public int? AccountsStatus;
        public int? BudgetsStatus;
        public readonly System.Collections.Concurrent.ConcurrentQueue<string> AccountRequests = new();
        public readonly System.Collections.Concurrent.ConcurrentQueue<string> BudgetRequests = new();
        public TaskCompletionSource? Started;
        public TaskCompletionSource? Release;

        public async Task<ApplicationResult<TResponse>> SendAsync<TRequest, TResponse>(HoppaRequest<TRequest> request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref TotalCalls);
            if (request.Path == "/api/v2/cards")
            {
                Interlocked.Increment(ref CardCalls);
                Started?.TrySetResult();
                if (Release is not null) await Release.Task.WaitAsync(cancellationToken);
            }
            if (request.Path == "/api/v2/users") Interlocked.Increment(ref DiscoveryCalls);
            if (request.Path.EndsWith("/budgets")) BudgetRequests.Enqueue(request.Path);
            if (request.Path == "/api/v2/banking/accounts") AccountRequests.Enqueue(request.Path);
            if (MissingAccounts && request.Path == "/api/v2/banking/accounts")
                return ApplicationResult<TResponse>.Failure(new ApplicationError("test.missing", "No accounts", 404, MissingAccountsDetail));
            if (request.Path == "/api/v2/banking/accounts" && AccountsStatus is { } accountsStatus)
                return ApplicationResult<TResponse>.Failure(new ApplicationError("test.accounts", "Accounts", accountsStatus));
            if (request.Path.EndsWith("/budgets") && BudgetsStatus is { } budgetsStatus)
                return ApplicationResult<TResponse>.Failure(new ApplicationError("test.budgets", "Budgets", budgetsStatus));
            if (MissingBudgets && request.Path.EndsWith("/budgets"))
                return ApplicationResult<TResponse>.Failure(new ApplicationError("test.missing", "No budgets", 404, MissingBudgetsDetail));
            if (FailureStatus is { } status)
                return ApplicationResult<TResponse>.Failure(new ApplicationError("test.failure", "Unavailable", status) { RetryAfter = FailureRetryAfter });
            var body = request.Path switch
            {
                var path when BudgetsBody is not null && path.EndsWith("/budgets") => BudgetsBody,
                "/api/v2/users" => """{"users":[],"totalPages":1}""",
                var path when path.StartsWith("/api/v2/users/") && path.Count(c => c == '/') == 4 =>
                    Inactive ? """{"status":"pending","kycStatus":"not_started"}"""
                             : """{"status":"active","kycStatus":"approved"}""",
                "/api/v2/banking/accounts" => """[{"id":"account-1","status":"active","balance":100,"currency":"EUR"}]""",
                "/api/v2/cards" => """[{"id":"card-1","status":"active"}]""",
                "/api/v2/transactions" => """[{"id":"tx-1","status":"completed","amount":5,"currency":"EUR","createdAt":"2029-12-31T00:00:00Z"}]""",
                _ => "{}"
            };
            return ApplicationResult<TResponse>.Success(JsonSerializer.Deserialize<TResponse>(body)!);
        }
    }
}
