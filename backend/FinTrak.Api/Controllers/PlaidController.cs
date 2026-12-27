using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Authorization;
using FinTrak.Api.Utilities;
using FinTrak.Infrastructure.Persistance;
using System.Security.Claims;
using Going.Plaid;
using Microsoft.EntityFrameworkCore;
using FinTrak.Core.Entities;
using Microsoft.AspNetCore.RateLimiting;
using System.Text.Json.Serialization;
using FinTrak.Core.Interfaces.Events;
using FinTrak.Core.Interfaces.Services;
using System.Threading.Channels;
using FinTrak.Core.Interfaces.Repositories;
using FinTrak.Core.Exceptions;

namespace FinTrak.Api.Controllers
{
    /// <summary>
    /// Handles Plaid bank integration.
    ///
    /// Flow summary:
    ///   1. POST /plaid/link-token - creates a Plaid link token for the frontend Link UI
    ///   2. POST /plaid/exchange-token - exchanges the public token from Link for a permanent access token
    ///   3. POST /plaid/sync - syncs transactions for all linked items
    /// </summary>
    [ApiController]
    [Route("plaid")]
    [Authorize]
    public class PlaidController(FinTrakDbContext db, Channel<IRuleTriggerEvent> channel, IPlaidSyncService syncSvc, IPlaidSyncRepository plaidSyncRepo, ILogger<PlaidController> logger) : ControllerBase
    {
        private readonly FinTrakDbContext _db = db;
        private readonly Channel<IRuleTriggerEvent> _channel = channel;
        private readonly IPlaidSyncService _syncSvc = syncSvc;
        private readonly IPlaidSyncRepository _plaidSyncRepo = plaidSyncRepo;
        private readonly ILogger<PlaidController> _logger = logger;


        private Guid GetUserId() =>
            Guid.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);


        #region Linking
        /// <summary>
        /// Creates a Plaid link token for the frontend Link UI.
        /// The frontend passes this token to Plaid's Link widget to initiate the bank connection flow.
        /// </summary>
        /// <remarks>
        /// <b>Pipelines:<br/></b>
        /// Connecting New Bank <i>(itemId missing)</i> <br/>
        /// Reconnecting Expired Bank <i>(itemId present)</i>
        /// </remarks>
        [HttpPost("link-token/{itemId?}")]
        public async Task<IActionResult> CreateLinkToken([FromServices] PlaidClient plaid, Guid? itemId)
        {
            var response = new Going.Plaid.Link.LinkTokenCreateResponse();
            if (itemId != null)
            {
                var accToken = await _plaidSyncRepo.GetAccessToken(GetUserId(), itemId);
                response = await plaid.LinkTokenCreateAsync(new Going.Plaid.Link.LinkTokenCreateRequest
                {
                    User = new Going.Plaid.Entity.LinkTokenCreateRequestUser
                    {
                        ClientUserId = GetUserId().ToString()
                    },
                    ClientName = "FinTrak",
                    AccessToken = accToken,
                    Products = null,
                    Language = Going.Plaid.Entity.Language.English,
                    CountryCodes = [Going.Plaid.Entity.CountryCode.Us],
                    Webhook = "https://fintrak.org/api/plaid/webhook",
                    Transactions = new Going.Plaid.Entity.LinkTokenTransactions { DaysRequested = 730 }
                });

                if (response.Error != null)
                {
                    _logger.LogWarning("Plaid token creation failed: {ErrorCode} {ErrorMessage} (request {RequestId})",
                    response.Error.ErrorCode, response.Error.ErrorMessage, response.Error.RequestId);
                    throw new PlaidApiException("Couldn't connect your bank. Please try again.", response.Error.ErrorCode.ToString());
                }

                return Ok(new { link_token = response.LinkToken });
            }

            response = await plaid.LinkTokenCreateAsync(new Going.Plaid.Link.LinkTokenCreateRequest
            {
                User = new Going.Plaid.Entity.LinkTokenCreateRequestUser
                {
                    ClientUserId = GetUserId().ToString()
                },
                ClientName = "FinTrak",
                Products = [Going.Plaid.Entity.Products.Transactions],
                Language = Going.Plaid.Entity.Language.English,
                CountryCodes = [Going.Plaid.Entity.CountryCode.Us],
                Webhook = "https://fintrak.org/api/plaid/webhook",
                Transactions = new Going.Plaid.Entity.LinkTokenTransactions { DaysRequested = 730 }
            });

            if (response.Error != null)
            {
                _logger.LogWarning("Plaid token creation failed: {ErrorCode} {ErrorMessage} (request {RequestId})",
                response.Error.ErrorCode, response.Error.ErrorMessage, response.Error.RequestId);
                throw new PlaidApiException("Couldn't connect your bank. Please try again.", response.Error.ErrorCode.ToString());
            }

            return Ok(new { link_token = response.LinkToken });
        }

        /// <summary>
        /// Exchanges a public token from Plaid Link for a permanent access token.
        /// Creates a PlaidItem record and fetches the user's accounts from that institution.
        /// </summary>
        [HttpPost("exchange-token")]
        public async Task<IActionResult> ExchangeToken(
            [FromBody] ExchangeTokenRequest request,
            [FromServices] PlaidClient plaid)
        {
            // Exchange the short-lived public token for a permanent access token
            var exchangeResponse = await plaid.ItemPublicTokenExchangeAsync(
                new Going.Plaid.Item.ItemPublicTokenExchangeRequest
                {
                    PublicToken = request.PublicToken
                });

            if (exchangeResponse.Error != null)
            {
                _logger.LogWarning("Plaid token exchange failed: {ErrorCode} {ErrorMessage} (request {RequestId})",
                    exchangeResponse.Error.ErrorCode, exchangeResponse.Error.ErrorMessage, exchangeResponse.Error.RequestId);
                throw new PlaidApiException("Couldn't connect your bank. Please try again.", exchangeResponse.Error.ErrorCode?.ToString());
            }

            // Fetch institution details so we can store a human-readable name
            var itemResponse = await plaid.ItemGetAsync(
                new Going.Plaid.Item.ItemGetRequest
                {
                    AccessToken = exchangeResponse.AccessToken
                });

            var institutionName = itemResponse.Item.InstitutionId ?? "Unknown Institution";

            // If this already exists, don't create a duplicate
            var existingItem = await _db.PlaidItems
                .IgnoreQueryFilters()
                .FirstOrDefaultAsync(p => p.PlaidItemId == exchangeResponse.ItemId);
            if (existingItem != null)
                return Ok(new { message = "Bank already connected." });

            // Create the PlaidItem record
            var plaidItem = new FinTrak.Core.Entities.PlaidItem
            {
                Id = Guid.NewGuid(),
                UserId = GetUserId(),
                PlaidItemId = exchangeResponse.ItemId,
                AccessToken = exchangeResponse.AccessToken,
                InstitutionId = itemResponse.Item.InstitutionId ?? string.Empty,
                InstitutionName = institutionName,
                Status = FinTrak.Core.Entities.PlaidItemStatus.Active,
                CreatedAt = DateTime.UtcNow
            };

            _db.PlaidItems.Add(plaidItem);


            await _db.SaveChangesAsync();

            return Ok(new { item_id = plaidItem.Id });
        }
        public record ExchangeTokenRequest(string PublicToken);
        #endregion


        #region Syncing
        /// <summary>
        /// Syncs transactions for all of the user's linked Plaid items.
        /// Uses Plaid's cursor-based sync only fetches changes since the last sync.
        /// </summary>
        [HttpPost("sync")]
        [EnableRateLimiting("expensive")]
        public async Task<IActionResult> Sync(CancellationToken ct)
        {

            var userId = GetUserId();
            await _syncSvc.SyncAsync(userId, ct);
            await _db.SaveChangesAsync(ct);
            return Ok();
        }

        
        [HttpPost("webhook")]
        [AllowAnonymous]
        public async Task<IActionResult> Webhook([FromBody] PlaidWebhookPayload payload, [FromServices] PlaidClient plaid, CancellationToken ct)
        {
            if (payload.WebhookType != "TRANSACTIONS") return Ok();
            if (payload.WebhookCode is not ("INITIAL_UPDATE" or "HISTORICAL_UPDATE" or "SYNC_UPDATES_AVAILABLE")) return Ok();

            var item = await _db.PlaidItems.FirstOrDefaultAsync(p => p.PlaidItemId == payload.ItemId, ct);
            if (item == null) return Ok();

            await _syncSvc.SyncAsync(item.UserId, ct);
            await _db.SaveChangesAsync(ct);

            return Ok();
        }

        #endregion


        #region Managing Connections
        /// <summary>
        /// Lists the user's connected banks (Plaid items).
        /// </summary>
        [HttpGet("items")]
        public async Task<IActionResult> GetItems(CancellationToken ct)
        {
            var items = await _db.PlaidItems
                .Where(p => p.UserId == GetUserId())
                .Select(p => new { id = p.Id, institutionName = p.InstitutionName, status = p.Status.ToString(), errorCode = p.ErrorCode })
                .ToListAsync(ct);

            return Ok(items);
        }

        /// <summary>
        /// Unlinks a connected bank. Revokes the Plaid access token (tolerating an
        /// already-revoked item) and soft-deletes the PlaidItem and its Accounts.
        /// </summary>
        [HttpDelete("unlink/{plaidItemId}")]
        public async Task<IActionResult> UnlinkItem(Guid plaidItemId, [FromServices] PlaidClient plaid, CancellationToken ct)
        {
            var userId = GetUserId();
            var item = await _db.PlaidItems.FirstOrDefaultAsync(p => p.Id == plaidItemId && p.UserId == userId, ct);
            if (item == null) return NotFound(new { error = "Bank connection not found" });

            await PlaidRevocation.RevokeItemAsync(plaid, item.AccessToken);

            await _db.Accounts
                .Where(a => a.PlaidItemId == item.Id && a.DeletedAt == null)
                .ExecuteUpdateAsync(s => s.SetProperty(a => a.DeletedAt, DateTime.UtcNow), ct);

            await _db.SyncQueue
                .Where(s => s.PlaidItemId == item.Id)
                .ExecuteDeleteAsync(ct);

            item.DeletedAt = DateTime.UtcNow;
            await _db.SaveChangesAsync(ct);


            return Ok();
        }



        [HttpPost("update-webhook")]
        public async Task<IActionResult> UpdateWebhook([FromServices] PlaidClient plaid, CancellationToken ct)
        {
            var items = await _db.PlaidItems.Where(p => p.UserId == GetUserId()).ToListAsync(ct);

            foreach (var item in items)
            {
                await plaid.ItemWebhookUpdateAsync(new Going.Plaid.Item.ItemWebhookUpdateRequest
                {
                    AccessToken = item.AccessToken,
                    Webhook = "https://fintrak.org/api/plaid/webhook"
                });
            }

            return Ok();
        }
        public record PlaidWebhookPayload(
        [property: JsonPropertyName("webhook_type")] string WebhookType,
        [property: JsonPropertyName("webhook_code")] string WebhookCode,
        [property: JsonPropertyName("item_id")] string ItemId
        );
        #endregion
    }
}
