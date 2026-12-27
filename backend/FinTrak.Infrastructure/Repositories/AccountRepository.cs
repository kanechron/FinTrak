using Microsoft.EntityFrameworkCore;
using FinTrak.Core.Entities;
using FinTrak.Core.Interfaces.Repositories;
using FinTrak.Infrastructure.Persistance;
using FinTrak.Core.Exceptions;
using Microsoft.Extensions.Logging;

namespace FinTrak.Infrastructure.Repositories;

public class AccountRepository(FinTrakDbContext db, ILogger<AccountRepository> logger) : IAccountRepository
{
    private readonly FinTrakDbContext _db = db;
    private readonly ILogger<AccountRepository> _logger = logger;

    public async Task<List<Account>> GetByUserIdAsync(Guid userId, CancellationToken cancellationToken = default) =>
        await _db.Accounts
            .Where(a => a.DeletedAt == null && a.UserId == userId)
            .OrderBy(a => a.Name)
            .ToListAsync(cancellationToken);

    public async Task<Dictionary<string, Account>> GetByPlaidItemIdAsync(Guid userId, PlaidItem item, CancellationToken ct) =>
        await _db.Accounts
            .Where(a => a.DeletedAt == null && a.UserId == userId && a.PlaidItemId == item.Id)
            .OrderBy(a => a.Name)
            .ToDictionaryAsync(a => a.PlaidAccountId, ct);

    public async Task<Dictionary<string, Account>> GetByPlaidAccountIdsAsync(Guid userId, IEnumerable<string?> plaidAccountIds, CancellationToken cancellationToken = default) =>
        await _db.Accounts
            .Where(a => a.UserId == userId && plaidAccountIds.Contains(a.PlaidAccountId))
            .ToDictionaryAsync(a => a.PlaidAccountId, cancellationToken);

    /// <summary>
    /// Checks for pre-existing account by matching <paramref name="Mask"/>, <paramref name="Name"/>, <paramref name="Type"/>, and <paramref name="Subtype"/> fields on incoming account
    /// </summary>
    /// <param name="userId"></param>
    /// <param name="i"></param>
    /// <returns></returns>
    public async Task<Account?> ExistingAccountCheck(Guid userId, PlaidAccount i)
    {
        //'i' is the incoming account
        // Includes soft-deleted accounts (IgnoreQueryFilters bypasses the global DeletedAt filter) so a removed account
        // that comes back is restored with its history instead of duplicated. Active accounts are checked first.
        var existingAccounts = await _db.Accounts
            .IgnoreQueryFilters()
            .Where(a => a.UserId == userId)
            .OrderBy(a => a.DeletedAt != null)
            .ToListAsync();
        foreach (var acct in existingAccounts)
        {
            var sameName = acct.Name == i.Name;
            var sameType = acct.Type.ToString() == i.Type.ToString();
            var sameSubtype = acct.Subtype == i.Subtype?.ToString();

            // Primary: all four. Mask is saved as "" when Plaid sends null, so only use it when the incoming one has a value.
            if (!string.IsNullOrEmpty(i.Mask))
            {
                if (acct.Mask == i.Mask && sameName && sameType && sameSubtype)
                    return acct;
            }
            // Backup: no incoming mask, so Name + Type + Subtype.
            else if (sameName && sameType && sameSubtype)
            {
                return acct;
            }
        }
        return null;
    }

    public void Add(Account account) =>
        _db.Accounts.Add(account);

    public async Task Remove(Guid userId, Guid id)
    {
        var remove = await _db.Accounts.Where(a => a.DeletedAt == null && a.UserId == userId && a.Id == id).FirstOrDefaultAsync();

        if(remove is null)
        {
            _logger.LogWarning("Account {AccountId} not found for user {UserId} (already removed or doesn't exist)", id, userId);
            throw new NotFoundException("Account not found.");
        }

        remove.DeletedAt = DateTime.UtcNow;
    }
}
