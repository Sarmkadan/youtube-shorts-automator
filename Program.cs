// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using Microsoft.AspNetCore.HttpOverrides;
using Serilog;
using YouTubeShortsAutomator.Configuration;
using YouTubeShortsAutomator.Extensions;
using YouTubeShortsAutomator.Infrastructure.Extensions;
using YouTubeShortsAutomator.Infrastructure.Repositories;
using YouTubeShortsAutomator.Metrics;
using YouTubeShortsAutomator.Middleware;

var builder = WebApplication.CreateBuilder(args);

// Configure Serilog
Log.Logger = new LoggerConfiguration()
    .MinimumLevel.Information()
    .WriteTo.Console()
    .WriteTo.File(
        path: AppDefaults.LogFilePathTemplate,
        rollingInterval: RollingInterval.Day,
        outputTemplate: AppDefaults.LogOutputTemplate)
    .CreateLogger();

builder.Host.UseSerilog();

try
{
    // Add services to the container
    builder.Services.AddControllers();
    builder.Services.AddEndpointsApiExplorer();
    builder.Services.AddSwaggerGen();

    // Add infrastructure services
    builder.Services.AddInfrastructureServices(builder.Configuration);

    // Add Phase 2 application services
    YouTubeShortsAutomator.Extensions.ServiceCollectionExtensions.AddApplicationServices(builder.Services);
    builder.Services.AddBackgroundServices();
    builder.Services.AddSingleton<IMetricsCollector, MetricsCollector>();

    // Bind and validate upload, schedule and analytics options at startup
    builder.Services.AddUploadScheduleAnalyticsOptions(builder.Configuration);

    // Configure rate limiting
    var trustForwardedHeaders = builder.Configuration.GetValue<bool>(
        AppDefaults.RateLimitTrustForwardedHeadersKey, AppDefaults.DefaultRateLimitTrustForwardedHeaders);
    builder.Services.AddRateLimitingOptions(
        requestsPerWindow: builder.Configuration.GetValue<int>(AppDefaults.RateLimitRequestsKey, AppDefaults.DefaultRateLimitRequests),
        windowSizeSeconds: builder.Configuration.GetValue<int>(AppDefaults.RateLimitWindowSizeKey, AppDefaults.DefaultRateLimitWindowSizeSeconds),
        trustForwardedHeaders: trustForwardedHeaders
    );

    var app = builder.Build();

    // Configure the HTTP request pipeline
    if (app.Environment.IsDevelopment())
    {
        app.UseSwagger();
        app.UseSwaggerUI();
    }

    // Rewrite RemoteIpAddress from X-Forwarded-For only when explicitly enabled; must run before the rate limiter
    if (trustForwardedHeaders)
    {
        app.UseForwardedHeaders(new ForwardedHeadersOptions
        {
            ForwardedHeaders = ForwardedHeaders.XForwardedFor
        });
    }

    // Apply custom middleware
    app.UseApplicationMiddleware();

    app.UseHttpsRedirection();
    app.UseAuthorization();
    app.MapControllers();

    // Initialize database
    using (var scope = app.Services.CreateScope())
    {
        var dbContext = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await dbContext.Database.EnsureCreatedAsync();
        Log.Information("Database initialized successfully");
    }

    Log.Information("Application started successfully with all Phase 2 infrastructure");
    await app.RunAsync();
}
catch (Exception ex)
{
    Log.Fatal(ex, "Application terminated unexpectedly");
}
finally
{
    Log.CloseAndFlush();
}

static class AppDefaults
{
    public const string LogFilePathTemplate = "logs/application-.txt";
    public const string LogOutputTemplate = "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {Message:lj}{NewLine}{Exception}";
    public const string RateLimitRequestsKey = "RateLimit:RequestsPerWindow";
    public const int DefaultRateLimitRequests = 100;
    public const string RateLimitWindowSizeKey = "RateLimit:WindowSizeSeconds";
    public const int DefaultRateLimitWindowSizeSeconds = 60;
    public const string RateLimitTrustForwardedHeadersKey = "RateLimit:TrustForwardedHeaders";
    public const bool DefaultRateLimitTrustForwardedHeaders = false;
}
