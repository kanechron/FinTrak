
using FinTrak.Core.Entities;
using FinTrak.Core.DTOs;

namespace FinTrak.Api.Mappings;

// Entity -> DTO only. Accounts are created and updated by the Plaid sync, never from a client DTO,
// and AccountDto merges fields (Name/OfficialName, Type/Subtype), so it can't be mapped back to an Account.
public class AccountMapper<T> where T : Account
{
    public AccountDto MapToDto(T a)
    {
        return BuildAccountDto(a);
    }

    public List<AccountDto> MapToDtoList(List<T> aList)
    {
        List<AccountDto> returnObj = [];

        foreach (var a in aList)
        {
            returnObj.Add(BuildAccountDto(a));
        }
        return returnObj;
    }

    private static AccountDto BuildAccountDto(T a)
    {
        return new()
        {
            Id = a.Id,
            Name = a.OfficialName ?? a.Name,
            Type = a.Subtype ?? a.Type.ToString(),
            Last4 = a.Mask,
            Balance = a.AvailableBalance ?? 0
        };
    }
}
