using FinTrak.Core.Entities;

namespace FinTrak.Core.Interfaces.Repositories;

public interface IAccountRepository
{
    /// <summary>Retrieves all of a user's accounts</summary>
    Task<List<Account>> GetByUserIdAsync(Guid userId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Fetches the user's accounts matching <paramref name="item"/>.Id, keyed by Plaid account ID.</summary>
    /// <param name="userId"></param>
    /// <param name="item"></param>
    /// <param name="ct"></param>
    /// <returns></returns>
    Task<Dictionary<string, Account>> GetByPlaidItemIdAsync(Guid userId, PlaidItem item, CancellationToken ct = default);

    /// <summary>Fetches the user's accounts matching <paramref name="plaidAccountIds"/>, keyed by Plaid account ID.</summary>
    Task<Dictionary<string, Account>> GetByPlaidAccountIdsAsync(Guid userId, IEnumerable<string?> plaidAccountIds, CancellationToken cancellationToken = default);

    /// <summary>
    /// Checks to see if an account exists during Sync
    /// </summary>
    /// <param name="userId"></param>
    /// <param name="account"></param>
    /// <returns></returns>
    Task<Account?> ExistingAccountCheck(Guid userId, PlaidAccount account);

    /// <summary>Stages a new account. Does not save.</summary>
    void Add(Account account);
    /// <summary>Removes a user's account</summary>
    Task Remove(Guid userId, Guid id);
}
