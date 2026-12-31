
using FinTrak.Core.Entities;
using FinTrak.Core.DTOs;

namespace FinTrak.Api.Mappings;

// Entity -> DTO only. Categories are system-defined (created by the Plaid sync), never from a client DTO.
public class CategoryMapper<T> where T : Category
{
    public CategoryDto MapToDto(T c)
    {
        return BuildCategoryDto(c);
    }

    public List<CategoryDto> MapToDtoList(List<T> cList)
    {
        List<CategoryDto> returnObj = [];

        foreach (var c in cList)
        {
            returnObj.Add(BuildCategoryDto(c));
        }
        return returnObj;
    }

    private static CategoryDto BuildCategoryDto(T c)
    {
        return new()
        {
            Id = c.Id,
            Name = c.Name,
            DetailId = c.DetailId
        };
    }
}
