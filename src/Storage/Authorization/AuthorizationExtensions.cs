using Altinn.Common.AccessToken;
using Altinn.Common.AccessToken.Services;
using Altinn.Common.PEP.Authorization;
using Altinn.Common.PEP.Implementation;
using Altinn.Common.PEP.Interfaces;
using Altinn.Platform.Storage.Configuration;
using Altinn.Platform.Storage.Filters;
using Altinn.Platform.Storage.Helpers;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

namespace Altinn.Platform.Storage.Authorization;

/// <summary>
/// Sets up authorization.
/// </summary>
internal static class AuthorizationExtensions
{
    /// <summary>
    /// Adds the authorization policies, their handlers, platform access token validation, the PDP
    /// client and the filters that restrict access to the migration and metrics endpoints.
    /// </summary>
    internal static WebApplicationBuilder AddAuthorizationPolicies(
        this WebApplicationBuilder builder
    )
    {
        IServiceCollection services = builder.Services;
        GeneralSettings generalSettings = builder.Configuration.GetGeneralSettings();

        services.AddSingleton<IAuthorizationHandler, PlatformAccessTokenAppHandler>();
        services.AddSingleton<IAccessTokenValidator, AccessTokenValidator>();
        services.AddSingleton<IPublicSigningKeyProvider, PublicSigningKeyProvider>();

        services
            .AddAuthorizationBuilder()
            .AddPolicy(AuthzConstants.POLICY_SCOPE_APPDEPLOY, policy =>
                policy.Requirements.Add(new ScopeAccessRequirement("altinn:appdeploy"))
            )
            .AddPolicy(AuthzConstants.POLICY_STUDIO_DESIGNER, policy =>
                policy.Requirements.Add(
                    new ClaimAccessRequirement("urn:altinn:app", "studio.designer")
                )
            )
            .AddPolicy(AuthzConstants.POLICY_CORRESPONDENCE_SBLBRIDGE, policy =>
                policy.Requirements.Add(
                    new ScopeAccessRequirement("altinn:correspondence.sblbridge")
                )
            )
            .AddPolicy(AuthzConstants.POLICY_PLATFORM_FILE_SCAN, policy =>
                policy.Requirements.Add(
                    new PlatformAccessTokenAppRequirement("platform", "file-scan")
                )
            );

        services.AddSingleton<ClientIpCheckActionFilterAttribute>(
            _ => new ClientIpCheckActionFilterAttribute()
            {
                Safelist = generalSettings.MigrationIpWhiteList,
            }
        );
        services.AddScoped<MetricsApiKeyFilter>();

        services.AddSingleton<IPDP, PDPAppSI>();
        services.AddTransient<IAuthorizationHandler, ScopeAccessHandler>();
        services.AddTransient<IAuthorizationHandler, ClaimAccessHandler>();
        services.AddTransient<IAuthorization, AuthorizationService>();
        services.AddTransient<IProcessAuthorizer, ProcessAuthorizer>();

        return builder;
    }
}
