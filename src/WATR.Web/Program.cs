using WATR.Web.Components;
using WATR.Web.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;
using System.Text;
using Fido2NetLib;
using Radzen;
using Microsoft.AspNetCore.Components;
using WATR.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using WATR.Web.Hubs;

var builder = WebApplication.CreateBuilder(args);

// Add services to the container.
builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

builder.Services.AddRadzenComponents();
builder.Services.AddSignalR();
builder.Services.AddCascadingAuthenticationState();
builder.Services.AddControllers();
//builder.Services.AddApplicationInsightsTelemetry(options =>
//{
//    options.ConnectionString = builder.Configuration["ApplicationInsights:ConnectionString"];
//});

builder.Services.AddScoped(sp =>
{
    var navManager = sp.GetRequiredService<NavigationManager>();
    return new HttpClient { BaseAddress = new Uri(navManager.BaseUri) };
});

var storageOptions = builder.Configuration.GetSection(StorageOptions.SectionName).Get<StorageOptions>() ?? new StorageOptions();
var storageSettings = PersistentStorageService.Resolve(
    builder.Configuration.GetConnectionString("DefaultConnection") ?? "Data Source=App_Data/watr.db",
    storageOptions,
    StorageEnvironment.FromCurrentProcess(builder.Environment.ContentRootPath));

builder.Services.AddSingleton(storageOptions);
builder.Services.AddSingleton(storageSettings);

builder.Services.AddDbContextFactory<WatrDbContext>(options =>
{
    options.UseSqlite(storageSettings.ConnectionString);
});

builder.Services.AddScoped(sp => sp.GetRequiredService<IDbContextFactory<WatrDbContext>>().CreateDbContext());

// Configure Authentication
builder.Services.AddAuthentication(options =>
{
    options.DefaultScheme = "Cookies";
    options.DefaultChallengeScheme = "Cookies";
})
.AddCookie("Cookies", options =>
{
    options.LoginPath = "/login";
    options.Cookie.HttpOnly = true;
    options.Cookie.SameSite = SameSiteMode.Strict;
    options.SlidingExpiration = true;
    options.ExpireTimeSpan = TimeSpan.FromDays(14);
})
.AddJwtBearer(JwtBearerDefaults.AuthenticationScheme, options =>
{
    options.TokenValidationParameters = new TokenValidationParameters
    {
        ValidateIssuer = true,
        ValidateAudience = true,
        ValidIssuer = "WATR",
        ValidAudience = "WATR",
        IssuerSigningKey = new SymmetricSecurityKey(
            Encoding.UTF8.GetBytes(builder.Configuration["Jwt:SigningKey"]!))
    };
});

builder.Services.AddAuthorization(options =>
{
    // options.FallbackPolicy = options.DefaultPolicy;
});

// Configure FIDO2
builder.Services.AddFido2(options =>
{
    var serverDomain = builder.Configuration["Fido2:ServerDomain"];
    var origin = builder.Configuration["Fido2:Origin"];

    if (string.IsNullOrEmpty(serverDomain))
    {
        // Fallback for Azure App Service if WEBSITE_HOSTNAME is available
        var websiteHostname = Environment.GetEnvironmentVariable("WEBSITE_HOSTNAME");
        if (!string.IsNullOrEmpty(websiteHostname))
        {
            serverDomain = websiteHostname;
        }
        else
        {
            // Throwing here might crash startup, but it's better than obscure 500 errors later.
            // However, to keep the app alive for at least health checks, maybe we log?
            // Fido2 middleware requires valid options.
            throw new InvalidOperationException("Fido2:ServerDomain configuration is missing.");
        }
    }

    if (string.IsNullOrEmpty(origin))
    {
        // Fallback: construct from ServerDomain if possible
        if (!string.IsNullOrEmpty(serverDomain))
        {
            origin = $"https://{serverDomain}";
        }
        else
        {
            throw new InvalidOperationException("Fido2:Origin configuration is missing.");
        }
    }

    options.ServerDomain = serverDomain;
    options.ServerName = "WATR";
    options.Origins = new HashSet<string> { origin };
});

builder.Services.AddScoped<PassKeyService>();
builder.Services.AddScoped<JwtTokenService>();
builder.Services.AddScoped<RefreshTokenService>();
builder.Services.AddScoped<DeviceCodeService>();
builder.Services.AddSingleton<DevicePairingService>();
builder.Services.AddScoped<TaskService>();
builder.Services.AddScoped<ProjectService>();
builder.Services.AddScoped<ProjectContextService>();
builder.Services.AddScoped<OrganizationService>();
builder.Services.AddScoped<OrganizationContextService>();
builder.Services.AddScoped<UserService>();
builder.Services.AddMemoryCache();

builder.Services.AddHttpClient("ModelDownloader", client =>
{
    client.Timeout = TimeSpan.FromMinutes(5);
});
builder.Services.AddSingleton<IOnnxEmbeddingService, OnnxEmbeddingService>();
builder.Services.AddSingleton<TaskEmbeddingQueue>();
builder.Services.AddHostedService<TaskEmbeddingWorker>();

builder.Services.AddHealthChecks()
    .AddDbContextCheck<WatrDbContext>();

var app = builder.Build();

// Configure SQLite pragmas and run migrations
using (var scope = app.Services.CreateScope())
{
    var services = scope.ServiceProvider;
    var logger = services.GetRequiredService<ILogger<Program>>();
    
    // Be careful with secrets in prod logs, but SQLite connection string is usually just a file path.
    logger.LogInformation(
        "Using persistent data root '{DataRoot}' (AzureShare={UsingAzureShare}) and connection string: {ConnString}",
        storageSettings.DataRoot,
        storageSettings.UsingAzureShare,
        storageSettings.ConnectionString);

    // Ensure target storage directory exists and migrate any legacy App Service SQLite DB before opening EF Core.
    try
    {
        PersistentStorageService.EnsureDatabaseMigrated(storageSettings, storageOptions, logger);
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "Error preparing persistent storage or migrating SQLite database.");
        throw;
    }

    var db = services.GetRequiredService<WatrDbContext>();
    try 
    {
        // On Azure App Service Linux, /home is an SMB share which doesn't support WAL mode locking correctly.
        // We revert to default journaling to ensure stability.
        // db.Database.ExecuteSqlRaw("PRAGMA journal_mode = WAL;");
        // db.Database.ExecuteSqlRaw("PRAGMA synchronous = NORMAL;");
        
        db.Database.Migrate();
        logger.LogInformation("Database migration completed.");
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "Error during database migration.");
        // Rethrowing ensures the app doesn't start in a broken state, but for debugging on Azure we might want logs.
        throw; 
    }
}

app.UseExceptionHandler(exceptionHandlerApp =>
{
    exceptionHandlerApp.Run(async context =>
    {
        context.Response.StatusCode = StatusCodes.Status500InternalServerError;
        context.Response.ContentType = "application/json";

        var exceptionHandlerPathFeature = context.Features.Get<Microsoft.AspNetCore.Diagnostics.IExceptionHandlerPathFeature>();
        var error = exceptionHandlerPathFeature?.Error;

        var response = new WATR.Shared.DTOs.ErrorResponse
        {
            Error = "internal_error",
            Message = error?.Message ?? "An unexpected error occurred."
        };

        await context.Response.WriteAsJsonAsync(response);
    });
});

if (!app.Environment.IsDevelopment())
{
    app.UseHsts();
}

app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
app.MapHealthChecks("/health").AllowAnonymous();
app.UseHttpsRedirection();

app.UseStaticFiles();
app.UseAntiforgery();

app.UseAuthentication();
app.UseAuthorization();

app.MapStaticAssets();
app.MapControllers();
app.MapHub<TaskHub>("/hubs/tasks");
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

app.Run();

public partial class Program { }
