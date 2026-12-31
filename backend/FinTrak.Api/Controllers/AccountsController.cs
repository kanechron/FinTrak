using Microsoft.AspNetCore.Mvc;
using FinTrak.Core.Entities;
using FinTrak.Core.Interfaces.Repositories;
using FinTrak.Api.Mappings;

namespace FinTrak.Api.Controllers
{
    public class AccountsController(IAccountRepository repo, AccountMapper<Account> mapper) : ApiBaseController
    {
        private readonly IAccountRepository _repo = repo;
        private readonly AccountMapper<Account> _mapper = mapper;

        [HttpGet("get-accounts")]
        public async Task<IActionResult> GetAccounts(CancellationToken cancellationToken)
        {
            var accounts = await _repo.GetByUserIdAsync(GetUserId(), cancellationToken);
            return Ok(_mapper.MapToDtoList(accounts));
        }
    }
}
