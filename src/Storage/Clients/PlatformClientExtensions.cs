using System;
using Altinn.Common.AccessTokenClient.Services;
using Altinn.Common.PEP.Clients;
using Altinn.Platform.Storage.Repository;
using Altinn.Platform.Storage.Services;
using Altinn.Platform.Storage.Wrappers;
using Microsoft.Extensions.DependencyInjection;

namespace Altinn.Platform.Storage.Clients;

/// <summary>
/// Registers the clients for other components.
/// </summary>
internal static class PlatformClientExtensions
{
    /// <summary>
    /// Adds the HTTP clients for other platform components, the file scan queue client, Key Vault and
    /// the access token generator that authenticates outgoing requests.
    /// </summary>
    internal static IServiceCollection AddPlatformClients(this IServiceCollection services)
    {
        services.AddHttpClient<AuthorizationApiClient>();
        services.AddHttpClient<IRegisterService, RegisterService>();
        services.AddHttpClient<IPartiesWithInstancesClient, PartiesWithInstancesClient>();
        services.AddHttpClient<ICorrespondenceClient, CorrespondenceClient>();
        services.AddHttpClient<IOnDemandClient, OnDemandClient>();
        services.AddHttpClient<IPdfGeneratorClient, PdfGeneratorClient>();
        services.AddHttpClient<IOrganisationRepository, AltinnCdnOrganisationRepository>(client =>
            client.Timeout = TimeSpan.FromSeconds(30)
        );

        services.AddSingleton<IFileScanQueueClient, FileScanQueueClient>();
        services.AddSingleton<IKeyVaultClientWrapper, KeyVaultClientWrapper>();
        services.AddSingleton<IAccessTokenGenerator, AccessTokenGenerator>();
        services.AddSingleton<ISigningCredentialsResolver, SigningCredentialsResolver>();

        return services;
    }
}
