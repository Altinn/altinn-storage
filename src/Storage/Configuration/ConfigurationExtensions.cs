using System;
using System.IO;
using System.Reflection;
using System.Threading.Tasks;
using Altinn.Common.AccessToken.Configuration;
using Altinn.Common.PEP.Configuration;
using Altinn.Platform.Storage.Clients;
using Azure.Identity;
using Azure.Security.KeyVault.Secrets;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Altinn.Platform.Storage.Configuration;

/// <summary>
/// Sets up the configuration sources and binds the settings classes.
/// </summary>
internal static class ConfigurationExtensions
{
    /// <summary>
    /// Adds the configuration sources: the database secrets file, appsettings, environment variables,
    /// user secrets in Development, Azure Key Vault and the command line.
    /// </summary>
    /// <returns>The Application Insights connection string from Key Vault, or an empty string.</returns>
    internal static async Task<string> AddConfiguration(
        this WebApplicationBuilder builder,
        string[] args,
        ILogger logger
    )
    {
        ConfigurationManager config = builder.Configuration;
        string basePath = Directory.GetParent(Directory.GetCurrentDirectory())!.FullName;

        // A watching provider holds an open file system watcher for the lifetime of the host.
        bool reloadOnChange = config.GetValue("ReloadConfigurationOnChange", true);

        config.SetBasePath(basePath);
        config.AddJsonFile(
            basePath + @"altinn-appsettings/altinn-dbsettings-secret.json",
            true,
            reloadOnChange
        );

        if (basePath == "/")
        {
            // In a pod/container where the app is located in an app folder on the root of the filesystem.
            string filePath = basePath + @"app/appsettings.json";
            config.AddJsonFile(filePath, false, reloadOnChange);
        }
        else
        {
            // Running on development machine.
            string filePath = Directory.GetCurrentDirectory() + @"/appsettings.json";
            config.AddJsonFile(filePath, false, reloadOnChange);
        }

        config.AddEnvironmentVariables();

        if (builder.Environment.IsDevelopment())
        {
            config.AddUserSecrets(Assembly.GetExecutingAssembly(), true);
        }

        string applicationInsightsConnectionString = await AddAzureKeyVault(config, logger);

        config.AddCommandLine(args);

        return applicationInsightsConnectionString;
    }

    /// <summary>
    /// Binds the settings classes to their configuration sections.
    /// </summary>
    internal static WebApplicationBuilder AddSettings(this WebApplicationBuilder builder)
    {
        IServiceCollection services = builder.Services;
        IConfiguration config = builder.Configuration;

        services.Configure<AzureStorageConfiguration>(
            config.GetSection("AzureStorageConfiguration")
        );
        services
            .AddOptions<GeneralSettings>()
            .Bind(config.GetSection("GeneralSettings"))
            .ValidateDataAnnotations()
            .ValidateOnStart();
        services.Configure<KeyVaultSettings>(config.GetSection("kvSetting"));
        services.Configure<PepSettings>(config.GetSection("PepSettings"));
        services.Configure<PlatformSettings>(config.GetSection("PlatformSettings"));
        services.Configure<RegisterServiceSettings>(config.GetSection("RegisterServiceSettings"));
        services.Configure<QueueStorageSettings>(config.GetSection("QueueStorageSettings"));
        services.Configure<AccessTokenSettings>(config.GetSection("AccessTokenSettings"));
        services.Configure<PostgreSqlSettings>(config.GetSection("PostgreSqlSettings"));
        services.Configure<StorageCleanupSettings>(config.GetSection("StorageCleanupSettings"));
        services.Configure<WolverineSettings>(config.GetSection("WolverineSettings"));

        return builder;
    }

    /// <summary>
    /// Reads <see cref="GeneralSettings"/> from configuration while services are being registered.
    /// </summary>
    internal static GeneralSettings GetGeneralSettings(this IConfiguration config) =>
        config.GetSection("GeneralSettings").Get<GeneralSettings>()
        ?? throw new InvalidOperationException("The GeneralSettings section is missing.");

    private static async Task<string> AddAzureKeyVault(ConfigurationManager config, ILogger logger)
    {
        KeyVaultSettings keyVaultSettings = new();
        config.GetSection("kvSetting").Bind(keyVaultSettings);
        if (string.IsNullOrEmpty(keyVaultSettings.SecretUri))
        {
            return string.Empty;
        }

        logger.LogInformation("Program // Set app insights connection string // App");

        DefaultAzureCredential azureCredentials = new();

        SecretClient client = new(new Uri(keyVaultSettings.SecretUri), azureCredentials);

        config.AddAzureKeyVault(new Uri(keyVaultSettings.SecretUri), azureCredentials);

        try
        {
            KeyVaultSecret keyVaultSecret = await client.GetSecretAsync(
                "ApplicationInsights--ConnectionString"
            );
            return keyVaultSecret.Value;
        }
        catch (Exception vaultException)
        {
            logger.LogError(vaultException, "Unable to read application insights key.");
            return string.Empty;
        }
    }
}
