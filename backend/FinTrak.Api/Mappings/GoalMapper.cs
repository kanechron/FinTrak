
using FinTrak.Core.Entities;
using FinTrak.Core.DTOs;
using FinTrak.Core.Interfaces.Repositories;

namespace FinTrak.Api.Mappings;

public class GoalMapper<T>(IAccountRepository aRepo, ILogger<GoalMapper<T>> logger) where T : Goal
{
    private readonly IAccountRepository _aRepo = aRepo;
    private readonly ILogger<GoalMapper<T>> _logger = logger;

    public GoalDto MapToDto(T g)
    {
        return BuildGoalDto(g);
    }

    public List<GoalDto> MapToDtoList(List<T> gList)
    {
        List<GoalDto> returnObj = [];

        foreach (var g in gList)
        {
            returnObj.Add(BuildGoalDto(g));
        }
        return returnObj;
    }

    // Builds a GoalDto from an entity. Linked accounts come from the navigation property,
    // so the query must Include(LinkedAccounts) or the list will be empty.
    private static GoalDto BuildGoalDto(T g)
    {
        return new()
        {
            Id = g.Id,
            Name = g.Name,
            TargetAmount = g.TargetAmount,
            TargetDate = g.TargetDate,
            IsCompleted = g.CompletedAt != null,
            IsActive = g.IsActive,
            CurrentAmount = g.CurrentAmount,
            Priority = g.Priority,
            LinkedAccounts = g.LinkedAccounts.Select(BuildLinkedAccountDto).ToList()
        };
    }

    private static LinkedAccountDto BuildLinkedAccountDto(Account a)
    {
        return new()
        {
            Id = a.Id,
            Name = a.OfficialName ?? a.Name,
            Mask = a.Mask
        };
    }

    // Linked accounts are loaded from the DB (only this user's), so the goal holds real, tracked Account entities.
    public async Task<Goal> MapFromDto(GoalDto g, Guid userId, CancellationToken ct = default)
    {
        var userAccounts = await GetUserAccountsById(userId, ct);
        return BuildGoal(g, ResolveLinkedAccounts(g, userAccounts));
    }

    public async Task<List<Goal>> MapFromDtoList(List<GoalDto> gList, Guid userId, CancellationToken ct = default)
    {
        // One account query for the whole list
        var userAccounts = await GetUserAccountsById(userId, ct);

        List<Goal> returnObj = [];
        foreach (var item in gList)
        {
            returnObj.Add(BuildGoal(item, ResolveLinkedAccounts(item, userAccounts)));
        }
        return returnObj;
    }

    // Builds a Goal entity from a DTO. UserId isn't on the DTO, so the caller sets it from the user's claims.
    // IsCompleted only says whether the goal is done, not when, so a completed goal gets the current time.
    private static Goal BuildGoal(GoalDto g, List<Account> linkedAccounts)
    {
        return new Goal()
        {
            Id = g.Id,
            Name = g.Name,
            TargetAmount = g.TargetAmount,
            TargetDate = g.TargetDate,
            CompletedAt = g.IsCompleted ? DateTime.UtcNow : null,
            IsActive = g.IsActive,
            CurrentAmount = g.CurrentAmount,
            Priority = g.Priority,
            LinkedAccounts = linkedAccounts,
            CreatedAt = DateTime.UtcNow
        };
    }

    private async Task<Dictionary<Guid, Account>> GetUserAccountsById(Guid userId, CancellationToken ct)
    {
        var accounts = await _aRepo.GetByUserIdAsync(userId, ct);
        return accounts.ToDictionary(a => a.Id);
    }

    // Every linked account id must belong to this user; anything else is rejected rather than silently dropped.
    private List<Account> ResolveLinkedAccounts(GoalDto g, Dictionary<Guid, Account> userAccounts)
    {
        var ids = g.LinkedAccounts.Select(a => a.Id).Distinct().ToList();
        var missing = ids.Where(id => !userAccounts.ContainsKey(id)).ToList();

        if (missing.Count > 0)
        {
            _logger.LogWarning("Goal {Id} mapping failed: linked account {Ids} not found for this user", g.Id, missing);
            throw new InvalidOperationException("Invalid linked account");
        }

        return ids.Select(id => userAccounts[id]).ToList();
    }
}
