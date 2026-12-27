using System.Runtime.InteropServices;
using FinTrak.Core.Entities;
using FinTrak.Core.Exceptions;
using FinTrak.Core.Interfaces.Repositories;
using FinTrak.Core.Utilities;
using FuzzySharp;
using Microsoft.Extensions.Logging;

namespace FinTrak.Infrastructure.Services;

public class SyncDedupService(ITransactionRepository tRepo, IAccountRepository aRepo, ICategoryRepository cRepo, ILogger<SyncDedupService> logger)
{
    private readonly ITransactionRepository _tRepo = tRepo;
    private readonly IAccountRepository _aRepo = aRepo;
    private readonly ICategoryRepository _cRepo = cRepo;
    private readonly ILogger<SyncDedupService> _logger = logger;

    public async Task<SyncDedupResult> SyncDedup(
        Guid userId, 
        List<IncomingTransaction> incoming, 
        IEnumerable<Guid> accountIds, 
        Dictionary<string, Account> existingAccounts, 
        Dictionary<string, Category> categoryCache)
    {
        /*
        Fetch existing transactions
        Loop:
            - Per incoming transaction, take the date range and trim existingTransactions to fit that range.
            - Compare Amount, MerchantName, MerchantEntityId (if both have one), AccountId, Date, and RawName.
            - Add transactions that pass to return object
            - Remove existingTransactions item that matches with any incoming transaction item

        **NOTE** Use Whole string, Partial, TokenSetRatio, and TokenSortRatio from FuzzySharp
        */

        /*
        Trends to take note of:
            - No amounts didn't match. All amounts matched their dupes.
            - The only transaction dupes with differing dates were transfers between accounts.
        */


        var fromDate = incoming.Min(t => t.Date.AddDays(-2));
        var toDate = incoming.Max(t => t.Date.AddDays(2));
        var existingTransactions = await _tRepo.GetFingerprintCandidatesAsync(userId, accountIds, fromDate, toDate);

        const double MatchThreshold = 65;
        var matched = new Dictionary<string, Transaction>();   // incoming PlaidTransactionId -> saved row it duplicates
        var unmatched = new List<IncomingTransaction>();       // genuinely new, to be added

        foreach(var i in incoming)
        {
            var startRange = i.Date.AddDays(-2);
            var endRange = i.Date.AddDays(2);
            var existingRange = existingTransactions.Where(t => t.Date >= startRange && t.Date <= endRange);

            var query = existingRange.Where(t => t.Amount == i.Amount);
            if(i.MerchantEntityId is not null) query = query.Where(t => t.MerchantEntityId == i.MerchantEntityId || t.MerchantEntityId == null);


            query = query.Where(t => t.AccountId == existingAccounts[i.PlaidAccountId].Id);

            double bestScoreRaw = 0;
            double bestScoreMerchant = 0;
            double bestScore = 0;
            int bestDateDiff = int.MaxValue;
            Guid? bestId = null;
            foreach(var q in query)
            {
                var pm = FuzzySharp.PreProcess.PreprocessMode.Full;
                string qMerchant = q.MerchantName ?? string.Empty;
                string qRaw = q.MerchantNameRaw ?? string.Empty;

                int wholeStringMerchant = Fuzz.Ratio(qMerchant, i.MerchantName, pm);
                int partialMerchant = Fuzz.PartialRatio(qMerchant, i.MerchantName, pm);
                int tokenSetMerchant = Fuzz.TokenSetRatio(qMerchant, i.MerchantName, pm);

                int wholeStringRaw = Fuzz.Ratio(qRaw, i.RawName, pm);
                int partialRaw = Fuzz.PartialRatio(qRaw, i.RawName, pm);
                int tokenSetRaw = Fuzz.TokenSetRatio(qRaw, i.RawName, pm);

                double merchantAvg = (wholeStringMerchant + partialMerchant + tokenSetMerchant) / 3.0;
                double rawAvg = (wholeStringRaw + partialRaw + tokenSetRaw) / 3.0;

                // Better of the two names: each covers the other's failures (NFCU filler on raw, renamed merchants)
                double score = Math.Max(merchantAvg, rawAvg);
                int dateDiff = Math.Abs(q.Date!.Value.DayNumber - i.Date.DayNumber);

                // Highest score wins; on a tie (identical twins), the closer date wins
                if (score > bestScore || (score == bestScore && dateDiff < bestDateDiff))
                {
                    bestScore = score;
                    bestScoreRaw = rawAvg;
                    bestScoreMerchant = merchantAvg;
                    bestDateDiff = dateDiff;
                    bestId = q.Id;
                }
            }

            if (bestId is null)
            {
                unmatched.Add(i);
                continue;
            }

            if (bestScore < MatchThreshold)
            {
                // Logged so the threshold can be tuned against real rejections
                _logger.LogDebug("Dedup rejected best candidate {CandidateId} for Plaid transaction {PlaidTransactionId}: score {Score:0.0} (raw {Raw:0.0}, merchant {Merchant:0.0}) below {Threshold}",
                    bestId, i.PlaidTransactionId, bestScore, bestScoreRaw, bestScoreMerchant, MatchThreshold);
                unmatched.Add(i);
                continue;
            }

            // Claim the saved row so no later incoming transaction can match it too
            var bestMatch = existingTransactions.First(t => t.Id == bestId);
            existingTransactions.Remove(bestMatch);

            // Update the tracked saved row in place; the caller's single SaveAsync persists it
            bestMatch.PlaidTransactionId = i.PlaidTransactionId;
            bestMatch.IsPending = i.IsPending;
            if (i.MerchantEntityId is not null) bestMatch.MerchantEntityId = i.MerchantEntityId;

            matched[i.PlaidTransactionId] = bestMatch;
        }

        var returnObj = new List<Transaction>();
        foreach(var item in unmatched)
        {
            var (category, categoryDetailed) = ResolveCategories(item.RawName, item.CategoryPrimary, item.CategoryDetailed, categoryCache);

            returnObj.Add(new Transaction
            {
                Id = Guid.NewGuid(),
                UserId = userId,
                AccountId = existingAccounts[item.PlaidAccountId].Id,
                PlaidTransactionId = item.PlaidTransactionId,
                Amount = item.Amount,
                MerchantNameRaw = item.RawName,
                MerchantName = item.MerchantName,
                MerchantNameNormalized = item.MerchantName.NormalizeName(),
                MerchantEntityId = item.MerchantEntityId,
                Date = item.Date,
                IsPending = item.IsPending,
                IsManual = false,
                DedupStatus = DedupStatus.Accepted,
                CreatedAt = DateTime.UtcNow,
                CategoryId = category?.Id,
                CategoryDetailedId = categoryDetailed?.Id
            });
        }

        return new SyncDedupResult(Remapped: matched, New: returnObj);
    }

    // Maps Plaid's personal_finance_category names to Category rows; "deposit" in the raw name forces INCOME.
    // Missing categories are created and cached (staged with _cRepo.Add, saved in the sync's single commit).
    private (Category? category, Category? categoryDetailed) ResolveCategories(
        string rawName, 
        string? primary, 
        string? detailed, 
        Dictionary<string, Category> categoryCache)
    {
        var isDeposit = rawName.Contains("deposit", StringComparison.OrdinalIgnoreCase);
        var categoryName = isDeposit ? "INCOME" : primary ?? string.Empty;
        var detailedCategoryName = isDeposit ? string.Empty : detailed ?? string.Empty;

        Category? category = null;
        if (!string.IsNullOrEmpty(categoryName) && !categoryCache.TryGetValue(categoryName, out category))
        {
            category = new Category { Id = Guid.NewGuid(), Name = categoryName, IsSystem = true };
            _cRepo.Add(category);
            categoryCache[categoryName] = category;
        }

        Category? categoryDetailed = null;
        if (!string.IsNullOrEmpty(detailedCategoryName) && !categoryCache.TryGetValue(detailedCategoryName, out categoryDetailed))
        {
            categoryDetailed = new Category { Id = Guid.NewGuid(), Name = detailedCategoryName, DetailId = category?.Id, IsSystem = true };
            _cRepo.Add(categoryDetailed);
            categoryCache[detailedCategoryName] = categoryDetailed;
        }

        return (category, categoryDetailed);
    }

}

/// <param name="Remapped">Incoming PlaidTransactionId -> the saved row it duplicates (already updated in place).</param>
/// <param name="New">Genuinely new transactions, ready to stage with Add.</param>
public record SyncDedupResult(Dictionary<string, Transaction> Remapped, List<Transaction> New);