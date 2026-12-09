using System;
using System.IO;
using Altinn.Platform.Storage.Configuration;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Yuniql.AspNetCore;
using Yuniql.PostgreSql;

namespace Altinn.Platform.Storage.Repository;

/// <summary>
/// Applies the database migrations.
/// </summary>
internal static class MigrationExtensions
{
    /// <summary>
    /// Applies the Yuniql database migrations, unless <c>PostgreSqlSettings:MigrateOnStartup</c> is false.
    /// The migrations run before this method returns.
    /// </summary>
    internal static WebApplication RunMigrations(this WebApplication app)
    {
        IConfiguration config = app.Configuration;
        if (!config.GetValue("PostgreSqlSettings:MigrateOnStartup", true))
        {
            return app;
        }

        ConsoleTraceService traceService = new() { IsDebugEnabled = true };
        string connectionString = string.Format(
            config.GetValue<string>("PostgreSqlSettings:AdminConnectionString")!,
            config.GetValue<string>("PostgreSqlSettings:StorageDbAdminPwd")
        );
        app.UseYuniql(
            new PostgreSqlDataService(traceService),
            new PostgreSqlBulkImportService(traceService),
            traceService,
            new Yuniql.AspNetCore.Configuration
            {
                Workspace = Path.Combine(
                    Environment.CurrentDirectory,
                    config.GetValue<string>("PostgreSqlSettings:WorkspacePath")!
                ),
                ConnectionString = connectionString,
                IsAutoCreateDatabase = false,
                IsDebug = true,
            }
        );

        return app;
    }
}
