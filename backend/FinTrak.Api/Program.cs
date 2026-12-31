using FinTrak.Infrastructure.Persistance;
using FinTrak.Infrastructure.BackgroundServices;
using Serilog;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.EntityFrameworkCore;
using FinTrak.Api.Middleware;
using Going.Plaid;
using Microsoft.AspNetCore.Mvc;
using FinTrak.Core.BackgroundServices;
using Microsoft.AspNetCore.HttpOverrides;
using Anthropic.SDK;
using FinTrak.Infrastructure.Services;
using FinTrak.Infrastructure.Repositories;
using FinTrak.Infrastructure.Utilities;
using FinTrak.Core.Interfaces.Events;
using FinTrak.Core.Interfaces.Repositories;
using FinTrak.Core.Interfaces.Services;
using FluentValidation;
using System.Threading.RateLimiting;
using FinTrak.Api.Validation;
using System.Threading.Channels;
using FinTrak.Infrastructure.EventHandlers;
using FinTrak.Core.Entities;

// Load environment variables from .env before anything else.
// All configuration (DB, auth, Plaid, etc.) is sourced from environment variables,
// never hardcoded or committed to source control.
LoadEnv();


var builder = WebApplication.CreateBuilder(args);

builder.Host.UseSerilog((ctx, cfg) => cfg.ReadFrom.Configuration(ctx.Configuration));

builder.Services.AddRateLimiter(options =>
{
    options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
        RateLimitPartition.GetFixedWindowLimiter(
            context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 100,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0
            }));

    options.AddPolicy("auth", context =>
        RateLimitPartition.GetFixedWindowLimiter(
            context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 20,
                Window = TimeSpan.FromMinutes(5),
                QueueLimit = 0
            }));

    options.AddPolicy("expensive", context =>
        RateLimitPartition.GetFixedWindowLimiter(
            context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 10,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0
            }));

    options.AddPolicy("export", context =>
        RateLimitPartition.GetFixedWindowLimiter(
            context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 20,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0
            }));
    options.AddPolicy("report", context =>
        RateLimitPartition.GetFixedWindowLimiter(
            context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 50,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0
            }));

    options.RejectionStatusCode = 429;
});


// -------------------------------------------------------------------------
// Background services
//--------------------------------------------------------------------------
// Hosted services run in the background alongside the main web server. They are ideal for tasks that need to run periodically or continuously, such as cleaning up old records from the database.
builder.Services.AddHostedService<DbDeleteService>();  // custom service to permanently delete soft-deleted records after a retention period
builder.Services.AddHostedService<RecurringDateService>();
builder.Services.AddHostedService<BillsAutoDetectService>();
builder.Services.AddHostedService<RulesBackgroundService>();
builder.Services.AddHostedService<AutoSyncTimer>();
builder.Services.AddHostedService<NotificationDeliveryService>();


// -------------------------------------------------------------------------
// Services
// -------------------------------------------------------------------------

//Throws error when 
builder.Services.AddValidatorsFromAssemblyContaining<Program>(
    ServiceLifetime.Scoped,
    filter => 
        filter.ValidatorType != typeof(ConditionValidator) && 
        filter.ValidatorType != typeof(ActionValidator)
);

builder.Services.AddScoped<IPdfImportService, PdfImportService>();
builder.Services.AddScoped<ITransactionNameMatchService, TransactionNameMatchService>();
builder.Services.AddScoped<IBillDetectionService, BillDetectionService>();
builder.Services.AddScoped<IExportService, ExportService>();
builder.Services.AddScoped<IAccountManagementService, DeleteUserAccountService>();
builder.Services.AddScoped<ILTEReportService, LTEReportService>();
builder.Services.AddScoped<ISADReportService, SADReportService>();
builder.Services.AddScoped<IRulesRepository, RulesRepository>();
builder.Services.AddScoped<IRulesService, RulesService>();
builder.Services.AddScoped<IGoalsService, GoalsService>();
builder.Services.AddScoped<INotificationBoxer, NotificationBoxer>();
builder.Services.AddSingleton<ISyncRaceControlService, SyncRaceControlService>();
builder.Services.AddScoped<AutoSyncService>();
builder.Services.AddScoped<EmailSenderService>();
builder.Services.AddScoped<SyncDedupService>();





// -------------------------------------------------------------------------
// Repositories
// -------------------------------------------------------------------------
builder.Services.AddScoped<ITransactionRepository, TransactionRepository>();
builder.Services.AddScoped<IBillRepository, BillRepository>();
builder.Services.AddScoped<IBudgetRepository, BudgetRepository>();
builder.Services.AddScoped<IGoalRepository, GoalRepository>();
builder.Services.AddScoped<ICategoryRepository, CategoryRepository>();
builder.Services.AddScoped<IAccountRepository, AccountRepository>();
builder.Services.AddScoped<IAccountReactivationRepository, UserRepostory>();
builder.Services.AddScoped<IReportsRepository, ReportsRepository>();
builder.Services.AddScoped<ITransactionExclusionRepository, TransactionExclusionRepository>();
builder.Services.AddScoped<IPlaidSyncRepository, PlaidSyncRepository>();
builder.Services.AddScoped<ISettingRepository, SettingRepository>();
builder.Services.AddScoped<IPlaidSyncService, PlaidSyncService>();


// -------------------------------------------------------------------------
// Channels
// -------------------------------------------------------------------------

builder.Services.AddSingleton(Channel.CreateUnbounded<IRuleTriggerEvent>());
builder.Services.AddSingleton(Channel.CreateUnbounded<Notification>());

// -------------------------------------------------------------------------
// Events
// -------------------------------------------------------------------------

builder.Services.AddScoped<IEventHandler<SyncCompletedEvent>, TransactionRulesSyncHandler>();
builder.Services.AddScoped<IEventHandler<RecursiveRuleSavedEvent>, TransactionRulesSyncHandler>();
builder.Services.AddScoped<IEventHandler<PDFImportEvent>, TransactionRulesSyncHandler>();


// -------------------------------------------------------------------------
// JSON
// -------------------------------------------------------------------------

builder.Services.AddSingleton(new RuleFieldMapDeserializer().ParseRuleFieldmap());

// -------------------------------------------------------------------------
// Database
// -------------------------------------------------------------------------
// Build the Npgsql connection string from environment variables.
// POSTGRES_HOST and POSTGRES_PORT are optional — they default to localhost:5432
// for local development but can be overridden for cloud deployments.
var connectionString =
    $"Host={Env("POSTGRES_HOST", "localhost")};" +
    $"Port={Env("POSTGRES_PORT", "5432")};" +
    $"Database={Env("POSTGRES_DB")};" +
    $"Username={Env("POSTGRES_USER")};" +
    $"Password={Env("POSTGRES_PASSWORD")}";

builder.Services.AddHealthChecks().AddNpgSql(connectionString);

builder.Services.AddDbContext<FinTrakDbContext>(opt => opt.UseNpgsql(connectionString)
    
);

// -------------------------------------------------------------------------
// Plaid
// -------------------------------------------------------------------------
builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
{
    ["Plaid:ClientId"] = Env("PLAID_CLIENT_ID"),
    ["Plaid:Secret"] = Env("PLAID_SECRET"),
    ["Plaid:Environment"] = Env("PLAID_ENVIRONMENT") switch
    {
        "sandbox" => "Sandbox",
        "development" => "Development",
        "production" => "Production",
        _ => throw new InvalidOperationException("Invalid PLAID_ENVIRONMENT value.")
    }
});

builder.Services.AddPlaid(builder.Configuration);


// ------------------------------------------------------------------------
// Claude API
// ------------------------------------------------------------------------
builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
{
    ["Anthropic:ApiKey"] = Env("ANTHROPIC_API_KEY"),
    // ["Anthropic:AuthToken"] = Env("ANTHROPIC_AUTH_TOKEN"),
    ["Anthropic:BaseUrl"] = Env("ANTHROPIC_BASE_URL", "https://api.anthropic.com")
});

builder.Services.AddSingleton(new AnthropicClient(builder.Configuration["Anthropic:ApiKey"]!));



// -------------------------------------------------------------------------
// Mappings
// -------------------------------------------------------------------------

builder.Services.AddScoped<FinTrak.Api.Mappings.TransactionMapper<Transaction>>();
builder.Services.AddScoped<FinTrak.Api.Mappings.BillMapper<Bill>>();
builder.Services.AddScoped<FinTrak.Api.Mappings.AccountMapper<Account>>();
builder.Services.AddScoped<FinTrak.Api.Mappings.GoalMapper<Goal>>();
builder.Services.AddScoped<FinTrak.Api.Mappings.CategoryMapper<Category>>();




// -------------------------------------------------------------------------
// Authentication
// -------------------------------------------------------------------------
// Cookie-based authentication. The auth cookie is HTTP-only and Secure so it
// is never accessible to JavaScript and is only sent over HTTPS.
// Google OAuth is handled manually in AuthController using the PKCE flow —
// tokens never leave the server; only the cookie is sent to the client.
builder.Services.AddAuthentication(options =>
{
    options.DefaultScheme = CookieAuthenticationDefaults.AuthenticationScheme;
})
.AddCookie(options =>
{
    options.Cookie.HttpOnly = true;
    options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
    options.Cookie.SameSite = SameSiteMode.Lax;
    options.ExpireTimeSpan = TimeSpan.FromHours(1);
    options.SlidingExpiration = true;
    options.Events.OnRedirectToLogin = ctx =>
    {
        ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
        return Task.CompletedTask;
    };
    options.Events.OnRedirectToAccessDenied = ctx =>
    {
        ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
        return Task.CompletedTask;
    };
});

// -------------------------------------------------------------------------
// Session
// -------------------------------------------------------------------------
// Session is used during the OAuth login flow to temporarily store the PKCE
// code_verifier between the /auth/login redirect and the /auth/callback.
// It is not used as a general-purpose session store.
builder.Services.AddDistributedMemoryCache();
builder.Services.AddSession(options =>
{
    options.Cookie.HttpOnly = true;
    options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
    options.Cookie.SameSite = SameSiteMode.Lax;
    options.IdleTimeout = TimeSpan.FromMinutes(15);  // session only needs to survive the login round-trip
});

// -------------------------------------------------------------------------
// API infrastructure
// -------------------------------------------------------------------------
builder.Services.AddAuthorization();
builder.Services.AddControllers()
    //Make it so any enums are stored and read for their string values,
    //not integer values
    .AddJsonOptions(o => o.JsonSerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter()))
    .ConfigureApiBehaviorOptions(options =>
    {
        // Override the default model validation error response to return a 400 with a JSON body instead of a 422 with an HTML body.
        options.InvalidModelStateResponseFactory = context =>
        {
            var errors = context.ModelState
                .Where(e => e.Value!.Errors.Count > 0)
                .ToDictionary(
                    kvp => kvp.Key,
                    kvp => kvp.Value!.Errors.Select(e => e.ErrorMessage).ToArray()
                );

            var result = new
            {
                error = "Invalid request data.",
                details = errors
            };

            return new BadRequestObjectResult(result);
        };
    });
builder.Services.AddSwaggerGen(c =>
{
    c.SwaggerDoc("v1", new() { Title = "FinTrak API", Version = "v1" });
    c.IncludeXmlComments(Path.Combine(AppContext.BaseDirectory, "FinTrak.Api.xml"));
    c.IncludeXmlComments(Path.Combine(AppContext.BaseDirectory, "FinTrak.Core.xml"));
});

builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    options.KnownIPNetworks.Clear();
    options.KnownProxies.Clear();
});


var app = builder.Build();

// -------------------------------------------------------------------------
// Middleware pipeline
// -------------------------------------------------------------------------
// Order matters here — each middleware runs in the order it is registered.

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI(c => c.SwaggerEndpoint("/swagger/v1/swagger.json", "FinTrak API v1"));
}

app.UseForwardedHeaders();

if (app.Environment.IsDevelopment())
    app.UseHttpsRedirection();

// Serve static files from wwwroot (e.g. test-plaid.html).
app.UseStaticFiles();

// Session must come before Authentication so the session cookie is available
// when the auth middleware runs (needed for PKCE code_verifier lookup).
app.UseSession();

app.UseRateLimiter();

app.UseAuthentication();


app.UseMiddleware<ErrorHandlingMiddleware>();
app.UseMiddleware<SilentRefreshMiddleware>();

app.UseAuthorization();
app.MapControllers();

app.MapHealthChecks("/health").AllowAnonymous().DisableRateLimiting();

app.Run();

// -------------------------------------------------------------------------
// Helpers
// -------------------------------------------------------------------------

// Walks up the directory tree from the current working directory to find
// and load a .env file, setting each key-value pair as an environment variable.
// Handles inline # comments and quoted values.
static void LoadEnv()
{
    var dir = new DirectoryInfo(Directory.GetCurrentDirectory());
    while (dir != null)
    {
        var path = Path.Combine(dir.FullName, ".env");
        if (File.Exists(path))
        {

            foreach (var line in File.ReadAllLines(path))
            {
                var trimmed = line.Trim();
                if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith('#')) continue;

                var sep = trimmed.IndexOf('=');
                if (sep < 0) continue;

                var key = trimmed[..sep].Trim();
                var rawValue = trimmed[(sep + 1)..].Trim();

                // Quoted values preserve everything inside the quotes.
                // Unquoted values treat # as an inline comment delimiter (matches Docker Compose behaviour).
                var value = rawValue.StartsWith('"') || rawValue.StartsWith('\'')
                    ? rawValue.Trim('"').Trim('\'')
                    : rawValue.IndexOf('#') >= 0
                        ? rawValue[..rawValue.IndexOf('#')].TrimEnd()
                        : rawValue;

                if (System.Environment.GetEnvironmentVariable(key) == null)
                    System.Environment.SetEnvironmentVariable(key, value);
            }
            return;
        }
        dir = dir.Parent;
    }
}

// Reads a required environment variable. Throws if the variable is not set
// and no fallback is provided, so misconfiguration is caught at startup.
static string Env(string key, string? fallback = null) =>
    System.Environment.GetEnvironmentVariable(key)
    ?? fallback
    ?? throw new InvalidOperationException($"Required environment variable '{key}' is not set.");
