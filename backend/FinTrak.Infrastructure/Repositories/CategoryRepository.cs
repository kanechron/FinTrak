using Microsoft.EntityFrameworkCore;
using FinTrak.Core.Entities;
using FinTrak.Core.Interfaces.Repositories;
using FinTrak.Infrastructure.Persistance;

namespace FinTrak.Infrastructure.Repositories;

public class CategoryRepository(FinTrakDbContext db) : ICategoryRepository
{
    private readonly FinTrakDbContext _db = db;

    public async Task<Category> GetCategoryAsync(Guid id, CancellationToken ct) => await _db.Categories.Where(c => c.Id == id).FirstAsync();
    public async Task<List<Category>> GetAllAsync(CancellationToken cancellationToken = default) =>
        await _db.Categories.ToListAsync(cancellationToken);
    public async Task<List<Category>> GetParentsAsync(CancellationToken cancellationToken = default) =>
        await _db.Categories.Where(c => c.DetailId == null).ToListAsync(cancellationToken);
    public async Task<List<Category>> GetDetailedAsync(CancellationToken cancellationToken = default) =>
        await _db.Categories.Where(c => c.DetailId != null).ToListAsync(cancellationToken);
    public async Task<bool> ExistsAsync(Guid id, CancellationToken cancellationToken) => await _db.Categories.Where(c => c.Id == id).AnyAsync(cancellationToken);

    public async Task<(bool AllExist, List<Guid> missingIds)> ListExistsAsync(List<Guid> ids, CancellationToken ct) {
        var count = await _db.Categories.Where(c => ids.Contains(c.Id)).Select(c => c.Id).Distinct().ToListAsync(ct);
        if(count.Count != ids.Distinct().Count())
        {
            var missing = ids.Where(c => !count.Contains(c)).Distinct().ToList();
            return (false, missing);
        }
        else return (true, new());
        }

    public void Add(Category category) =>
        _db.Categories.Add(category);
}
