using System.Threading.Channels;
using FinTrak.Core.Entities;
using Transaction = FinTrak.Core.Entities.Transaction;
using FinTrak.Infrastructure.Services;
using FinTrak.Core.Exceptions;
using FinTrak.Core.Interfaces.Events;
using FinTrak.Core.Interfaces.Repositories;
using FinTrak.Core.Interfaces.Services;
using FinTrak.Core.Utilities;
using Going.Plaid;
using Going.Plaid.Accounts;
using Going.Plaid.Entity;
using Going.Plaid.Transactions;
using Microsoft.Extensions.Logging;

namespace FinTrak.Infrastructure.Services;

public class PlaidSyncService(PlaidClient plaid, IPlaidSyncRepository repo, ICategoryRepository cRepo, ISyncRaceControlService syncCtrl, ITransactionRepository tRepo, IAccountRepository aRepo, Channel<IRuleTriggerEvent> channel, ILogger<PlaidSyncService> logger, SyncDedupService sds) : IPlaidSyncService
{
    private readonly PlaidClient _plaid = plaid;
    private readonly IPlaidSyncRepository _repo = repo;
    private readonly ICategoryRepository _cRepo = cRepo;
    private readonly ISyncRaceControlService _syncCtrl = syncCtrl;
    private readonly ITransactionRepository _tRepo = tRepo;
    private readonly IAccountRepository _aRepo = aRepo;
    private readonly Channel<IRuleTriggerEvent> _channel = channel;
    private readonly ILogger<PlaidSyncService> _logger = logger;
    private readonly SyncDedupService _sds = sds;


    /*
    Flow Summary:
        1. Fetch accounts
        2. Fetch transactions
        3. Map
        4. Resolve accounts
        5. Resolve transactions
        6. Sanity gate
        7. Commit
        8. After Commit
    */

    //Entry point
    //Get each of a user's established Plaid connections (banks), cache all known categories, and trigger the Sync pipeline.
    public async Task<List<Guid>> SyncAsync(Guid userId, CancellationToken ct)
    {
        var items = await _repo.GetPlaidItems(userId, ct) ?? throw new NotFoundException("");

        var categoryCache = (await _cRepo.GetAllAsync(ct))
            .GroupBy(c => c.Name)
            .ToDictionary(g => g.Key, g => g.First());

        var result = new List<Guid>();
        foreach (var item in items)
        {
            using var _ = await _syncCtrl.AcquireAsync(item.Id, ct);
            result.AddRange(await SyncItemAsync(item, _plaid, categoryCache, ct));
        }
        return result;
    }

    private async Task<List<Guid>> SyncItemAsync(PlaidItem item, PlaidClient plaid, Dictionary<string, Core.Entities.Category> categoryCache, CancellationToken ct)
    {
        var userId = item.UserId;

        //1. Fetch Accounts
        var balanceResponse = await FetchAccounts(
            new Going.Plaid.Accounts.AccountsGetRequest
            {
                AccessToken = item.AccessToken,
            }, plaid);
        var accounts = balanceResponse.Accounts.Select(a => a.AccountId).ToList();
        var existingAccounts = await _aRepo.GetByPlaidItemIdAsync(userId, item, ct);

        //2. Fetch Transactions
        var added = new List<Going.Plaid.Entity.Transaction>();
        var modified = new List<Going.Plaid.Entity.Transaction>();
        var removed = new List<RemovedTransaction>();
        var cursor = item.TransactionCursor;
        var hasMore = true;

        while (hasMore)
        {
            var page = await FetchTransactions(
                new Going.Plaid.Transactions.TransactionsSyncRequest
                {
                    AccessToken = item.AccessToken,
                    Cursor = cursor,
                    Options = new() { DaysRequested = 730 }
                }, plaid);

            if (page.Error != null)
            {
                _logger.LogWarning(
                    "Plaid transaction sync failed for item {PlaidItemId}: {ErrorCode} {ErrorMessage} (request {RequestId})",
                    item.Id, page.Error.ErrorCode, page.Error.ErrorMessage, page.Error.RequestId);

                if (page.Error.ErrorCode == "TRANSACTIONS_SYNC_MUTATION_DURING_PAGINATION")
                {
                    added.Clear();
                    modified.Clear();
                    removed.Clear();
                    cursor = item.TransactionCursor;
                    hasMore = true;
                    continue;
                }

                throw new PlaidApiException("Couldn't sync your bank. Please try again.");
            }

            added.AddRange(page.Added);
            modified.AddRange(page.Modified);
            removed.AddRange(page.Removed);
            cursor = page.NextCursor;
            hasMore = page.HasMore;
        }


        //3. Map
        List<IncomingTransaction> incomingTransactions = [];
        //Map incoming transactions to local memory
        foreach (var a in added)
        {
#pragma warning disable CS0612 // Type or member is obsolete (t.Name): the only place it's read
            incomingTransactions.Add(new IncomingTransaction(
                PlaidTransactionId: a.TransactionId!,
                PlaidAccountId: a.AccountId!,
                Amount: a.Amount ?? 0m,
                Date: a.AuthorizedDate ?? a.Date ?? throw new InvalidOperationException($"Plaid transaction {a.TransactionId} has no date"),
                IsPending: a.Pending ?? false,
                RawName: a.Name ?? string.Empty,
                MerchantName: a.MerchantName ?? a.Name ?? string.Empty,
                MerchantEntityId: a.MerchantEntityId,
                PendingTransactionId: a.PendingTransactionId,
                CategoryPrimary: a.PersonalFinanceCategory?.Primary,
                CategoryDetailed: a.PersonalFinanceCategory?.Detailed));
#pragma warning restore CS0612
        }

        List<ModifiedTransaction> modifiedTransactions = [];
        foreach (var m in modified)
        {
#pragma warning disable CS0612 // Type or member is obsolete (t.Name)
            modifiedTransactions.Add(new ModifiedTransaction(
                PlaidTransactionId: m.TransactionId!,
                PlaidAccountId: m.AccountId!,
                Amount: m.Amount ?? 0m,
                Date: m.AuthorizedDate ?? m.Date ?? throw new InvalidOperationException($"Plaid transaction {m.TransactionId} has no date"),
                IsPending: m.Pending ?? false,
                RawName: m.Name ?? string.Empty,
                MerchantName: m.MerchantName ?? m.Name ?? string.Empty,
                MerchantEntityId: m.MerchantEntityId,
                PendingTransactionId: m.PendingTransactionId,
                CategoryPrimary: m.PersonalFinanceCategory?.Primary,
                CategoryDetailed: m.PersonalFinanceCategory?.Detailed));
#pragma warning restore CS0612
        }

        //Gather deleted rows' IDs for soft deletion
        List<string> removedTransactionIds = removed
            .Where(r => r.TransactionId != null)
            .Select(r => r.TransactionId!)
            .ToList();


        //4. Resolve Accounts: Compare incoming accounts with saved accounts, add any missing accounts, then update existing accounts. 
        /*
        1. Incoming account exists -> Update
        2. Incoming account does not exist:
            1. Check for (Mask + Type + Subtype + Name); exists -> update (move the saved account onto the new Plaid account ID)
            2. Check for matching (Mask + Type + Subtype + Name); doesn't exist -> create
        3. Existing account deleted between syncs -> Remove
        */
        if (balanceResponse.Error == null)
        {
            foreach (var a in balanceResponse.Accounts)
            {
                existingAccounts.TryGetValue(a.AccountId, out var account);

                //1.
                if (account != null)
                {
                    account.CurrentBalance = a.Balances.Current;
                    account.AvailableBalance = a.Balances.Available;
                    account.BalanceLastUpdated = DateTime.UtcNow;
                }

                //2.
                if (account == null)
                {
                    var matched = await _aRepo.ExistingAccountCheck(userId: userId, account: new PlaidAccount(
                        PlaidAccountId: a.AccountId,
                        Name: a.Name,
                        OfficialName: a.OfficialName,
                        Mask: a.Mask,
                        Type: a.Type switch
                        {
                            Going.Plaid.Entity.AccountType.Depository => Core.Entities.AccountType.Depository,
                            Going.Plaid.Entity.AccountType.Credit => Core.Entities.AccountType.Credit,
                            Going.Plaid.Entity.AccountType.Loan => Core.Entities.AccountType.Loan,
                            Going.Plaid.Entity.AccountType.Investment => Core.Entities.AccountType.Investment,
                            _ => Core.Entities.AccountType.Depository
                        },
                        Subtype: a.Subtype?.ToString(),
                        CurrentBalance: a.Balances.Current,
                        AvailableBalance: a.Balances.Available
                    ));

                    if (matched == null)
                    {
                        var temp = new Core.Entities.Account
                        {
                            Id = Guid.NewGuid(),
                            UserId = userId,
                            PlaidItemId = item.Id,
                            PlaidAccountId = a.AccountId,
                            Name = a.Name,
                            OfficialName = a.OfficialName,
                            Mask = a.Mask ?? string.Empty,
                            Type = a.Type switch
                            {
                                Going.Plaid.Entity.AccountType.Depository => Core.Entities.AccountType.Depository,
                                Going.Plaid.Entity.AccountType.Credit => Core.Entities.AccountType.Credit,
                                Going.Plaid.Entity.AccountType.Loan => Core.Entities.AccountType.Loan,
                                Going.Plaid.Entity.AccountType.Investment => Core.Entities.AccountType.Investment,
                                _ => Core.Entities.AccountType.Depository
                            },
                            Subtype = a.Subtype?.ToString(),
                            CurrentBalance = a.Balances.Current,
                            AvailableBalance = a.Balances.Available,
                            BalanceLastUpdated = DateTime.UtcNow,
                            CreatedAt = DateTime.UtcNow
                        };
                        _aRepo.Add(temp);
                        existingAccounts.Add(temp.PlaidAccountId, temp);
                    }
                    else
                    {
                        // Plaid issued a new id for an account we already have: move it onto the new id, keep its Account.Id.
                        var temp = matched.PlaidAccountId;
                        matched.PlaidAccountId = a.AccountId;
                        matched.PlaidItemId = item.Id;
                        matched.Name = a.Name;
                        matched.OfficialName = a.OfficialName;
                        matched.Mask = a.Mask ?? string.Empty;
                        matched.CurrentBalance = a.Balances.Current;
                        matched.AvailableBalance = a.Balances.Available;
                        matched.BalanceLastUpdated = DateTime.UtcNow;
                        matched.DeletedAt = null; // restore if it had been removed
                        existingAccounts.Remove(temp);
                        existingAccounts[matched.PlaidAccountId] = matched;
                    }
                }

            }
            //3.
            foreach (var e in existingAccounts)
            {
                if (!balanceResponse.Accounts.Any(a => a.AccountId == e.Value.PlaidAccountId))
                {
                    await _aRepo.Remove(userId, e.Value.Id);
                    existingAccounts.Remove(e.Value.PlaidAccountId);
                }
            }
        }
        else
        {
            _logger.LogWarning(
                "Plaid balance refresh failed for item {PlaidItemId}: {ErrorCode} {ErrorMessage} (request {RequestId})",
                item.Id, balanceResponse.Error.ErrorCode, balanceResponse.Error.ErrorMessage, balanceResponse.Error.RequestId);
        }

        //5. Resolve Transactions
        List<Guid> transactionReturnObj = [];

        //Call deduplication service on incoming transactions only if there are any transactions to check.
        var addedList = new List<Transaction>();
        var remappedById = new Dictionary<string, Transaction>();
        if (incomingTransactions.Count > 0)
        {
            var accountIds = existingAccounts.Values.Select(a => a.Id);
            var result = await _sds.SyncDedup(userId, incomingTransactions, accountIds, existingAccounts: existingAccounts, categoryCache);
            addedList = result.New;
            remappedById = result.Remapped;
        }

        // Modified: the same Plaid id can appear on more than one page, so keep only the last (newest) version of each.
        var latestModified = modifiedTransactions
            .GroupBy(m => m.PlaidTransactionId)
            .Select(g => g.Last())
            .ToList();

        var existingModified = await _tRepo.GetByPlaidTransactionIdsAsync(userId, latestModified.Select(m => m.PlaidTransactionId), ct);
        // A transaction added earlier in this same sync isn't in the DB yet, so also look in addedList.
        var addedById = addedList.ToDictionary(t => t.PlaidTransactionId!);

        foreach (var m in latestModified)
        {
            if (!existingModified.TryGetValue(m.PlaidTransactionId, out var existing)
                && !remappedById.TryGetValue(m.PlaidTransactionId, out existing)
                && !addedById.TryGetValue(m.PlaidTransactionId, out existing))
            {
                _logger.LogWarning("Modified Plaid transaction {PlaidTransactionId} not found for item {PlaidItemId}; skipped", m.PlaidTransactionId, item.Id);
                continue;
            }

            var (category, categoryDetailed) = ResolveCategories(m.RawName, m.CategoryPrimary, m.CategoryDetailed, categoryCache);

            existing.Amount = m.Amount;
            existing.IsPending = m.IsPending;
            existing.MerchantNameRaw = m.RawName;

            if (!existing.IsMerchantNameLocked)
            {
                existing.MerchantName = m.MerchantName;
                existing.MerchantNameNormalized = m.MerchantName.NormalizeName();
            }

            if (!existing.IsCategoryLocked)
            {
                existing.CategoryId = category?.Id;
                existing.CategoryDetailedId = categoryDetailed?.Id;
            }
        }

        // Removed: soft-delete saved rows. A transaction added and removed within this same sync is just dropped from addedList.
        var existingRemoved = await _tRepo.GetByPlaidTransactionIdsAsync(userId, removedTransactionIds, ct);

        foreach (var id in removedTransactionIds)
        {
            if (existingRemoved.TryGetValue(id, out var existing) || remappedById.TryGetValue(id, out existing))
            {
                existing.DeletedAt = DateTime.UtcNow;
            }
            else if (addedById.Remove(id, out var addedThisSync))
            {
                addedList.Remove(addedThisSync);
            }
        }

        foreach (var temp in addedList)
        {
            _tRepo.Add(temp);
            transactionReturnObj.Add(temp.Id);
        }

        // Modified rows from the DB (ones modified after being added this sync are already covered by addedList above).
        // Skips any that were also removed in this sync.
        foreach (var mod in existingModified.Values.Where(t => t.DeletedAt == null)) transactionReturnObj.Add(mod.Id);


        item.LastSyncedAt = DateTime.UtcNow;
        item.Status = PlaidItemStatus.Active;
        item.ErrorCode = null;
        item.TransactionCursor = cursor;

        await _tRepo.SaveAsync(ct);

        //`transactionList` needs to be returned to the listener for the background service
        //REMINDER: MOVE CHANNEL WRITE TO AFTER FINAL SaveAsync CALL
        _channel.Writer.TryWrite(new SyncCompletedEvent(userId, transactionReturnObj, DateTime.UtcNow));

        return transactionReturnObj;
    }
    // Turns Plaid's category names into Category rows. Anything with "deposit" in the raw name is forced to INCOME.
    // Missing categories are created and cached (staged with _cRepo.Add, saved in the sync's single commit).
    private (Core.Entities.Category? category, Core.Entities.Category? categoryDetailed) ResolveCategories(
        string rawName, string? primary, string? detailed, Dictionary<string, Core.Entities.Category> categoryCache)
    {
        var isDeposit = rawName.Contains("deposit", StringComparison.OrdinalIgnoreCase);
        var categoryName = isDeposit ? "INCOME" : primary ?? string.Empty;
        var detailedCategoryName = isDeposit ? string.Empty : detailed ?? string.Empty;

        Core.Entities.Category? category = null;
        if (!string.IsNullOrEmpty(categoryName) && !categoryCache.TryGetValue(categoryName, out category))
        {
            category = new Core.Entities.Category { Id = Guid.NewGuid(), Name = categoryName, IsSystem = true };
            _cRepo.Add(category);
            categoryCache[categoryName] = category;
        }

        Core.Entities.Category? categoryDetailed = null;
        if (!string.IsNullOrEmpty(detailedCategoryName) && !categoryCache.TryGetValue(detailedCategoryName, out categoryDetailed))
        {
            categoryDetailed = new Core.Entities.Category { Id = Guid.NewGuid(), Name = detailedCategoryName, DetailId = category?.Id, IsSystem = true };
            _cRepo.Add(categoryDetailed);
            categoryCache[detailedCategoryName] = categoryDetailed;
        }

        return (category, categoryDetailed);
    }

    //1. Fetch Accounts
    private async Task<AccountsGetResponse> FetchAccounts(AccountsGetRequest request, PlaidClient client) => await client.AccountsGetAsync(request);

    //2. Fetch Transactions
    private async Task<TransactionsSyncResponse> FetchTransactions(TransactionsSyncRequest request, PlaidClient client) => await client.TransactionsSyncAsync(request);



}