using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NeoBanking.Application.Interfaces;
using NeoBanking.Domain.Entities;
using NeoBanking.Infrastructure.Persistence;

namespace NeoBanking.Infrastructure.Admin;

public sealed class AdminCustomerSyncService(
    NeoBankingDbContext dbContext,
    IHoppaClient hoppaClient,
    ILogger<AdminCustomerSyncService> logger,
    IOptions<AdminCustomerSyncOptions>? options = null,
    TimeProvider? timeProvider = null,
    AdminCustomerSyncThrottle? throttle = null) : IAdminCustomerSyncService
{
    private readonly AdminCustomerSyncOptions settings = options?.Value ?? new();
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;
    // Set for the duration of a worker pass: only the worker is paced and
    // stopped by the throttle; an admin's single-customer refresh is not.
    private bool workerPass;
    private const string RateLimitedMessage = "Customer refresh is paused: the provider asked us to slow down.";
    // Bounded lock storage; worker and admin refresh share a gate for each customer.
    private static readonly SemaphoreSlim[] CustomerGates = Enumerable.Range(0, 256)
        .Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    // Companies whose platform tenant answered "EqualsMoney is not enabled" -> no budgets calls until this instant.
    private static readonly ConcurrentDictionary<Guid, DateTimeOffset> BudgetsSuppressedUntil = new();

    // Customers the platform answered per-user 404s for -> no budgets calls (link missing) or no banking accounts
    // and budgets calls (platform refuses the user, e.g. suspended) until this instant.
    // Keyed by (company installation, provider user id); bounded so a huge tenant cannot grow it without limit.
    private static readonly ConcurrentDictionary<(Guid Installation, string ProviderUserId), CustomerBankingSuppression> CustomerBankingSuppressedUntil = new();
    private const int MaxCustomerBankingSuppressions = 50_000;
    private readonly record struct CustomerBankingSuppression(DateTimeOffset Until, bool PlatformRefusesUser);

    // Customers whose banking accounts / budgets the platform answered 404 or 403 for although they are active
    // -> not asked for that resource again until this instant. Keyed by (company installation, provider user id,
    // resource) so nothing is shared across companies. Same re-probe interval and bound as the budgets entries.
    private static readonly ConcurrentDictionary<(Guid Installation, string ProviderUserId, string Resource), DateTimeOffset> ResourceUnavailableUntil = new();
    private const int MaxResourceUnavailableEntries = 100_000;
    private const string AccountsResource = "accounts";
    private const string BudgetsResource = "budgets";

    private const string EqualsAccountLinkMissingMessage = "EqualsMoney account link not found for user";
    private const string PlatformUserRefusedMessage = "User not found in the authenticated company";
    private const string EqualsNotEnabledMessage = "EqualsMoney is not enabled for the authenticated company";
    private const string EqualsNoCredentialsMessage = "EqualsMoney credentials not configured";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task SyncCompanyAsync(Guid companyInstallationId, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var userIds = await dbContext.Users
            .AsNoTracking()
            .Where(user => user.CompanyInstallationId == companyInstallationId && user.AdminProfile == null)
            .Where(user => !dbContext.AdminCustomerSnapshots.Any(snapshot =>
                snapshot.CompanyInstallationId == companyInstallationId && snapshot.UserId == user.Id &&
                snapshot.NextSyncAt > now &&
                (snapshot.ConsecutiveSyncFailures > 0 ||
                    (snapshot.LastSyncAttemptAt != null &&
                     (snapshot.SyncRequestedAt == null || snapshot.SyncRequestedAt <= snapshot.LastSyncAttemptAt) &&
                     user.UpdatedAt <= snapshot.LastSyncAttemptAt))))
            .OrderBy(user => user.CreatedAt)
            .Select(user => user.Id)
            .ToListAsync(cancellationToken);

        workerPass = true;
        try
        {
            foreach (var userId in userIds)
            {
                // The platform answered 429/503: stop this pass. Customers not
                // reached keep their schedule and are picked up after the pause.
                if (throttle?.IsPaused == true)
                {
                    logger.LogWarning(
                        "Customer reconciliation for company {CompanyInstallationId} paused for {Pause} after the provider throttled requests.",
                        companyInstallationId, throttle.RemainingPause);
                    return;
                }

                try
                {
                    await SyncCustomerCoreAsync(companyInstallationId, userId, force: false, cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    logger.LogWarning(exception, "Could not reconcile admin snapshot for customer {UserId}.", userId);
                }
            }
        }
        finally
        {
            workerPass = false;
        }
    }

    public Task<bool> SyncCustomerAsync(
        Guid companyInstallationId, Guid userId, CancellationToken cancellationToken,
        bool bypassBudgetsSuppression = false) =>
        SyncCustomerCoreAsync(companyInstallationId, userId, force: true, cancellationToken, bypassBudgetsSuppression);

    private async Task<bool> SyncCustomerCoreAsync(
        Guid companyInstallationId, Guid userId, bool force, CancellationToken cancellationToken,
        bool bypassBudgetsSuppression = false)
    {
        var requestedAt = clock.GetUtcNow();
        var gate = CustomerGates[(uint)HashCode.Combine(companyInstallationId, userId) % CustomerGates.Length];
        await gate.WaitAsync(cancellationToken);
        try
        {
            return await SyncCustomerLockedAsync(
                companyInstallationId, userId, force, requestedAt, cancellationToken, bypassBudgetsSuppression);
        }
        finally { gate.Release(); }
    }

    private async Task<bool> SyncCustomerLockedAsync(
        Guid companyInstallationId, Guid userId, bool force, DateTimeOffset requestedAt, CancellationToken cancellationToken,
        bool bypassBudgetsSuppression = false)
    {
        var user = await dbContext.Users
            .Include(candidate => candidate.AdminProfile)
            .SingleOrDefaultAsync(candidate =>
                candidate.CompanyInstallationId == companyInstallationId && candidate.Id == userId,
                cancellationToken);

        if (user is null || user.AdminProfile is not null)
        {
            return false;
        }

        var providerUserId = await dbContext.ProviderMappings
            .AsNoTracking()
            .Where(mapping =>
                mapping.CompanyInstallationId == companyInstallationId &&
                mapping.InternalEntityType == "user" &&
                mapping.InternalEntityId == userId &&
                mapping.Provider == "hoppa" &&
                mapping.ProviderEntityType == "user")
            .OrderByDescending(mapping => mapping.UpdatedAt)
            .Select(mapping => mapping.ProviderEntityId)
            .FirstOrDefaultAsync(cancellationToken);

        var onboarding = await dbContext.OnboardingApplications
            .AsNoTracking()
            .Where(application =>
                application.CompanyInstallationId == companyInstallationId &&
                application.ApplicantUserId == userId)
            .OrderByDescending(application => application.UpdatedAt)
            .FirstOrDefaultAsync(cancellationToken);

        var localKyc = await dbContext.KycVerifications
            .AsNoTracking()
            .Where(verification =>
                verification.CompanyInstallationId == companyInstallationId &&
                verification.UserId == userId)
            .OrderByDescending(verification => verification.UpdatedAt)
            .FirstOrDefaultAsync(cancellationToken);

        var localKyb = onboarding is null
            ? null
            : await dbContext.KybVerifications
                .AsNoTracking()
                .Where(verification =>
                    verification.CompanyInstallationId == companyInstallationId &&
                    verification.OnboardingApplicationId == onboarding.Id)
                .OrderByDescending(verification => verification.UpdatedAt)
                .FirstOrDefaultAsync(cancellationToken);

        var snapshot = await dbContext.AdminCustomerSnapshots
            .SingleOrDefaultAsync(candidate =>
                candidate.CompanyInstallationId == companyInstallationId && candidate.UserId == userId,
                cancellationToken) ?? new AdminCustomerSnapshot
            {
                CompanyInstallationId = companyInstallationId,
                UserId = userId
            };

        if (snapshot.Id == default || dbContext.Entry(snapshot).State == EntityState.Detached)
        {
            dbContext.AdminCustomerSnapshots.Add(snapshot);
        }

        // A scoped context may already track an old snapshot when waiting for another refresh.
        if (dbContext.Entry(snapshot).State != EntityState.Added)
            await dbContext.Entry(snapshot).ReloadAsync(cancellationToken);
        var now = clock.GetUtcNow();
        if (snapshot.NextSyncAt > now &&
            (snapshot.ConsecutiveSyncFailures > 0 ||
             snapshot.LastSyncedAt >= requestedAt ||
             (!force && snapshot.LastSyncAttemptAt != null &&
              (snapshot.SyncRequestedAt == null || snapshot.SyncRequestedAt <= snapshot.LastSyncAttemptAt) &&
              user.UpdatedAt <= snapshot.LastSyncAttemptAt && snapshot.ProviderUserId == providerUserId)))
            return true;

        // "Link not found" is the normal state of a customer who is not provisioned YET. Anything that signals a
        // change since the last attempt (first sync, webhook-requested sync, user row touched) must therefore
        // re-probe budgets for this customer, otherwise a freshly provisioned account would show accounts-only
        // data for the whole re-probe interval. The company-level suppression is not affected by this.
        var changeSignalled = snapshot.LastSyncAttemptAt is not { } lastAttempt ||
            (snapshot.SyncRequestedAt is { } requested && requested > lastAttempt) ||
            user.UpdatedAt > lastAttempt;
        snapshot.LastSyncAttemptAt = now;
        // Stored state from the previous run, used to judge activity only when the platform user cannot be read now.
        var wasActive = snapshot.OnboardingStatus == "completed" && snapshot.OnboardingStep == "account_ready" &&
            IsVerificationApproved(snapshot.VerificationStatus);
        ApplyLocalState(snapshot, user, onboarding, localKyc, localKyb);
        snapshot.ProviderUserId = providerUserId;

        if (string.IsNullOrWhiteSpace(providerUserId))
        {
            snapshot.LastSyncedAt = now;
            snapshot.NextSyncAt = now + settings.RefreshInterval;
            snapshot.ConsecutiveSyncFailures = 0;
            snapshot.LastSyncError = "Customer is not yet connected to the banking provider.";
            await dbContext.SaveChangesAsync(cancellationToken);
            return true;
        }

        var userTask = FetchAsync(
            $"/api/v2/users/{Uri.EscapeDataString(providerUserId)}",
            cancellationToken);
        var verificationTask = FetchAsync(
            $"/api/v2/users/{Uri.EscapeDataString(providerUserId)}/kyc/detailed-status",
            cancellationToken);
        var assetsTask = FetchAsync(
            $"/api/v2/users/{Uri.EscapeDataString(providerUserId)}/assets",
            cancellationToken);
        var cardsTask = FetchAsync(
            "/api/v2/cards",
            cancellationToken,
            ("userId", providerUserId), ("limit", "100"));
        var transactionsTask = FetchTransactionPageAsync(providerUserId, 1, cancellationToken);

        // Banking accounts and budgets answer 404 for customers who are not onboarded/verified yet, so they are
        // only requested once the user and verification responses (fetched anyway) show an active customer.
        await Task.WhenAll(userTask, verificationTask);
        var providerUser = await userTask;
        var verification = await verificationTask;
        ApplyVerification(snapshot, verification.Value);
        ApplyProviderState(snapshot, providerUser.Value);
        var active = IsCustomerActive(snapshot, providerUser, wasActive);

        // Read once, before either banking call starts: both calls must act on the same entry, not on what the
        // other one has just stored. A skipped call (customer not active) neither reads nor changes any entry.
        var bypassCustomerBackoff = bypassBudgetsSuppression || changeSignalled;
        var bankingSuppression = active
            ? ActiveCustomerBankingSuppression(companyInstallationId, providerUserId, bypassCustomerBackoff)
            : null;
        var accountsTask = active
            ? FetchAccountsAsync(
                companyInstallationId, providerUserId, bankingSuppression, bypassCustomerBackoff, cancellationToken)
            : Task.FromResult(RemoteResult.NotRequested);
        var budgetsTask = active
            ? FetchBudgetsAsync(
                companyInstallationId, providerUserId, bypassBudgetsSuppression, bankingSuppression,
                bypassCustomerBackoff, cancellationToken)
            : Task.FromResult(RemoteResult.NotRequested);

        await Task.WhenAll(accountsTask, assetsTask, budgetsTask, cardsTask, transactionsTask);

        var accounts = await accountsTask;
        var assets = await assetsTask;
        var budgets = await budgetsTask;
        var cards = await cardsTask;
        var transactions = await transactionsTask;

        var providerAccountRows = NormalizeAccounts(accounts.Value);
        var budgetRows = NormalizeBudgets(budgets.Value);
        var accountRows = budgetRows.Count > 0 ? budgetRows : providerAccountRows;
        var assetBalances = NormalizeBalances(assets.Value);
        var fiatBalances = accountRows
            .Where(account => account.Balance.HasValue && !string.IsNullOrWhiteSpace(account.Currency))
            .GroupBy(account => account.Currency!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key.ToUpperInvariant(), group => group.Sum(account => account.Balance!.Value));
        var balances = MergeCurrencyTotals(assetBalances, fiatBalances);
        var cardRows = NormalizeCards(cards.Value);

        // Never replace good cached data with empty lists when an upstream request fails.
        if (CanProjectOptional(accounts) && CanProjectOptional(budgets))
        {
            snapshot.AccountSummaryJson = JsonSerializer.Serialize(accountRows, JsonOptions);
            snapshot.AccountCount = accountRows.Count;
            if (CanProjectOptional(assets))
                snapshot.BalanceSummaryJson = JsonSerializer.Serialize(balances, JsonOptions);
        }
        if (cards.Error is null)
        {
            snapshot.CardSummaryJson = JsonSerializer.Serialize(cardRows, JsonOptions);
            snapshot.TotalCardCount = cardRows.Count;
            snapshot.ActiveCardCount = cardRows.Count(card => IsActive(card.Status));
        }

        if (transactions.Error is null)
        {
            await SyncLedgerAsync(companyInstallationId, userId, providerUserId, transactions.Value, now, cancellationToken);
            await ApplyLedgerSummaryAsync(snapshot, now, cancellationToken);
        }

        snapshot.LastActivityAt = Max(user.LastLoginAt, snapshot.LastTransactionAt, snapshot.OnboardingUpdatedAt);
        snapshot.LastSyncError = JoinErrors(
            providerUser,
            verification, accounts, assets, budgets, cards, transactions);
        snapshot.ConsecutiveSyncFailures = snapshot.LastSyncError is null
            ? 0 : Math.Min(snapshot.ConsecutiveSyncFailures + 1, 30);
        snapshot.NextSyncAt = clock.GetUtcNow() + (snapshot.ConsecutiveSyncFailures == 0
            ? settings.RefreshInterval : settings.Backoff(snapshot.ConsecutiveSyncFailures));
        if (snapshot.LastSyncError is null) snapshot.LastSyncedAt = clock.GetUtcNow();
        await dbContext.SaveChangesAsync(cancellationToken);
        return true;
    }

    private static void ApplyLocalState(
        AdminCustomerSnapshot snapshot,
        ApplicationUser user,
        OnboardingApplication? onboarding,
        KycVerification? kyc,
        KybVerification? kyb)
    {
        snapshot.CustomerType = onboarding?.Kind?.Equals("business", StringComparison.OrdinalIgnoreCase) == true
            ? "business"
            : "individual";
        snapshot.OnboardingStatus = NormalizeStatus(onboarding?.Status, "not_started");
        snapshot.OnboardingStep = NormalizeStatus(onboarding?.CurrentStep, "start");
        snapshot.OnboardingStartedAt = onboarding?.CreatedAt;
        snapshot.OnboardingCompletedAt = onboarding?.CompletedAt;
        snapshot.OnboardingUpdatedAt = onboarding?.UpdatedAt;

        if (snapshot.CustomerType == "business" && kyb is not null)
        {
            snapshot.VerificationStatus = NormalizeStatus(kyb.Status, "pending");
            snapshot.VerificationSubmittedAt = kyb.SubmittedAt;
            snapshot.VerificationReviewedAt = kyb.ReviewedAt;
            snapshot.VerificationDetailsJson = JsonSerializer.Serialize(new
            {
                type = "kyb",
                businessName = kyb.BusinessName,
                countryCode = kyb.CountryCode,
                status = snapshot.VerificationStatus,
                submittedAt = kyb.SubmittedAt,
                reviewedAt = kyb.ReviewedAt
            }, JsonOptions);
        }
        else if (kyc is not null)
        {
            snapshot.VerificationStatus = NormalizeStatus(kyc.Status, "pending");
            snapshot.VerificationLevel = kyc.Level;
            snapshot.VerificationSubmittedAt = kyc.SubmittedAt;
            snapshot.VerificationReviewedAt = kyc.ReviewedAt;
            snapshot.VerificationDetailsJson = JsonSerializer.Serialize(new
            {
                type = "kyc",
                countryCode = kyc.CountryCode,
                level = kyc.Level,
                status = snapshot.VerificationStatus,
                submittedAt = kyc.SubmittedAt,
                reviewedAt = kyc.ReviewedAt
            }, JsonOptions);
        }

        snapshot.LastActivityAt = Max(user.LastLoginAt, onboarding?.UpdatedAt);
    }

    private static void ApplyVerification(AdminCustomerSnapshot snapshot, JsonElement? document)
    {
        if (document is null)
        {
            return;
        }

        var root = document.Value;
        var status = Text(root, "status", "kycStatus", "verificationStatus", "reviewStatus");
        var level = Text(root, "level", "kycLevel", "verificationLevel");
        var submittedAt = Date(root, "submittedAt", "createdAt", "startedAt");
        var reviewedAt = Date(root, "reviewedAt", "completedAt", "updatedAt", "lastUpdated");
        var countryCode = Text(root, "countryCode", "country");

        if (!string.IsNullOrWhiteSpace(status))
        {
            snapshot.VerificationStatus = NormalizeStatus(status, snapshot.VerificationStatus);
        }

        snapshot.VerificationLevel = level ?? snapshot.VerificationLevel;
        snapshot.VerificationSubmittedAt = submittedAt ?? snapshot.VerificationSubmittedAt;
        snapshot.VerificationReviewedAt = reviewedAt ?? snapshot.VerificationReviewedAt;
        snapshot.VerificationDetailsJson = JsonSerializer.Serialize(new
        {
            type = snapshot.CustomerType == "business" ? "kyb" : "kyc",
            status = snapshot.VerificationStatus,
            level = snapshot.VerificationLevel,
            countryCode,
            submittedAt = snapshot.VerificationSubmittedAt,
            reviewedAt = snapshot.VerificationReviewedAt
        }, JsonOptions);
    }

    private static bool IsProviderActive(string providerStatus) => providerStatus is "active" or "approved" or "completed";

    private static bool IsVerificationApproved(string? status) => status is "approved" or "complete" or "completed" or "verified";

    /// <summary>
    /// A customer is active when the platform user is active/approved/completed and the verification is approved
    /// (the same condition <see cref="ApplyProviderState"/> uses to mark onboarding completed), judged from this
    /// run's user and verification responses. If the user could not be read (timeout, 5xx), the previous run's
    /// stored verdict stands; a 404 for the user means the customer is not active.
    /// </summary>
    private static bool IsCustomerActive(AdminCustomerSnapshot snapshot, RemoteResult providerUser, bool wasActive)
    {
        if (providerUser.Value is { } root)
            return IsProviderActive(NormalizeStatus(Text(root, "status", "state"), "unknown")) &&
                   IsVerificationApproved(snapshot.VerificationStatus);
        return providerUser.StatusCode is not 404 && wasActive;
    }

    internal static void ApplyProviderState(AdminCustomerSnapshot snapshot, JsonElement? document)
    {
        if (document is null)
        {
            return;
        }

        var root = document.Value;
        var providerStatus = NormalizeStatus(Text(root, "status", "state"), "unknown");
        var providerKycStatus = NormalizeStatus(Text(root, "kycStatus"), snapshot.VerificationStatus);
        var providerCreatedAt = Date(root, "createdAt");
        var providerUpdatedAt = Date(root, "updatedAt");
        var providerCompletedAt = Date(root, "kycCompletedAt", "kycVerificationDate");

        if (!string.IsNullOrWhiteSpace(providerKycStatus) && providerKycStatus != "unknown")
        {
            snapshot.VerificationStatus = providerKycStatus;
        }

        snapshot.VerificationReviewedAt ??= providerCompletedAt;

        if (!IsProviderActive(providerStatus) || !IsVerificationApproved(snapshot.VerificationStatus))
        {
            return;
        }

        snapshot.OnboardingStatus = "completed";
        snapshot.OnboardingStep = "account_ready";
        snapshot.OnboardingStartedAt ??= providerCreatedAt;
        snapshot.OnboardingCompletedAt ??= providerCompletedAt ?? providerUpdatedAt;
        snapshot.OnboardingUpdatedAt = Max(snapshot.OnboardingUpdatedAt, providerUpdatedAt, providerCompletedAt);
    }

    private const int TransactionPageSize = 500;
    private const int MaxTransactionPages = 40;
    // Recent rows still change (pending → closed, reversals), so each sync re-reads this window.
    private static readonly TimeSpan LedgerLookback = TimeSpan.FromDays(7);

    private Task<RemoteResult> FetchTransactionPageAsync(string providerUserId, int page, CancellationToken cancellationToken) =>
        FetchAsync(
            "/api/v2/transactions",
            cancellationToken,
            ("userId", providerUserId),
            ("page", page.ToString(CultureInfo.InvariantCulture)),
            ("pageSize", TransactionPageSize.ToString(CultureInfo.InvariantCulture)),
            ("sortBy", "date"),
            ("sortOrder", "desc"));

    /// <summary>
    /// Upserts the customer's provider ledger into admin_transactions. The first sync
    /// backfills every page; later syncs stop once a page reaches rows older than the
    /// lookback before the newest stored row.
    /// </summary>
    private async Task SyncLedgerAsync(
        Guid companyInstallationId,
        Guid userId,
        string providerUserId,
        JsonElement? firstPage,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var newestStored = await dbContext.AdminTransactions
            .Where(row => row.CompanyInstallationId == companyInstallationId && row.UserId == userId)
            .MaxAsync(row => (DateTimeOffset?)row.OccurredAt, cancellationToken);
        var stopBefore = newestStored - LedgerLookback;

        var fetched = new List<AdminTransaction>();
        var page = firstPage;
        for (var number = 1; page is not null; number++)
        {
            var items = Items(page).ToArray();
            fetched.AddRange(items
                .Where(item => IsOwnedBy(item, providerUserId))
                .Select(AdminTransactionClassifier.Classify)
                .OfType<AdminTransaction>());
            if (items.Length < TransactionPageSize || number >= MaxTransactionPages || !HasNextPage(page.Value) ||
                (stopBefore is { } stop && fetched.Count > 0 && fetched.Min(row => row.OccurredAt) < stop))
            {
                break;
            }

            var next = await FetchTransactionPageAsync(providerUserId, number + 1, cancellationToken);
            if (next.Error is not null)
            {
                // Keep what was read; the next sync continues from the stored rows.
                logger.LogWarning("Transaction page {Page} for customer {UserId} could not be read: {Error}", number + 1, userId, next.Error);
                break;
            }

            page = next.Value;
        }

        var rows = fetched
            .GroupBy(row => row.ProviderTransactionId, StringComparer.Ordinal)
            .Select(group => group.First())
            .ToList();
        if (rows.Count == 0)
        {
            return;
        }

        var ids = rows.Select(row => row.ProviderTransactionId).ToList();
        var stored = await dbContext.AdminTransactions
            .Where(row => row.CompanyInstallationId == companyInstallationId && ids.Contains(row.ProviderTransactionId))
            .ToDictionaryAsync(row => row.ProviderTransactionId, StringComparer.Ordinal, cancellationToken);
        var batch = new List<AdminTransaction>(rows.Count);
        foreach (var row in rows)
        {
            if (stored.TryGetValue(row.ProviderTransactionId, out var current))
            {
                CopyLedgerFields(row, current);
                current.UserId = userId;
                current.LastSeenAt = now;
                batch.Add(current);
                continue;
            }

            row.CompanyInstallationId = companyInstallationId;
            row.UserId = userId;
            row.LastSeenAt = now;
            dbContext.AdminTransactions.Add(row);
            batch.Add(row);
        }

        // Duplicates are judged over the batch and the stored rows booked around it.
        var from = batch.Min(row => row.OccurredAt).AddDays(-2);
        var to = batch.Max(row => row.OccurredAt).AddDays(2);
        var neighbours = await dbContext.AdminTransactions
            .Where(row =>
                row.CompanyInstallationId == companyInstallationId &&
                row.UserId == userId &&
                row.OccurredAt >= from &&
                row.OccurredAt <= to)
            .ToListAsync(cancellationToken);
        AdminTransactionClassifier.MarkDuplicates(neighbours.Concat(batch).Distinct().ToList());
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    /// <summary>Per-customer 30-day totals for the support panel, from the classified ledger.</summary>
    private async Task ApplyLedgerSummaryAsync(AdminCustomerSnapshot snapshot, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var ledger = dbContext.AdminTransactions.AsNoTracking().Where(row =>
            row.CompanyInstallationId == snapshot.CompanyInstallationId && row.UserId == snapshot.UserId);
        var cutoff = now.AddDays(-30);
        var recent = await ledger
            .Where(row =>
                row.OccurredAt >= cutoff &&
                row.IsPrimary &&
                !row.IsDuplicate &&
                row.Status == AdminTransactionStatuses.Completed &&
                (row.Direction == AdminTransactionDirections.In || row.Direction == AdminTransactionDirections.Out))
            .Select(row => new { row.Direction, row.Currency, row.Amount })
            .ToListAsync(cancellationToken);

        Dictionary<string, decimal> Totals(string direction) => recent
            .Where(row => row.Direction == direction)
            .GroupBy(row => row.Currency.ToUpperInvariant())
            .ToDictionary(group => group.Key, group => group.Sum(row => row.Amount));

        snapshot.CompletedTransactionCount30d = recent.Count;
        snapshot.TransactionInflow30dJson = JsonSerializer.Serialize(Totals(AdminTransactionDirections.In), JsonOptions);
        snapshot.TransactionOutflow30dJson = JsonSerializer.Serialize(Totals(AdminTransactionDirections.Out), JsonOptions);
        snapshot.LastTransactionAt = await ledger
            .Where(row => row.Kind != AdminTransactionKinds.CardEvent)
            .MaxAsync(row => (DateTimeOffset?)row.OccurredAt, cancellationToken);
        // Retired: the ledger replaced the per-customer copy of the latest 500 rows.
        snapshot.RecentTransactionsJson = "[]";
    }

    private static void CopyLedgerFields(AdminTransaction source, AdminTransaction target)
    {
        target.OccurredAt = source.OccurredAt;
        target.RawType = source.RawType;
        target.RawStatus = source.RawStatus;
        target.Status = source.Status;
        target.StatusReason = source.StatusReason;
        target.Kind = source.Kind;
        target.FeeType = source.FeeType;
        target.Direction = source.Direction;
        target.Amount = source.Amount;
        target.Currency = source.Currency;
        target.Description = source.Description;
        target.Merchant = source.Merchant;
        target.MerchantCategory = source.MerchantCategory;
        target.CardReference = source.CardReference;
        target.WalletReference = source.WalletReference;
        target.BudgetReference = source.BudgetReference;
        target.AccountReference = source.AccountReference;
        target.ExternalReference = source.ExternalReference;
        target.RelatedReference = source.RelatedReference;
        target.ClientReference = source.ClientReference;
        target.FeeAmount = source.FeeAmount;
        target.FeeCurrency = source.FeeCurrency;
        target.IsPrimary = source.IsPrimary;
    }

    /// <summary>The feed is queried by owner; a row naming another user never enters this customer's ledger.</summary>
    private static bool IsOwnedBy(JsonElement item, string providerUserId) =>
        !TryProperty(item, "userId", out var owner) ||
        owner.ValueKind is not (JsonValueKind.String or JsonValueKind.Number) ||
        string.Equals(owner.ToString().Trim(), providerUserId.Trim(), StringComparison.Ordinal);

    private static bool HasNextPage(JsonElement document)
    {
        if (!TryProperty(document, "pagination", out var pagination) || pagination.ValueKind != JsonValueKind.Object)
        {
            return true;
        }

        if (TryProperty(pagination, "hasNext", out var hasNext) && hasNext.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            return hasNext.ValueKind == JsonValueKind.True;
        }

        return !(Amount(pagination, "page") is { } current && Amount(pagination, "totalPages") is { } total && current >= total);
    }

    /// <summary>Classified rows of one transactions page, for tests and diagnostics.</summary>
    internal static IReadOnlyList<AdminTransaction> ClassifyTransactions(JsonElement? document) =>
        Items(document).Select(AdminTransactionClassifier.Classify).OfType<AdminTransaction>().ToList();

    private bool IsResourceBackedOff((Guid, string, string) key) =>
        ResourceUnavailableUntil.TryGetValue(key, out var until) && clock.GetUtcNow() < until;

    // Only the platform saying "not found / forbidden" starts the back-off; 5xx, timeouts and 429 never do.
    // Any other outcome clears the entry.
    private void RememberResourceOutcome((Guid, string, string) key, RemoteResult result)
    {
        if (result.StatusCode is not (404 or 403))
        {
            ResourceUnavailableUntil.TryRemove(key, out _);
            return;
        }

        var now = clock.GetUtcNow();
        if (ResourceUnavailableUntil.Count >= MaxResourceUnavailableEntries)
        {
            foreach (var entry in ResourceUnavailableUntil.Where(entry => entry.Value <= now).ToList())
                ResourceUnavailableUntil.TryRemove(entry.Key, out _);
            if (ResourceUnavailableUntil.Count >= MaxResourceUnavailableEntries && !ResourceUnavailableUntil.ContainsKey(key))
                return; // full: keep probing this customer rather than grow without bound
        }
        ResourceUnavailableUntil[key] = now + settings.BudgetsReprobeInterval;
    }

    /// <summary>
    /// Budgets only exist for tenants with Equals Money. When the platform says the whole company has no Equals
    /// (404 "not enabled" / "credentials not configured", not a per-user 404), stop asking for every other
    /// customer until the re-probe interval passes. A skipped call yields the same 404 result the platform would,
    /// so projection and error joining are unchanged. An explicit single-customer admin refresh passes
    /// <paramref name="bypassSuppression"/> to probe anyway; a change-signalled sync bypasses only the
    /// customer-level entry (then <paramref name="customerSuppression"/> is null). The outcome re-arms or clears
    /// suppression as usual.
    /// </summary>
    private async Task<RemoteResult> FetchBudgetsAsync(
        Guid companyInstallationId, string providerUserId, bool bypassSuppression,
        CustomerBankingSuppression? customerSuppression, bool bypassResourceBackoff, CancellationToken cancellationToken)
    {
        var skipped = new RemoteResult(null, "Customer data could not be refreshed.", 404);
        if (!bypassSuppression &&
            BudgetsSuppressedUntil.TryGetValue(companyInstallationId, out var until) && clock.GetUtcNow() < until)
            return skipped;
        var customerKey = (companyInstallationId, providerUserId);
        if (customerSuppression is not null)
            return skipped;

        var resourceKey = (companyInstallationId, providerUserId, BudgetsResource);
        if (!bypassResourceBackoff && IsResourceBackedOff(resourceKey))
            return skipped;

        var result = await FetchAsync(
            $"/api/v2/banking/users/{Uri.EscapeDataString(providerUserId)}/budgets",
            cancellationToken);
        // Company-level, link-missing and platform-refused 404s have their own entries above; any other 404/403
        // of an active customer uses the generic per-resource back-off.
        if (IsCompanyLevelEqualsUnavailable(result) || IsCustomerLevelEqualsLinkMissing(result) || IsPlatformUserRefused(result))
            ResourceUnavailableUntil.TryRemove(resourceKey, out _);
        else
            RememberResourceOutcome(resourceKey, result);
        if (IsCompanyLevelEqualsUnavailable(result))
        {
            BudgetsSuppressedUntil[companyInstallationId] = clock.GetUtcNow() + settings.BudgetsReprobeInterval;
            logger.LogInformation(
                "Equals Money is not enabled for company {CompanyInstallationId}; skipping budgets for {Interval}.",
                companyInstallationId, settings.BudgetsReprobeInterval);
        }
        else
        {
            BudgetsSuppressedUntil.TryRemove(companyInstallationId, out _);
        }
        RememberCustomerBankingOutcome(customerKey, result);
        return result;
    }

    /// <summary>
    /// Banking accounts of an active customer. When the platform refuses the user ("User not found in the authenticated
    /// company", e.g. a suspended customer) the call is skipped until the re-probe interval passes; a skipped call
    /// yields the same 404 result so projection and error joining are unchanged. A change-signalled sync or an
    /// explicit admin refresh passes no <paramref name="customerSuppression"/>, so it probes anyway. Any other
    /// 404/403 starts the generic per-resource back-off (lifted by <paramref name="bypassResourceBackoff"/>).
    /// </summary>
    private async Task<RemoteResult> FetchAccountsAsync(
        Guid companyInstallationId, string providerUserId, CustomerBankingSuppression? customerSuppression,
        bool bypassResourceBackoff, CancellationToken cancellationToken)
    {
        var customerKey = (companyInstallationId, providerUserId);
        var resourceKey = (companyInstallationId, providerUserId, AccountsResource);
        if (customerSuppression is { PlatformRefusesUser: true } ||
            (!bypassResourceBackoff && IsResourceBackedOff(resourceKey)))
            return new RemoteResult(null, "Customer data could not be refreshed.", 404);

        var result = await FetchAsync(
            "/api/v2/banking/accounts",
            cancellationToken,
            ("userId", providerUserId), ("limit", "100"));
        if (IsPlatformUserRefused(result))
            ResourceUnavailableUntil.TryRemove(resourceKey, out _);
        else
            RememberResourceOutcome(resourceKey, result);
        // A working accounts call must not clear the budgets-only "link missing" entry, only a refusal entry.
        if (IsPlatformUserRefused(result))
            RememberCustomerBankingOutcome(customerKey, result);
        else if (CustomerBankingSuppressedUntil.TryGetValue(customerKey, out var existing) && existing.PlatformRefusesUser)
            CustomerBankingSuppressedUntil.TryRemove(customerKey, out _);
        return result;
    }

    // The customer's entry if it is still in force and this sync does not bypass it.
    private CustomerBankingSuppression? ActiveCustomerBankingSuppression(
        Guid companyInstallationId, string providerUserId, bool bypass) =>
        !bypass &&
        CustomerBankingSuppressedUntil.TryGetValue((companyInstallationId, providerUserId), out var entry) &&
        clock.GetUtcNow() < entry.Until
            ? entry : null;

    // detailed-status cannot reliably say "no Equals account" (the platform also resolves budgets from legacy
    // account link rows it does not expose there), so the platform's own per-user 404 is what we learn from.
    // A refusal ("User not found in the authenticated company") also stops the accounts call. Any other outcome
    // clears the entry; the entry expires after the same re-probe interval as the company one.
    private void RememberCustomerBankingOutcome((Guid, string) key, RemoteResult result)
    {
        var refused = IsPlatformUserRefused(result);
        if (!refused && !IsCustomerLevelEqualsLinkMissing(result))
        {
            CustomerBankingSuppressedUntil.TryRemove(key, out _);
            return;
        }

        var now = clock.GetUtcNow();
        if (CustomerBankingSuppressedUntil.Count >= MaxCustomerBankingSuppressions)
        {
            foreach (var entry in CustomerBankingSuppressedUntil.Where(entry => entry.Value.Until <= now).ToList())
                CustomerBankingSuppressedUntil.TryRemove(entry.Key, out _);
            if (CustomerBankingSuppressedUntil.Count >= MaxCustomerBankingSuppressions && !CustomerBankingSuppressedUntil.ContainsKey(key))
                return; // full: keep probing this customer rather than grow without bound
        }
        CustomerBankingSuppressedUntil[key] = new CustomerBankingSuppression(now + settings.BudgetsReprobeInterval, refused);
    }

    private static bool IsCustomerLevelEqualsLinkMissing(RemoteResult result) =>
        result.StatusCode == 404 && result.Detail is { } detail &&
        detail.Contains(EqualsAccountLinkMissingMessage, StringComparison.OrdinalIgnoreCase);

    // The platform refuses banking calls for users it does not accept (e.g. suspended customers) with a 404.
    private static bool IsPlatformUserRefused(RemoteResult result) =>
        result.StatusCode == 404 && result.Detail is { } detail &&
        detail.Contains(PlatformUserRefusedMessage, StringComparison.OrdinalIgnoreCase);

    // The platform uses code NOT_FOUND for every 404 here; only the message tells company-level from user-level.
    private static bool IsCompanyLevelEqualsUnavailable(RemoteResult result) =>
        result.StatusCode == 404 && result.Detail is { } detail &&
        (detail.Contains(EqualsNotEnabledMessage, StringComparison.OrdinalIgnoreCase) ||
         detail.Contains(EqualsNoCredentialsMessage, StringComparison.OrdinalIgnoreCase));

    private async Task<RemoteResult> FetchAsync(
        string path,
        CancellationToken cancellationToken,
        params (string Key, string? Value)[] query)
    {
        if (workerPass && throttle is not null && !await throttle.TryAcquireAsync(cancellationToken))
        {
            // Paused by an earlier 429/503: do not spend another request.
            return new RemoteResult(null, RateLimitedMessage, 429);
        }

        try
        {
            var result = await hoppaClient.SendAsync<object?, JsonElement?>(new HoppaRequest<object?>
            {
                Method = HttpMethod.Get,
                Path = path,
                Query = query.ToDictionary(item => item.Key, item => item.Value),
                FailureCode = "admin.sync.failed",
                FailureMessage = "Customer data could not be refreshed."
            }, cancellationToken);

            if (result.Error is { StatusCode: 429 or 503 } throttled && throttle is not null)
            {
                var pause = throttle.ReportThrottled(throttled.RetryAfter);
                logger.LogWarning(
                    "Provider answered {StatusCode} to customer reconciliation; pausing platform calls for {Pause}.",
                    throttled.StatusCode, pause);
            }

            return result.IsSuccess
                ? new RemoteResult(result.Value, null, null)
                : new RemoteResult(
                    null,
                    result.Error?.Message ?? "Refresh failed.",
                    result.Error?.StatusCode,
                    result.Error?.Detail);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new RemoteResult(null, "Customer refresh timed out.", 504);
        }
        catch (HttpRequestException)
        {
            return new RemoteResult(null, "Customer refresh provider is unavailable.", 502);
        }
    }

    internal static List<NormalizedAccount> NormalizeAccounts(JsonElement? document)
    {
        return Items(document)
            .Select(item => new NormalizedAccount(
                Text(item, "budgetId", "accountId", "id", "reference") ?? string.Empty,
                Text(item, "displayName", "name", "accountName", "type", "accountType") ?? "Account",
                NormalizeStatus(Text(item, "status", "state"), "unknown"),
                NormalizeCurrency(Text(item, "currency", "currencyCode") ?? FirstArrayText(item, "supportedCurrencies", "currencies")),
                Amount(item, "availableBalance", "currentBalance", "balance", "amount"),
                Text(item, "iban", "accountNumber", "maskedAccountNumber"),
                NormalizeStatus(Text(item, "accountType", "type"), "account"),
                Text(item, "budgetId", "accountId", "id", "reference"),
                Text(item, "accountId")))
            .GroupBy(account => StableKey(account.Reference, account.Currency, account.MaskedNumber, account.Balance))
            .Select(group => group.First())
            .ToList();
    }

    internal static List<NormalizedAccount> NormalizeBudgets(JsonElement? document)
    {
        var rows = new List<NormalizedAccount>();

        foreach (var budget in Items(document))
        {
            var reference = Text(budget, "budgetId", "id", "reference") ?? string.Empty;
            var name = Text(budget, "name", "displayName") ?? "Budget";
            var status = NormalizeStatus(Text(budget, "status", "state"), "unknown");
            var balanceRows = ArrayItems(budget, "balances").ToArray();

            if (balanceRows.Length > 0)
            {
                foreach (var balance in balanceRows)
                {
                    var currency = NormalizeCurrency(Text(balance, "currency", "currencyCode"));
                    rows.Add(new NormalizedAccount(
                        BudgetRowReference(reference, currency),
                        name,
                        status,
                        currency,
                        Amount(balance, "availableBalance", "currentBalance", "balance", "remaining", "ledgerBalance"),
                        null,
                        NormalizeStatus(Text(budget, "type"), "budget"),
                        reference,
                        Text(budget, "accountId", "parentId")));
                }

                continue;
            }

            var currencies = ArrayItems(budget, "currencies")
                .Select(item => NormalizeCurrency(item.ToString()))
                .Where(currency => !string.IsNullOrWhiteSpace(currency))
                .Cast<string>()
                .DefaultIfEmpty(NormalizeCurrency(Text(budget, "currency", "currencyCode")) ?? string.Empty)
                .Where(currency => !string.IsNullOrWhiteSpace(currency));

            foreach (var currency in currencies)
            {
                rows.Add(new NormalizedAccount(
                    BudgetRowReference(reference, currency),
                    name,
                    status,
                    currency,
                    Amount(budget, "availableBalance", "currentBalance", "balance", "remaining"),
                    null,
                    NormalizeStatus(Text(budget, "type"), "budget"),
                    reference,
                    Text(budget, "accountId", "parentId")));
            }
        }

        return rows
            .GroupBy(row => StableKey(row.Reference, row.Currency, row.Name, row.Balance))
            .Select(group => group.First())
            .ToList();
    }

    /// <summary>
    /// Provider asset listings include chains the product does not offer
    /// (BTC, ETH). The admin panel hides them from every balance summary.
    /// </summary>
    internal static readonly IReadOnlySet<string> HiddenBalanceCurrencies =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "BTC", "ETH" };

    public static bool IsVisibleBalanceCurrency(string? currency) =>
        !string.IsNullOrWhiteSpace(currency) && !HiddenBalanceCurrencies.Contains(currency.Trim());

    internal static Dictionary<string, decimal> NormalizeBalances(JsonElement? document)
    {
        var rows = Items(document)
            .Select(item => new
            {
                Reference = Text(item, "balanceId", "assetId", "walletId", "accountId", "reference", "id"),
                Currency = NormalizeCurrency(Text(item, "currency", "asset", "symbol", "code")),
                Amount = Amount(item, "availableBalance", "currentBalance", "balance", "total", "amount", "available")
            })
            .Where(item => IsVisibleBalanceCurrency(item.Currency) && item.Amount.HasValue)
            .GroupBy(item => StableKey(item.Reference, item.Currency, null, item.Amount))
            .Select(group => group.First());

        return rows
            .GroupBy(item => item.Currency!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key.ToUpperInvariant(), group => group.Sum(item => item.Amount!.Value));
    }

    internal static Dictionary<string, decimal> MergeCurrencyTotals(
        params IReadOnlyDictionary<string, decimal>[] sources)
    {
        var totals = sources
            .SelectMany(source => source)
            .GroupBy(item => item.Key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key.ToUpperInvariant(), group => group.Sum(item => item.Value));

        var funded = totals
            .Where(item => item.Value != 0m)
            .ToDictionary(item => item.Key, item => item.Value, StringComparer.OrdinalIgnoreCase);
        return funded.Count > 0 ? funded : totals;
    }

    internal static List<NormalizedCard> NormalizeCards(JsonElement? document)
    {
        return Items(document)
            .Select(item => new NormalizedCard(
                Text(item, "id", "cardId", "providerCardId") ?? string.Empty,
                LastFour(Text(item, "lastFour", "last4", "maskedPan", "cardNumber")),
                NormalizeStatus(Text(item, "status", "state"), "unknown"),
                Text(item, "cardType", "type", "formFactor") ?? "card",
                NormalizeCurrency(Text(item, "currency", "currencyCode")),
                Amount(item, "availableAmount", "available", "availableBalance"),
                Text(item, "budgetId"),
                Date(item, "issuedAt", "createdAt"),
                Date(item, "activatedAt")))
            .GroupBy(card => StableKey(card.Reference, card.LastFour, card.Type, null))
            .Select(group => group.First())
            .ToList();
    }

    private static IEnumerable<JsonElement> Items(JsonElement? document)
    {
        if (document is null)
        {
            return [];
        }

        var root = document.Value;
        if (root.ValueKind == JsonValueKind.Array)
        {
            return root.EnumerateArray().ToArray();
        }

        foreach (var key in new[] { "items", "data", "results", "accounts", "assets", "balances", "budgets", "wallets", "cards", "transactions" })
        {
            if (!TryProperty(root, key, out var value))
            {
                continue;
            }

            if (value.ValueKind == JsonValueKind.Array)
            {
                return value.EnumerateArray().ToArray();
            }

            if (value.ValueKind == JsonValueKind.Object)
            {
                var nested = Items(value).ToArray();
                if (nested.Length > 0)
                {
                    return nested;
                }
            }
        }

        return [];
    }

    private static IEnumerable<JsonElement> ArrayItems(JsonElement element, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (TryProperty(element, key, out var value) && value.ValueKind == JsonValueKind.Array)
            {
                return value.EnumerateArray().ToArray();
            }
        }

        return [];
    }

    private static string? FirstArrayText(JsonElement element, params string[] keys)
    {
        return ArrayItems(element, keys)
            .Select(item => item.ToString().Trim())
            .FirstOrDefault(item => !string.IsNullOrWhiteSpace(item));
    }

    private static string? Text(JsonElement element, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (Find(element, key, 0, out var value) && value.ValueKind is JsonValueKind.String or JsonValueKind.Number)
            {
                var text = value.ToString().Trim();
                if (!string.IsNullOrWhiteSpace(text))
                {
                    return text;
                }
            }
        }

        return null;
    }

    private static decimal? Amount(JsonElement element, params string[] keys)
    {
        var text = Text(element, keys);
        return decimal.TryParse(text, NumberStyles.Any, CultureInfo.InvariantCulture, out var value) ? value : null;
    }

    private static decimal? AmountMinor(JsonElement element)
    {
        var minor = Amount(element, "amountMinor", "balanceMinor", "valueMinor");
        return minor / 100m;
    }

    private static DateTimeOffset? Date(JsonElement element, params string[] keys)
    {
        var text = Text(element, keys);
        if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var value))
        {
            return value;
        }

        if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var unix))
        {
            return unix > 99_999_999_999
                ? DateTimeOffset.FromUnixTimeMilliseconds(unix)
                : DateTimeOffset.FromUnixTimeSeconds(unix);
        }

        return null;
    }

    private static bool Find(JsonElement element, string key, int depth, out JsonElement value)
    {
        value = default;
        if (depth > 3 || element.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        if (TryProperty(element, key, out value) &&
            value.ValueKind is JsonValueKind.String or JsonValueKind.Number &&
            !string.IsNullOrWhiteSpace(value.ToString()))
        {
            return true;
        }

        foreach (var property in element.EnumerateObject())
        {
            if (property.Value.ValueKind == JsonValueKind.Object && Find(property.Value, key, depth + 1, out value))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryProperty(JsonElement element, string name, out JsonElement value)
    {
        value = default;
        if (element.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        foreach (var property in element.EnumerateObject())
        {
            if (property.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }

        return false;
    }

    private static string NormalizeStatus(string? value, string fallback) =>
        string.IsNullOrWhiteSpace(value)
            ? fallback
            : value.Trim().Replace(' ', '_').Replace('-', '_').ToLowerInvariant();

    private static string? NormalizeCurrency(string? value)
    {
        var currency = value?.Trim().ToUpperInvariant();
        return currency?.Length is >= 2 and <= 8 ? currency : null;
    }

    private static bool IsActive(string status) =>
        status.Equals("active", StringComparison.OrdinalIgnoreCase) ||
        status.Equals("activated", StringComparison.OrdinalIgnoreCase);

    private static string LastFour(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var normalized = new string(value.Where(char.IsLetterOrDigit).ToArray());
        return normalized.Length <= 4 ? normalized : normalized[^4..];
    }

    private static string BudgetRowReference(string reference, string? currency) =>
        string.IsNullOrWhiteSpace(currency) ? reference : $"{reference}:{currency.ToUpperInvariant()}";

    private static string StableKey(string? reference, string? first, string? second, decimal? amount) =>
        IsUsefulReference(reference)
            ? reference!.Trim().ToLowerInvariant()
            : $"{first}|{second}|{amount?.ToString(CultureInfo.InvariantCulture)}".ToLowerInvariant();

    private static bool IsUsefulReference(string? reference) =>
        !string.IsNullOrWhiteSpace(reference) &&
        reference.Trim() is not "0" and not "00000000-0000-0000-0000-000000000000";

    private static DateTimeOffset? Max(params DateTimeOffset?[] values) =>
        values.Where(value => value.HasValue).Select(value => value!.Value).DefaultIfEmpty().Max() is var max && max != default
            ? max
            : null;

    private static string? JoinErrors(RemoteResult required, params RemoteResult[] optional)
    {
        var results = new[] { required }
            .Concat(optional.Where(result => IsActionableOptionalFailure(result.StatusCode)));
        var errors = results
            .Select(result => result.Error)
            .Where(error => !string.IsNullOrWhiteSpace(error))
            .Distinct()
            .ToArray();
        return errors.Length == 0 ? null : string.Join(" ", errors);
    }

    // Some customers have no banking/budget capability; preserve the existing account fallback.
    // A call that was not made (customer not active) never projects: stored accounts/balances stay as they are.
    private static bool CanProjectOptional(RemoteResult result) =>
        !result.NotRequestedFlag && (result.Error is null || result.StatusCode is 404 or 405);

    private static bool IsActionableOptionalFailure(int? statusCode) =>
        statusCode is null or 401 or 403 or 429 or >= 500;

    private sealed record RemoteResult(
        JsonElement? Value, string? Error, int? StatusCode, string? Detail = null, bool NotRequestedFlag = false)
    {
        /// <summary>Stands in for a call that was deliberately not made; carries no error and no data.</summary>
        public static readonly RemoteResult NotRequested = new(null, null, null, null, true);
    }

    internal sealed record NormalizedAccount(
        string Reference,
        string Name,
        string Status,
        string? Currency,
        decimal? Balance,
        string? MaskedNumber,
        string ResourceType,
        string? TransactionReference,
        string? AccountReference);

    internal sealed record NormalizedCard(
        string Reference,
        string LastFour,
        string Status,
        string Type,
        string? Currency,
        decimal? Balance,
        string? BudgetReference,
        DateTimeOffset? IssuedAt,
        DateTimeOffset? ActivatedAt);
}
