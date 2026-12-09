using Altinn.Platform.Storage.Authorization;
using Microsoft.Extensions.DependencyInjection;

namespace Altinn.Platform.Storage.Services;

/// <summary>
/// Registers the domain services.
/// </summary>
internal static class DomainServiceExtensions
{
    /// <summary>
    /// Adds the domain services and what they depend on from the framework.
    /// </summary>
    internal static IServiceCollection AddDomainServices(this IServiceCollection services)
    {
        services.AddMemoryCache();
        services.AddHttpContextAccessor();
        services.AddSingleton<IClaimsPrincipalProvider, ClaimsPrincipalProvider>();

        services.AddTransient<IDataService, DataService>();
        services.AddTransient<ISigningService, SigningService>();
        services.AddTransient<IInstanceEventService, InstanceEventService>();
        services.AddTransient<IProcessDataCleanupService, ProcessDataCleanupService>();
        services.AddTransient<IOrganisationService, OrganisationService>();
        services.AddTransient<IMetricsService, MetricsService>();
        services.AddSingleton<IApplicationService, ApplicationService>();
        services.AddSingleton<IA2OndemandFormattingService, A2OndemandFormattingService>();

        return services;
    }
}
