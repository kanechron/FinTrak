
using FinTrak.Core.Entities;
using FinTrak.Core.DTOs;
using FinTrak.Core.Interfaces.Repositories;
using FinTrak.Core.Utilities;

namespace FinTrak.Api.Mappings;

public class TransactionMapper<T>(ICategoryRepository cRepo, ILogger<TransactionMapper<T>> logger) where T : Transaction
{
    private readonly ICategoryRepository _cRepo = cRepo;
    private readonly ILogger<TransactionMapper<T>> _logger = logger;
    public TransactionDto MapToDto(T t)
    {
        return BuildTransactionDto(t);
    }

    public List<TransactionDto> MapToDtoList(List<T> tList)
    {
        List<TransactionDto> returnObj = [];

        foreach (var t in tList)
        {
            returnObj.Add(BuildTransactionDto(t));
        }
        return returnObj;
    }

    // Builds a TransactionDto from an entity. Category names come from the navigation properties,
    // so the query must Include(Category) and Include(CategoryDetailed) or they'll read as Uncategorized/null.
    private static TransactionDto BuildTransactionDto(T t)
    {
        return new()
        {
            Id = t.Id,
            AccountId = t.AccountId,
            Date = t.Date.HasValue ? t.Date.Value.ToString("yyyy-MM-dd") : "",
            Merchant = t.MerchantName ?? t.MerchantNameRaw ?? "",
            Amount = t.Amount,
            Category = t.Category?.Name ?? "Uncategorized",
            CategoryDetailed = t.CategoryDetailed?.Name,
            CategoryId = t.CategoryId,
            CategoryDetailedId = t.CategoryDetailedId,
            Pending = t.IsPending,
            Exclusions = t.Exclusions
        };
    }

    public async Task<Transaction> MapFromDto(TransactionDto t)
    {
        await EnsureCategoryExists(t.CategoryId, t.Id);
        return BuildTransaction(t);
    }

    public async Task<List<Transaction>> MapFromDtoList(List<TransactionDto> tList)
    {
        List<Guid> newList = [];
        foreach(var item in tList.Select(c => new {c.CategoryId, c.Id}))
        {
            if(item.CategoryId is not null) newList.Add((Guid)item.CategoryId);
            else throw new InvalidOperationException("Invalid Transaction");
        }
        await EnsureCategoriesExist(newList);

        List<Transaction> returnObj = [];
        foreach(var item in tList)
        {
            returnObj.Add(BuildTransaction(item));
        }
        return returnObj;
    }

    // Builds a manual Transaction entity from a DTO. No validation: callers check categories first.
    private static Transaction BuildTransaction(TransactionDto t)
    {
        return new Transaction()
        {
            Id = t.Id,
            AccountId = t.AccountId,
            Date = DateOnly.Parse(t.Date),
            PlaidTransactionId = null,
            MerchantName = t.Merchant,
            MerchantNameRaw = t.Merchant,
            MerchantNameNormalized = t.Merchant.NormalizeName(),
            MerchantEntityId = null,
            Amount = t.Amount,
            CategoryId = t.CategoryId,
            CategoryDetailedId = t.CategoryDetailedId,
            IsPending = t.Pending,
            IsManual = true,
            IsMerchantNameLocked = false,
            IsCategoryLocked = false,
            DedupStatus = DedupStatus.Accepted,
            CreatedAt = DateTime.UtcNow,
        };
    }

    public async Task EnsureCategoryExists(Guid? id, Guid transId)
    {
        if (id is null)
        {
            _logger.LogWarning("Transaction {Id} mapping failed: {Method} was called with a null category id", transId, nameof(EnsureCategoryExists));
            throw new InvalidOperationException("Invalid Category");
        }

        if (!await _cRepo.ExistsAsync(id.Value))
        {
            _logger.LogWarning("Transaction {Id} mapping failed: category {CategoryId} does not exist", transId, id);
            throw new InvalidOperationException("Invalid Category");
        }
    }

    public async Task EnsureCategoriesExist(List<Guid> ids)
    {
        if (ids.Count is 0)
        {
            _logger.LogWarning("Transaction mapping failed: {Method} was called with an insufficient number of category ids", nameof(EnsureCategoriesExist));
            throw new InvalidOperationException("Invalid Categories");
        }
        var (exist, missing) = await _cRepo.ListExistsAsync(ids);
        if (!exist)
        {
            if (missing.Count == 1)
            {
                _logger.LogWarning("Transaction mapping failed : Category {Ids} not found", missing);
                throw new InvalidOperationException("Invalid Category detected");
            }

            if (missing.Count is > 1)
            {
                _logger.LogWarning("Transaction mapping failed : Category {Ids} not found", missing);
                throw new InvalidOperationException("Invalid Category detected");
            }
        }
    }
}