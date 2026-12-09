using Altinn.Platform.Storage.Authorization;
using Altinn.Platform.Storage.Clients;
using Altinn.Platform.Storage.Configuration;
using Altinn.Platform.Storage.Extensions;
using Altinn.Platform.Storage.Messages;
using Altinn.Platform.Storage.OpenApi;
using Altinn.Platform.Storage.Repository;
using Altinn.Platform.Storage.Services;
using Altinn.Platform.Storage.Telemetry;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Logging;

// Logs while the host is being created, before the host's own logging is configured. Disposed when
// the entry point returns, which stops the console logger's processing thread.
using ILoggerFactory hostCreationLoggerFactory = LoggerFactory.Create(builder =>
{
    builder.AddFilter("Altinn.Platform.Storage.Program", LogLevel.Debug).AddConsole();
});

ILogger logger = hostCreationLoggerFactory.CreateLogger<Program>();

var builder = WebApplication.CreateBuilder(args);

string applicationInsightsConnectionString = await builder.AddConfiguration(args, logger);

builder.UseGracefulShutdown();
builder.AddTelemetry(applicationInsightsConnectionString);
builder.AddWebApi();
builder.AddSettings();
builder.AddJwtCookieAuthentication();
builder.AddAuthorizationPolicies();

builder.Services.AddDomainServices().AddPlatformClients().AddRepositoriesPostgreSQL().AddSwagger();

// Wolverine copies some of the registrations that exist when it is added, so it is added last.
builder.AddMessaging();

var app = builder.Build();

app.RunMigrations();
app.UseRequestPipeline();

app.Run();
