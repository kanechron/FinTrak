using Microsoft.AspNetCore.Mvc;
using FinTrak.Core.Entities;
using FinTrak.Core.Interfaces.Repositories;
using FinTrak.Core.Interfaces.Services;
using FinTrak.Api.Validation;
using Going.Plaid.User;
using FinTrak.Api.Mappings;

namespace FinTrak.Api.Controllers
{
    public class BillsController(IBillRepository repo, IBillDetectionService billDetectionService, TransactionMapper<Transaction> tMapper, BillMapper<Bill> bMapper, BillValidator validator) : ApiBaseController
    {
        private readonly IBillRepository _repo = repo;
        private readonly IBillDetectionService _billDetectionService = billDetectionService;
        private readonly TransactionMapper<Transaction> _tMapper = tMapper;
        private readonly BillMapper<Bill> _bMapper = bMapper;
        private readonly BillValidator _validator = validator;

        [HttpGet("get-bills")]
        public async Task<IActionResult> GetBills(CancellationToken cancellationToken)
        {
            var bills = await _repo.GetByUserIdAsync(GetUserId(), cancellationToken);
            return Ok(_bMapper.MapToDtoList(bills));
        }

        [HttpGet("get-bills-history")]
        public async Task<IActionResult> GetBillsHistory([FromQuery] Guid billId)
        {
         var billHistory = await _repo.GetBillHistoryAsync(GetUserId(), billId);
         return Ok(_tMapper.MapToDtoList(billHistory));
        }

        [HttpPost("add-bill")]
        public async Task<IActionResult> AddBill([FromBody] Bill bill, CancellationToken cancellationToken)
        {
            var validation = await _validator.ValidateAsync(bill, cancellationToken);
            if (!validation.IsValid)
            {
                return ValidationError(validation.ToDictionary(), "Please fix the errors below.");
            }

            var newBill = new Bill
            {
                UserId = GetUserId(),
                Name = bill.Name,
                DisplayName = bill.DisplayName,
                Amount = bill.Amount,
                CategoryId = bill.CategoryId,
                Frequency = bill.Frequency,
                DueDay = bill.DueDay,
                CustomDate = bill.CustomDate,
                LastPaidDate = bill.LastPaidDate,
                IsAutoPay = bill.IsAutoPay,
                // Manually-added bills are always Accepted — Pending is reserved for auto-detected suggestions
                // awaiting confirmation (see BillsAutoDetectService), which don't go through this endpoint.
                Status = BillStatus.Accepted
            };
            
            await _repo.AddAsync(newBill, cancellationToken);
            return Ok(new { message = "Bill added successfully.", billId = newBill.Id });
        }

        [HttpPatch("update-bill/{id}")]
        public async Task<IActionResult> UpdateBill(Guid id, [FromBody] Bill updatedBill, CancellationToken cancellationToken)
        {
            var existingBill = await _repo.GetByIdAsync(id, cancellationToken);
            if (existingBill == null) return NotFound("Bill not found.");
            if (existingBill.UserId != GetUserId()) return Forbid();

            existingBill.Name = !string.IsNullOrEmpty(updatedBill.Name) ? updatedBill.Name : existingBill.Name;
            existingBill.DisplayName = !string.IsNullOrEmpty(updatedBill.DisplayName) ? updatedBill.DisplayName : existingBill.DisplayName;
            existingBill.Amount = updatedBill.Amount != 0 ? updatedBill.Amount : existingBill.Amount;
            existingBill.CategoryId = updatedBill.CategoryId != Guid.Empty ? updatedBill.CategoryId : existingBill.CategoryId;
            existingBill.Frequency = updatedBill.Frequency != 0 ? updatedBill.Frequency : existingBill.Frequency;
            existingBill.Status = updatedBill.Status != 0 ? updatedBill.Status : existingBill.Status;
            existingBill.DueDay = updatedBill.DueDay ?? existingBill.DueDay;
            existingBill.CustomDate = updatedBill.CustomDate ?? existingBill.CustomDate;
            existingBill.LastPaidDate = updatedBill.LastPaidDate ?? existingBill.LastPaidDate;
            existingBill.IsAutoPay = updatedBill.IsAutoPay;

            await _repo.SaveAsync(cancellationToken);
            return Ok(new { message = "Bill updated successfully." });
        }

        [HttpDelete("delete-bill/{id}")]
        public async Task<IActionResult> DeleteBill(Guid id, CancellationToken cancellationToken)
        {
            var existingBill = await _repo.GetByIdAsync(id, cancellationToken);
            if (existingBill == null) return NotFound("Bill not found.");
            if (existingBill.UserId != GetUserId()) return Forbid();

            existingBill.DeletedAt = DateTime.UtcNow;
            await _repo.SaveAsync(cancellationToken);
            return Ok(new { message = "Bill deleted successfully." });
        }

        [HttpGet("get-suggestions")]
        public async Task<IActionResult> GetSuggestions(CancellationToken cancellationToken)
        {
            var userId = GetUserId();
            var suggestions = await _billDetectionService.DetectAsync(userId, cancellationToken);
            return Ok(suggestions);
        }
    }
}
