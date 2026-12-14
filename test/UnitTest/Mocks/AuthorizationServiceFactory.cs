using System.Security.Claims;
using Altinn.Common.PEP.Configuration;
using Altinn.Common.PEP.Interfaces;
using Altinn.Platform.Storage.Authorization;
using Altinn.Platform.Storage.Authorization.Scopes;
using Altinn.Platform.Storage.Configuration;
using Altinn.Platform.Storage.Repository;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace Altinn.Platform.Storage.UnitTest.Mocks;

/// <summary>
/// Creates the real <see cref="AuthorizationService"/> for unit tests, over a mocked PDP and a mocked
/// instance repository.
/// </summary>
internal static class AuthorizationServiceFactory
{
    /// <summary>
    /// The sync adapter scope the created service is configured with.
    /// </summary>
    public const string SyncAdapterScope = "altinn:storage/instances.syncadapter";

    /// <summary>
    /// Creates the service. The caller is the user of <paramref name="httpContext"/> when the service
    /// asks, so a test can give the controller and the service the same context and change its user
    /// later. Decisions are cached in <paramref name="memoryCache"/>, or in a cache of the service's own.
    /// Without <paramref name="scopeAuthorizer"/>, every API scope check passes. Without
    /// <paramref name="dataRepository"/> and <paramref name="applicationRepository"/>, no data element or
    /// app is found, so the data loaders check only the instance action.
    /// </summary>
    public static AuthorizationService Create(
        Mock<IPDP> pdp,
        Mock<IInstanceRepository> instanceRepository,
        HttpContext httpContext,
        GeneralSettings? settings = null,
        IMemoryCache? memoryCache = null,
        ILogger<AuthorizationService>? logger = null,
        IInstanceScopeAuthorizer? scopeAuthorizer = null,
        IDataRepository? dataRepository = null,
        IApplicationRepository? applicationRepository = null
    ) =>
        Create(
            pdp.Object,
            instanceRepository.Object,
            httpContext,
            settings,
            memoryCache,
            logger,
            scopeAuthorizer,
            dataRepository,
            applicationRepository
        );

    /// <summary>
    /// Creates the service over an instance repository that is not a mock, such as the database-backed
    /// repository of an integration test. Otherwise as
    /// <see cref="Create(Mock{IPDP}, Mock{IInstanceRepository}, HttpContext, GeneralSettings?, IMemoryCache?, ILogger{AuthorizationService}?, IInstanceScopeAuthorizer?, IDataRepository?, IApplicationRepository?)"/>.
    /// </summary>
    public static AuthorizationService Create(
        Mock<IPDP> pdp,
        IInstanceRepository instanceRepository,
        HttpContext httpContext,
        GeneralSettings? settings = null,
        IMemoryCache? memoryCache = null,
        ILogger<AuthorizationService>? logger = null,
        IInstanceScopeAuthorizer? scopeAuthorizer = null,
        IDataRepository? dataRepository = null,
        IApplicationRepository? applicationRepository = null
    ) =>
        Create(
            pdp.Object,
            instanceRepository,
            httpContext,
            settings,
            memoryCache,
            logger,
            scopeAuthorizer,
            dataRepository,
            applicationRepository
        );

    /// <summary>
    /// Creates the service over a PDP that is not a mock, such as the policy-evaluating test PDP.
    /// Otherwise as
    /// <see cref="Create(Mock{IPDP}, Mock{IInstanceRepository}, HttpContext, GeneralSettings?, IMemoryCache?, ILogger{AuthorizationService}?, IInstanceScopeAuthorizer?, IDataRepository?, IApplicationRepository?)"/>.
    /// </summary>
    public static AuthorizationService Create(
        IPDP pdp,
        IInstanceRepository instanceRepository,
        HttpContext httpContext,
        GeneralSettings? settings = null,
        IMemoryCache? memoryCache = null,
        ILogger<AuthorizationService>? logger = null,
        IInstanceScopeAuthorizer? scopeAuthorizer = null,
        IDataRepository? dataRepository = null,
        IApplicationRepository? applicationRepository = null
    )
    {
        settings ??= new GeneralSettings();
        settings.InstanceSyncAdapterScope ??= SyncAdapterScope;
        return new AuthorizationService(
            pdp,
            new ClaimsPrincipalProvider(new HttpContextAccessor { HttpContext = httpContext }),
            logger ?? NullLogger<AuthorizationService>.Instance,
            Options.Create(settings),
            memoryCache ?? new MemoryCache(new MemoryCacheOptions()),
            Options.Create(new PepSettings { PdpDecisionCachingTimeout = 5 }),
            instanceRepository,
            scopeAuthorizer ?? new ScopeAuthorizerStub(),
            dataRepository ?? Mock.Of<IDataRepository>(),
            applicationRepository ?? Mock.Of<IApplicationRepository>()
        );
    }

    /// <summary>
    /// A caller whose token has <see cref="SyncAdapterScope"/>, as the created service reads scopes.
    /// </summary>
    public static ClaimsPrincipal CreateSyncAdapterUser()
    {
        ClaimsIdentity identity = new("AuthenticationTypes.Federation");
        identity.AddClaim(new Claim("urn:altinn:scope", SyncAdapterScope));
        return new ClaimsPrincipal(identity);
    }
}
