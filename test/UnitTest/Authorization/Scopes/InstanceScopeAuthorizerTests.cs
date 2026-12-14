using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Altinn.Platform.Storage.Authorization.Scopes;
using Altinn.Platform.Storage.Configuration;
using Altinn.Platform.Storage.Interface.Models;
using Altinn.Platform.Storage.Models;
using Altinn.Platform.Storage.Repository;
using Altinn.Platform.Storage.Telemetry;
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
    private const string SyncAdapterScope = "altinn:storage/instances.syncadapter";

    private const string AppWithScopes = "ttd/own-scopes";
    private const string AppWithoutScopes = "ttd/no-scopes";

    [Fact]
    public async Task AuthorizeInstance_Excluded_IsNotChecked()
    {
        (InstanceScopeAuthorizer sut, HttpContext httpContext) = Create(
            InstanceScopeEnforcement.All
        );

        ProblemDetails? problem = await sut.AuthorizeInstance(
            CreateInstance(AppWithoutScopes),
            ScopeAccess.Excluded,
            CancellationToken.None
        );

        Assert.Null(problem);
        Assert.Empty(Tags(httpContext));
    }

    [Theory]
    [InlineData(InstanceScopeEnforcement.All, true)]
    [InlineData(InstanceScopeEnforcement.AppScopes, false)]
    [InlineData(InstanceScopeEnforcement.RecordOnly, false)]
    public async Task AuthorizeInstance_MissingBuiltInScope_RefusedOnlyWhenAllIsEnforced(
        InstanceScopeEnforcement enforcement,
        bool refused
    )
    {
        (InstanceScopeAuthorizer sut, HttpContext httpContext) = Create(enforcement);

        ProblemDetails? problem = await sut.AuthorizeInstance(
            CreateInstance(AppWithoutScopes),
            ScopeAccess.Read,
            CancellationToken.None
        );

        Assert.Equal(refused, problem is not null);
        if (refused)
        {
            Assert.Equal(StatusCodes.Status403Forbidden, problem!.Status);
            Assert.Equal("insufficient_scope", problem.Type);
        }

        List<KeyValuePair<string, object?>> tags = Tags(httpContext).ToList();
        Assert.Contains(new("scope_check", "missing_builtin"), tags);
        Assert.Contains(new("scope_access", "read"), tags);
    }

    [Theory]
    [InlineData(null, "ok")]
    [InlineData("altinn:something", "missing_builtin")]
    public async Task AuthorizeInstance_AppLoadFailsWhenNothingIsEnforced_AppliesBuiltInRules(
        string? scopes,
        string expectedOutcome
    )
    {
        (InstanceScopeAuthorizer sut, HttpContext httpContext) = Create(
            InstanceScopeEnforcement.RecordOnly,
            scopes: scopes ?? InstanceScopeAuthorizer.InstancesRead,
            applicationLoadFailure: new InvalidOperationException("database down")
        );

        ProblemDetails? problem = await sut.AuthorizeInstance(
            CreateInstance(AppWithScopes),
            ScopeAccess.Read,
            CancellationToken.None
        );

        Assert.Null(problem);
        Assert.Contains(new("scope_check", expectedOutcome), Tags(httpContext));
    }

    [Theory]
    [InlineData(InstanceScopeEnforcement.AppScopes)]
    [InlineData(InstanceScopeEnforcement.All)]
    public async Task AuthorizeInstance_AppLoadFailsWhenEnforced_Throws(
        InstanceScopeEnforcement enforcement
    )
    {
        (InstanceScopeAuthorizer sut, _) = Create(
            enforcement,
            scopes: InstanceScopeAuthorizer.InstancesRead,
            applicationLoadFailure: new InvalidOperationException("database down")
        );

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sut.AuthorizeInstance(
                CreateInstance(AppWithScopes),
                ScopeAccess.Read,
                CancellationToken.None
            )
        );
    }

    [Fact]
    public async Task AuthorizeInstance_AppLoadCancelled_Throws()
    {
        (InstanceScopeAuthorizer sut, _) = Create(
            InstanceScopeEnforcement.RecordOnly,
            scopes: InstanceScopeAuthorizer.InstancesRead,
            applicationLoadFailure: new OperationCanceledException()
        );

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            sut.AuthorizeInstance(
                CreateInstance(AppWithScopes),
                ScopeAccess.Read,
                CancellationToken.None
            )
        );
    }

    [Fact]
    public async Task AuthorizeInstance_SeveralChecks_RecordsTheFirstDecisionOnly()
    {
        (InstanceScopeAuthorizer sut, HttpContext httpContext) = Create(
            InstanceScopeEnforcement.RecordOnly,
            scopes: InstanceScopeAuthorizer.InstancesRead
        );

        await sut.AuthorizeInstance(
            CreateInstance(AppWithoutScopes),
            ScopeAccess.Read,
            CancellationToken.None
        );
        await sut.AuthorizeInstance(
            CreateInstance(AppWithScopes),
            ScopeAccess.Read,
            CancellationToken.None
        );

        List<KeyValuePair<string, object?>> tags = Tags(httpContext).ToList();
        Assert.Equal(2, tags.Count);
        Assert.Contains(new("scope_check", "ok"), tags);
    }

    [Theory]
    [InlineData(InstanceScopeEnforcement.All, true)]
    [InlineData(InstanceScopeEnforcement.AppScopes, true)]
    [InlineData(InstanceScopeEnforcement.RecordOnly, false)]
    public async Task AuthorizeInstance_MissingAppScope_ListsTheAppsScope(
        InstanceScopeEnforcement enforcement,
        bool refused
    )
    {
        (InstanceScopeAuthorizer sut, _) = Create(
            enforcement,
            scopes: InstanceScopeAuthorizer.InstancesRead
        );

        ProblemDetails? problem = await sut.AuthorizeInstance(
            CreateInstance(AppWithScopes),
            ScopeAccess.Read,
            CancellationToken.None
        );

        Assert.Equal(refused, problem is not null);
        if (refused)
        {
            Assert.Equal("insufficient_scope", problem!.Type);
            Assert.Equal(
                ["ttd:own-scopes/read"],
                (IReadOnlyList<string>)problem.Extensions["requiredScopes"]!
            );
        }
    }

    public enum Caller
    {
        User,
        ServiceOwner,
    }

    /// <summary>
    /// The scope the token carries, relative to the endpoint's level and the caller.
    /// </summary>
    public enum TokenScope
    {
        /// <summary>The scope the app defines for the caller type and level (resolved).</summary>
        App,

        /// <summary>The built-in scope for the caller type and level.</summary>
        BuiltIn,

        /// <summary>The built-in scope for the caller type at the other level.</summary>
        BuiltInOtherLevel,

        /// <summary>altinn:portal/enduser.</summary>
        Portal,

        /// <summary>An unrelated scope.</summary>
        Wrong,

        /// <summary>The sync adapter scope.</summary>
        SyncAdapter,
    }

    /// <summary>
    /// Caller type × app with/without apiScopes × token scope, with the expected <c>scope_check</c> tag.
    /// Each row runs for Read and Write, at every enforcement level.
    /// </summary>
    public static TheoryData<Caller, bool, TokenScope, string> Table()
    {
        TheoryData<Caller, bool, TokenScope, string> data = new();
        Caller user = Caller.User;
        data.Add(user, false, TokenScope.App, "missing_builtin");
        data.Add(user, false, TokenScope.BuiltIn, "ok");
        data.Add(user, false, TokenScope.BuiltInOtherLevel, "missing_builtin");
        data.Add(user, false, TokenScope.Portal, "ok");
        data.Add(user, false, TokenScope.Wrong, "missing_builtin");
        data.Add(user, false, TokenScope.SyncAdapter, "sync_adapter");
        data.Add(user, true, TokenScope.App, "ok");
        data.Add(user, true, TokenScope.BuiltIn, "missing_app");
        data.Add(user, true, TokenScope.BuiltInOtherLevel, "missing_app");
        data.Add(user, true, TokenScope.Portal, "ok");
        data.Add(user, true, TokenScope.Wrong, "missing_app");
        data.Add(user, true, TokenScope.SyncAdapter, "sync_adapter");

        Caller so = Caller.ServiceOwner;
        data.Add(so, false, TokenScope.App, "missing_builtin");
        data.Add(so, false, TokenScope.BuiltIn, "ok_serviceowner_builtin");
        data.Add(so, false, TokenScope.BuiltInOtherLevel, "missing_builtin");
        data.Add(so, false, TokenScope.Portal, "missing_builtin");
        data.Add(so, false, TokenScope.Wrong, "missing_builtin");
        data.Add(so, false, TokenScope.SyncAdapter, "sync_adapter");
        data.Add(so, true, TokenScope.App, "ok_serviceowner_app");
        data.Add(so, true, TokenScope.BuiltIn, "ok_serviceowner_builtin");
        data.Add(so, true, TokenScope.BuiltInOtherLevel, "missing_app");
        data.Add(so, true, TokenScope.Portal, "missing_app");
        data.Add(so, true, TokenScope.Wrong, "missing_app");
        data.Add(so, true, TokenScope.SyncAdapter, "sync_adapter");
        return data;
    }

    [Theory]
    [MemberData(nameof(Table))]
    public async Task AuthorizeInstance_FollowsTheScopeTable(
        Caller caller,
        bool appHasApiScopes,
        TokenScope tokenScope,
        string expectedOutcome
    )
    {
        foreach (ScopeAccess access in new[] { ScopeAccess.Read, ScopeAccess.Write })
        {
            foreach (
                InstanceScopeEnforcement enforcement in Enum.GetValues<InstanceScopeEnforcement>()
            )
            {
                (ProblemDetails? problem, string? outcome) = await Check(
                    caller,
                    ScopeFor(caller, tokenScope, access),
                    access,
                    CreateApp(appHasApiScopes),
                    enforcement
                );

                bool expectedRefused = expectedOutcome switch
                {
                    "missing_app" => enforcement != InstanceScopeEnforcement.RecordOnly,
                    "missing_builtin" => enforcement == InstanceScopeEnforcement.All,
                    _ => false,
                };
                Assert.Equal(expectedOutcome, outcome);
                Assert.Equal(expectedRefused, problem is not null);
            }
        }
    }

    [Theory]
    [InlineData(Caller.User, false, ScopeAccess.Read, "altinn:instances.read")]
    [InlineData(Caller.User, false, ScopeAccess.Write, "altinn:instances.write")]
    [InlineData(Caller.User, true, ScopeAccess.Read, "test:my-app/instances.read")]
    [InlineData(
        Caller.ServiceOwner,
        false,
        ScopeAccess.Write,
        "altinn:serviceowner/instances.write"
    )]
    [InlineData(
        Caller.ServiceOwner,
        true,
        ScopeAccess.Read,
        "altinn:serviceowner/instances.read",
        "test:ttd/my-app/serviceowner.read"
    )]
    public async Task AuthorizeInstance_MissingScope_ListsTheScopesThatGiveAccess(
        Caller caller,
        bool appHasApiScopes,
        ScopeAccess access,
        params string[] expected
    )
    {
        (ProblemDetails? problem, _) = await Check(
            caller,
            "altinn:something",
            access,
            CreateApp(appHasApiScopes),
            InstanceScopeEnforcement.All
        );

        Assert.NotNull(problem);
        Assert.Equal(StatusCodes.Status403Forbidden, problem.Status);
        Assert.Equal("insufficient_scope", problem.Type);
        Assert.Equal(expected, (IReadOnlyList<string>)problem.Extensions["requiredScopes"]!);
    }

    [Fact]
    public async Task AuthorizeInstance_AppScopeOfOneApp_DoesNotGiveAccessToAnother()
    {
        (ProblemDetails? problem, string? outcome) = await Check(
            Caller.User,
            "test:app-a/instances.read",
            ScopeAccess.Read,
            CreateApp(true, "app-b"),
            InstanceScopeEnforcement.All
        );

        Assert.Equal("missing_app", outcome);
        Assert.NotNull(problem);
    }

    [Fact]
    public async Task AuthorizeInstance_MissingInstance_RequiresBuiltInScope()
    {
        (InstanceScopeAuthorizer sut, HttpContext httpContext) = Create(
            InstanceScopeEnforcement.All,
            scopes: "test:app-a/instances.read"
        );

        ProblemDetails? problem = await sut.AuthorizeInstance(
            null,
            ScopeAccess.Read,
            CancellationToken.None
        );

        Assert.NotNull(problem);
        Assert.Contains(new("scope_check", "missing_builtin"), Tags(httpContext));
    }

    [Fact]
    public async Task AuthorizeInstance_AppDefinesOnlyWriteScope_ReadUsesBuiltInScope()
    {
        Application app = CreateApp(false);
        app.ApiScopes = new ApiScopesConfiguration
        {
            Users = new ApiScopes { Write = "test:[app]/instances.write" },
        };

        (ProblemDetails? problem, string? outcome) = await Check(
            Caller.User,
            InstanceScopeAuthorizer.InstancesRead,
            ScopeAccess.Read,
            app,
            InstanceScopeEnforcement.All
        );

        Assert.Null(problem);
        Assert.Equal("ok", outcome);
    }

    [Theory]
    [InlineData("test:[app]/[app]", "test:my-app/my-app")]
    [InlineData("[org]:[app]", "[org]:my-app")]
    [InlineData("test:static", "test:static")]
    public async Task AuthorizeInstance_AppScope_ReplacesApp(string configured, string expected)
    {
        Application app = CreateApp(false);
        app.ApiScopes = new ApiScopesConfiguration { Users = new ApiScopes { Read = configured } };

        (ProblemDetails? problem, _) = await Check(
            Caller.User,
            expected,
            ScopeAccess.Read,
            app,
            InstanceScopeEnforcement.All
        );

        Assert.Null(problem);
    }

    [Theory]
    [InlineData("altinn:instances.read", true)]
    [InlineData("other altinn:instances.read\tmore", true)]
    [InlineData("  altinn:instances.read  ", true)]
    [InlineData("ALTINN:INSTANCES.READ", false)]
    [InlineData("altinn:instances.readonly", false)]
    [InlineData("altinn:instances", false)]
    [InlineData("", false)]
    public void GetScopes_SplitsOnWhitespaceAndComparesOrdinally(string claim, bool expected)
    {
        ClaimsPrincipal user = new(new ClaimsIdentity([new Claim("scope", claim)], "test"));

        Assert.Equal(
            expected,
            InstanceScopeAuthorizer.GetScopes(user).Contains(InstanceScopeAuthorizer.InstancesRead)
        );
    }

    [Fact]
    public void GetScopes_PrefersAltinnScopeClaim()
    {
        ClaimsPrincipal user = new(
            new ClaimsIdentity(
                [
                    new Claim("urn:altinn:scope", InstanceScopeAuthorizer.InstancesWrite),
                    new Claim("scope", InstanceScopeAuthorizer.InstancesRead),
                ],
                "AuthenticationTypes.Federation"
            )
        );

        IReadOnlySet<string> scopes = InstanceScopeAuthorizer.GetScopes(user);

        Assert.Contains(InstanceScopeAuthorizer.InstancesWrite, scopes);
        Assert.DoesNotContain(InstanceScopeAuthorizer.InstancesRead, scopes);
    }

    [Fact]
    public void GetScopes_AltinnScopeClaimOfAnotherIdentity_IsIgnored()
    {
        ClaimsPrincipal user = new([
            new ClaimsIdentity(
                [new Claim("scope", InstanceScopeAuthorizer.InstancesRead)],
                "AuthenticationTypes.Federation"
            ),
            new ClaimsIdentity(
                [new Claim("urn:altinn:scope", InstanceScopeAuthorizer.InstancesWrite)],
                "other"
            ),
        ]);

        IReadOnlySet<string> scopes = InstanceScopeAuthorizer.GetScopes(user);

        Assert.Contains(InstanceScopeAuthorizer.InstancesRead, scopes);
        Assert.DoesNotContain(InstanceScopeAuthorizer.InstancesWrite, scopes);
    }

    [Theory]
    [InlineData(InstanceScopeEnforcement.RecordOnly, false)]
    [InlineData(InstanceScopeEnforcement.All, true)]
    public async Task AuthorizeInstance_MissingScope_CountsTheClientAndTracesTheDetails(
        InstanceScopeEnforcement enforcement,
        bool refused
    )
    {
        string clientId = Guid.NewGuid().ToString();
        using MissingScopesListener counted = new(clientId);
        (InstanceScopeAuthorizer sut, HttpContext httpContext) = Create(
            enforcement,
            scopes: "b:other a:something",
            clientId: clientId
        );

        await sut.AuthorizeInstance(
            CreateInstance(AppWithoutScopes),
            ScopeAccess.Read,
            CancellationToken.None
        );

        Assert.Equal(["missing_builtin"], counted.Outcomes);
        List<KeyValuePair<string, object?>> tags = Tags(httpContext);
        Assert.Contains(new("scope_check", "missing_builtin"), tags);
        Assert.Contains(new("scope_access", "read"), tags);
        Assert.Contains(new("scope_refused", refused), tags);
        Assert.Contains(new("scope_app_id", AppWithoutScopes), tags);
        Assert.Contains(new("client.id", clientId), tags);
        Assert.Contains(new("scope_token_scopes", "a:something b:other"), tags);
    }

    [Fact]
    public async Task AuthorizeInstance_MissingScopeOnUntracedRequest_IsCountedOnce()
    {
        string clientId = Guid.NewGuid().ToString();
        using MissingScopesListener counted = new(clientId);
        (InstanceScopeAuthorizer sut, HttpContext httpContext) = Create(
            InstanceScopeEnforcement.RecordOnly,
            clientId: clientId
        );
        httpContext.Features.Set<IHttpActivityFeature>(null);

        await sut.AuthorizeInstance(
            CreateInstance(AppWithoutScopes),
            ScopeAccess.Read,
            CancellationToken.None
        );
        await sut.AuthorizeInstance(
            CreateInstance(AppWithoutScopes),
            ScopeAccess.Write,
            CancellationToken.None
        );

        Assert.Equal(["missing_builtin"], counted.Outcomes);
    }

    [Fact]
    public async Task AuthorizeInstance_ScopeHeld_IsNotCounted()
    {
        string clientId = Guid.NewGuid().ToString();
        using MissingScopesListener counted = new(clientId);
        (InstanceScopeAuthorizer sut, HttpContext httpContext) = Create(
            InstanceScopeEnforcement.All,
            scopes: InstanceScopeAuthorizer.InstancesRead,
            clientId: clientId
        );

        await sut.AuthorizeInstance(
            CreateInstance(AppWithoutScopes),
            ScopeAccess.Read,
            CancellationToken.None
        );

        Assert.Empty(counted.Outcomes);
        Assert.Equal([new("scope_check", "ok"), new("scope_access", "read")], Tags(httpContext));
    }

    [Theory]
    [InlineData(ScopeAccess.Read, "read")]
    [InlineData(ScopeAccess.Write, "write")]
    public void ToName_NamesTheLevel(ScopeAccess access, string expected) =>
        Assert.Equal(expected, access.ToName());

    [Fact]
    public void ToName_Excluded_Throws() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => ScopeAccess.Excluded.ToName());

    private static (InstanceScopeAuthorizer Sut, HttpContext HttpContext) Create(
        InstanceScopeEnforcement enforcement,
        string scopes = "altinn:something",
        Exception? applicationLoadFailure = null,
        string? org = null,
        Application? application = null,
        string? clientId = null
    )
    {
        List<Claim> claims = org is null
            ? [new Claim("urn:altinn:userid", "1"), new Claim("scope", scopes)]
            : [new Claim("urn:altinn:org", org), new Claim("scope", scopes)];
        if (clientId is not null)
        {
            claims.Add(new Claim("client_id", clientId));
        }

        DefaultHttpContext httpContext = new()
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test")),
        };
        httpContext.Features.Set<IHttpActivityFeature>(new ActivityFeature());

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

        if (application is not null)
        {
            applications
                .Setup(r =>
                    r.FindOne(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())
                )
                .ReturnsAsync(application);
        }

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
                    InstanceScopeEnforcement = enforcement,
                    InstanceSyncAdapterScope = SyncAdapterScope,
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

    private static async Task<(ProblemDetails? Problem, string? Outcome)> Check(
        Caller caller,
        string scopes,
        ScopeAccess access,
        Application application,
        InstanceScopeEnforcement enforcement
    )
    {
        (InstanceScopeAuthorizer sut, HttpContext httpContext) = Create(
            enforcement,
            scopes: scopes,
            org: caller == Caller.ServiceOwner ? "ttd" : null,
            application: application
        );

        ProblemDetails? problem = await sut.AuthorizeInstance(
            CreateInstance(application.Id),
            access,
            CancellationToken.None
        );
        string? outcome =
            Tags(httpContext).SingleOrDefault(t => t.Key == "scope_check").Value as string;
        return (problem, outcome);
    }

    private static string ScopeFor(Caller caller, TokenScope tokenScope, ScopeAccess access)
    {
        bool read = access == ScopeAccess.Read;
        bool serviceOwner = caller == Caller.ServiceOwner;
        return tokenScope switch
        {
            TokenScope.App => serviceOwner
                ? (
                    read
                        ? "test:ttd/my-app/serviceowner.read"
                        : "test:ttd/my-app/serviceowner.write"
                )
                : (read ? "test:my-app/instances.read" : "test:my-app/instances.write"),
            TokenScope.BuiltIn => BuiltIn(serviceOwner, read),
            TokenScope.BuiltInOtherLevel => BuiltIn(serviceOwner, !read),
            TokenScope.Portal => InstanceScopeAuthorizer.PortalEndUser,
            TokenScope.Wrong => "altinn:something.else",
            TokenScope.SyncAdapter => SyncAdapterScope,
            _ => string.Empty,
        };
    }

    private static string BuiltIn(bool serviceOwner, bool read)
    {
        if (serviceOwner)
        {
            return read
                ? InstanceScopeAuthorizer.ServiceOwnerInstancesRead
                : InstanceScopeAuthorizer.ServiceOwnerInstancesWrite;
        }

        return read
            ? InstanceScopeAuthorizer.InstancesRead
            : InstanceScopeAuthorizer.InstancesWrite;
    }

    private static Application CreateApp(bool withApiScopes, string app = "my-app")
    {
        Application application = new() { Id = $"ttd/{app}", Org = "ttd" };
        if (withApiScopes)
        {
            application.ApiScopes = new ApiScopesConfiguration
            {
                Users = new ApiScopes
                {
                    Read = "test:[app]/instances.read",
                    Write = "test:[app]/instances.write",
                },
                ServiceOwners = new ApiScopes
                {
                    Read = "test:ttd/[app]/serviceowner.read",
                    Write = "test:ttd/[app]/serviceowner.write",
                },
            };
        }

        return application;
    }

    private static List<KeyValuePair<string, object?>> Tags(HttpContext httpContext) =>
        [.. httpContext.Features.Get<IHttpActivityFeature>()!.Activity.TagObjects];

    /// <summary>
    /// Collects the outcomes counted on <see cref="Metrics.MissingScopes"/> for one client. The meter is
    /// shared by every test in the process, so each test uses a client id of its own.
    /// </summary>
    private sealed class MissingScopesListener : IDisposable
    {
        private readonly MeterListener _listener = new();

        public MissingScopesListener(string clientId)
        {
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument == Metrics.MissingScopes)
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<long>(
                (_, value, tags, _) =>
                {
                    Dictionary<string, object?> byKey = new(tags.ToArray());
                    if (byKey["client.id"] as string == clientId)
                    {
                        Assert.Equal(1, value);
                        Outcomes.Add((string)byKey["scope_check"]!);
                    }
                }
            );
            _listener.Start();
        }

        public List<string> Outcomes { get; } = [];

        public void Dispose() => _listener.Dispose();
    }

    private sealed class ActivityFeature : IHttpActivityFeature
    {
        public Activity Activity { get; set; } = new("test request");
    }
}
