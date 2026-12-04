using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Altinn.Platform.Storage.Authorization.Scopes;
using Altinn.Platform.Storage.Configuration;
using Altinn.Platform.Storage.Interface.Models;
using Altinn.Platform.Storage.Models;
using Altinn.Platform.Storage.Repository;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Altinn.Platform.Storage.UnitTest.Authorization.Scopes;

public class InstanceScopeAuthorizerTests
{
    private const string AppWithScopes = "ttd/own-scopes";
    private const string AppWithoutScopes = "ttd/no-scopes";

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task AuthorizeInstance_EndpointWithoutScopeAttribute_FailsClosed(
        bool enforceBuiltIn,
        bool enforceApp
    )
    {
        (InstanceScopeAuthorizer sut, _) = Create(
            enforceBuiltIn,
            endpointMetadata: [],
            enforceApp: enforceApp
        );

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sut.AuthorizeInstance(CreateInstance(AppWithoutScopes), CancellationToken.None)
        );
    }

    [Fact]
    public async Task AuthorizeInstance_ExcludedEndpoint_IsNotChecked()
    {
        (InstanceScopeAuthorizer sut, HttpContext httpContext) = Create(
            true,
            endpointMetadata: [new ExcludeFromScopeCheckAttribute("test")]
        );

        ProblemDetails? problem = await sut.AuthorizeInstance(
            CreateInstance(AppWithoutScopes),
            CancellationToken.None
        );

        Assert.Null(problem);
        Assert.Empty(httpContext.Features.Get<IHttpMetricsTagsFeature>()!.Tags);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task AuthorizeInstance_MissingScope_RefusedOnlyWhenEnforced(
        bool enforce,
        bool refused
    )
    {
        (InstanceScopeAuthorizer sut, HttpContext httpContext) = Create(enforce);

        ProblemDetails? problem = await sut.AuthorizeInstance(
            CreateInstance(AppWithoutScopes),
            CancellationToken.None
        );

        Assert.Equal(refused, problem is not null);
        if (refused)
        {
            Assert.Equal(StatusCodes.Status403Forbidden, problem!.Status);
            Assert.Equal("insufficient_scope", problem.Type);
        }

        List<KeyValuePair<string, object?>> tags = httpContext
            .Features.Get<IHttpMetricsTagsFeature>()!
            .Tags.ToList();
        Assert.Contains(new("scope_check", "missing_builtin"), tags);
        Assert.Contains(new("scope_access", "read"), tags);
    }

    [Theory]
    [InlineData(false, false, null, "ok")]
    [InlineData(true, false, null, "ok")]
    [InlineData(true, false, "altinn:something", "missing_builtin")]
    public async Task AuthorizeInstance_AppLoadFails_AppliesBuiltInRulesUnlessAppScopesAreEnforced(
        bool enforceBuiltIn,
        bool enforceApp,
        string? scopes,
        string expectedOutcome
    )
    {
        (InstanceScopeAuthorizer sut, HttpContext httpContext) = Create(
            enforceBuiltIn,
            scopes: scopes ?? ApiScopeRules.InstancesRead,
            enforceApp: enforceApp,
            applicationLoadFailure: new InvalidOperationException("database down")
        );

        ProblemDetails? problem = await sut.AuthorizeInstance(
            CreateInstance(AppWithScopes),
            CancellationToken.None
        );

        Assert.Equal(enforceBuiltIn && scopes is not null, problem is not null);
        Assert.Contains(
            new("scope_check", expectedOutcome),
            httpContext.Features.Get<IHttpMetricsTagsFeature>()!.Tags
        );
    }

    [Fact]
    public async Task AuthorizeInstance_AppLoadFailsWhenAppScopesAreEnforced_Throws()
    {
        (InstanceScopeAuthorizer sut, _) = Create(
            false,
            scopes: ApiScopeRules.InstancesRead,
            enforceApp: true,
            applicationLoadFailure: new InvalidOperationException("database down")
        );

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sut.AuthorizeInstance(CreateInstance(AppWithScopes), CancellationToken.None)
        );
    }

    [Fact]
    public async Task AuthorizeInstance_AppLoadCancelled_Throws()
    {
        (InstanceScopeAuthorizer sut, _) = Create(
            false,
            scopes: ApiScopeRules.InstancesRead,
            applicationLoadFailure: new OperationCanceledException()
        );

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            sut.AuthorizeInstance(CreateInstance(AppWithScopes), CancellationToken.None)
        );
    }

    [Fact]
    public async Task AuthorizeInstance_SeveralChecks_RecordsTheFirstDecisionOnly()
    {
        (InstanceScopeAuthorizer sut, HttpContext httpContext) = Create(
            false,
            scopes: ApiScopeRules.InstancesRead
        );

        await sut.AuthorizeInstance(CreateInstance(AppWithoutScopes), CancellationToken.None);
        await sut.AuthorizeInstance(CreateInstance(AppWithScopes), CancellationToken.None);

        List<KeyValuePair<string, object?>> tags = httpContext
            .Features.Get<IHttpMetricsTagsFeature>()!
            .Tags.ToList();
        Assert.Equal(2, tags.Count);
        Assert.Contains(new("scope_check", "ok"), tags);
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 2)]
    public async Task FilterByAppScopes_RemovesAppsWhoseOwnScopesTheTokenLacks(
        bool enforce,
        int expectedCount
    )
    {
        (InstanceScopeAuthorizer sut, _) = Create(enforce, scopes: ApiScopeRules.InstancesRead);

        List<InstanceInternal> result = await sut.FilterByAppScopes(
            [CreateInstance(AppWithoutScopes), CreateInstance(AppWithScopes)],
            CancellationToken.None
        );

        Assert.Equal(expectedCount, result.Count);
        Assert.Contains(result, i => i.AppId == AppWithoutScopes);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void CheckParty_OtherParty_TreatedAsMissingOnlyWhenEnforced(bool enforce, bool kept)
    {
        // Only the built-in setting governs the party check, so the app setting is the opposite.
        (InstanceScopeAuthorizer sut, _) = Create(enforce, enforceApp: !enforce);
        InstanceInternal instance = CreateInstance(AppWithoutScopes);

        Assert.Equal(kept, sut.CheckParty(instance, 2000) is not null);
        Assert.Same(instance, sut.CheckParty(instance, 1000));
    }

    private static (InstanceScopeAuthorizer Sut, HttpContext HttpContext) Create(
        bool enforce,
        string scopes = "altinn:something",
        object[]? endpointMetadata = null,
        bool? enforceApp = null,
        Exception? applicationLoadFailure = null
    )
    {
        DefaultHttpContext httpContext = new()
        {
            User = new ClaimsPrincipal(
                new ClaimsIdentity(
                    [new Claim("urn:altinn:userid", "1"), new Claim("scope", scopes)],
                    "test"
                )
            ),
        };
        httpContext.Features.Set<IHttpMetricsTagsFeature>(new MetricsTagsFeature());
        httpContext.SetEndpoint(
            new Endpoint(
                null,
                new EndpointMetadataCollection(
                    endpointMetadata ?? [new InstanceScopeAccessAttribute(ScopeAccess.Read)]
                ),
                "test endpoint"
            )
        );

        Mock<IApplicationRepository> applications = new();
        applications
            .Setup(r =>
                r.FindOne(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())
            )
            .ReturnsAsync(
                (string appId, string org, CancellationToken _) =>
                    new Application
                    {
                        Id = appId,
                        Org = org,
                        ApiScopes =
                            appId == AppWithScopes
                                ? new ApiScopesConfiguration
                                {
                                    Users = new ApiScopes { Read = "ttd:[app]/read" },
                                }
                                : null,
                    }
            );

        if (applicationLoadFailure is not null)
        {
            applications
                .Setup(r =>
                    r.FindOne(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())
                )
                .ThrowsAsync(applicationLoadFailure);
        }

        InstanceScopeAuthorizer sut = new(
            new HttpContextAccessor { HttpContext = httpContext },
            applications.Object,
            Options.Create(
                new GeneralSettings
                {
                    EnforceInstanceBuiltInScopes = enforce,
                    EnforceInstanceAppScopes = enforceApp ?? enforce,
                    InstanceSyncAdapterScope = ApiScopeRules.SyncAdapter,
                }
            ),
            NullLogger<InstanceScopeAuthorizer>.Instance
        );
        return (sut, httpContext);
    }

    private static InstanceInternal CreateInstance(string appId) =>
        new()
        {
            Id = Guid.NewGuid(),
            AppId = appId,
            Org = "ttd",
            InstanceOwner = new InstanceOwner { PartyId = "1000" },
        };

    private sealed class MetricsTagsFeature : IHttpMetricsTagsFeature
    {
        public ICollection<KeyValuePair<string, object?>> Tags { get; } = [];

        public bool MetricsDisabled { get; set; }
    }
}
