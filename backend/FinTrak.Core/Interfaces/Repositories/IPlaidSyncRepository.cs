
using FinTrak.Core.Entities;

namespace FinTrak.Core.Interfaces.Repositories;

public interface IPlaidSyncRepository
{
/// <summary>Retrieves all of a user's linked banks</summary>
    Task<List<PlaidItem>?> GetPlaidItems(Guid userId, CancellationToken ct);
/// <summary>Retrieves the access token for Plaid's 'Update Mode', designed to re-link expired bank connections</summary>
    Task<string> GetAccessToken(Guid userId, Guid? itemId, CancellationToken ct = default);
}