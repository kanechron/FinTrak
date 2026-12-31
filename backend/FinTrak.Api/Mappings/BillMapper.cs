
using FinTrak.Core.Entities;
using FinTrak.Core.DTOs;
using FinTrak.Core.Interfaces.Repositories;

namespace FinTrak.Api.Mappings;

public class BillMapper<T>(ICategoryRepository cRepo, ILogger<BillMapper<T>> logger) where T : Bill
{
    private readonly ICategoryRepository _cRepo = cRepo;
    private readonly ILogger<BillMapper<T>> _logger = logger;

    public BillDto MapToDto(T b)
    {
        return BuildBillDto(b);
    }

    public List<BillDto> MapToDtoList(List<T> bList)
    {
        List<BillDto> returnObj = [];

        foreach (var b in bList)
        {
            returnObj.Add(BuildBillDto(b));
        }
        return returnObj;
    }

    // Builds a BillDto from an entity. The category name comes from the navigation property,
    // so the query must Include(Category) or it'll read as null.
    private static BillDto BuildBillDto(T b)
    {
        return new()
        {
            Id = b.Id,
            Name = b.Name,
            DisplayName = b.DisplayName,
            Amount = b.Amount,
            CategoryId = b.CategoryId,
            Category = b.Category?.Name,
            Frequency = b.Frequency,
            Status = b.Status,
            DueDay = b.DueDay,
            CustomDate = b.CustomDate,
            LastPaidDate = b.LastPaidDate,
            NextDueDate = ComputeNextDueDate(b),
            IsAutoPay = b.IsAutoPay,
            IsAutoDetected = false
        };
    }

    public async Task<Bill> MapFromDto(BillDto b)
    {
        await EnsureCategoryExists(b.CategoryId, b.Id);
        return BuildBill(b);
    }

    public async Task<List<Bill>> MapFromDtoList(List<BillDto> bList)
    {
        // A bill's category is optional, so only the ones that are set get checked
        var ids = bList.Where(b => b.CategoryId is not null).Select(b => b.CategoryId!.Value).Distinct().ToList();
        if (ids.Count > 0) await EnsureCategoriesExist(ids);

        List<Bill> returnObj = [];
        foreach (var item in bList)
        {
            returnObj.Add(BuildBill(item));
        }
        return returnObj;
    }

    // Builds a Bill entity from a DTO. No validation: callers check categories first.
    // UserId isn't on the DTO, so the caller sets it from the user's claims.
    // NextDueDate and IsAutoDetected are computed for display only and aren't stored.
    private static Bill BuildBill(BillDto b)
    {
        return new Bill()
        {
            Id = b.Id,
            Name = b.Name,
            DisplayName = b.DisplayName,
            Amount = b.Amount,
            CategoryId = b.CategoryId,
            Frequency = b.Frequency,
            Status = b.Status,
            DueDay = b.DueDay,
            CustomDate = b.CustomDate,
            LastPaidDate = b.LastPaidDate,
            IsAutoPay = b.IsAutoPay,
            CreatedAt = DateTime.UtcNow
        };
    }

    // Unlike transactions, a bill doesn't need a category: null passes, but a set id must exist.
    public async Task EnsureCategoryExists(Guid? id, Guid billId)
    {
        if (id is null) return;

        if (!await _cRepo.ExistsAsync(id.Value))
        {
            _logger.LogWarning("Bill {Id} mapping failed: category {CategoryId} does not exist", billId, id);
            throw new InvalidOperationException("Invalid Category");
        }
    }

    public async Task EnsureCategoriesExist(List<Guid> ids)
    {
        var (exist, missing) = await _cRepo.ListExistsAsync(ids);
        if (!exist)
        {
            _logger.LogWarning("Bill mapping failed: Category {Ids} not found", missing);
            throw new InvalidOperationException("Invalid Category detected");
        }
    }

    private static DateOnly? ComputeNextDueDate(Bill b)
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        return b.Frequency switch
        {
            BillFrequency.Custom => b.CustomDate,
            BillFrequency.Monthly when b.DueDay.HasValue => NextOccurrence(today, b.DueDay.Value, 1),
            BillFrequency.Quarterly when b.DueDay.HasValue => NextOccurrence(today, b.DueDay.Value, 3),
            BillFrequency.Yearly when b.DueDay.HasValue => NextOccurrence(today, b.DueDay.Value, 12),
            BillFrequency.Weekly => b.LastPaidDate?.AddDays(7) ?? today,
            BillFrequency.BiWeekly => b.LastPaidDate?.AddDays(14) ?? today,
            _ => null
        };
    }

    private static DateOnly NextOccurrence(DateOnly today, int dueDay, int monthInterval)
    {
        var candidate = new DateOnly(today.Year, today.Month, Math.Min(dueDay, DateTime.DaysInMonth(today.Year, today.Month)));
        if (candidate < today)
        {
            var next = today.AddMonths(monthInterval);
            candidate = new DateOnly(next.Year, next.Month, Math.Min(dueDay, DateTime.DaysInMonth(next.Year, next.Month)));
        }
        return candidate;
    }
}
