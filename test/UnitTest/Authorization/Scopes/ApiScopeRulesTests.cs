using System.Collections.Generic;
using System.Security.Claims;
using Altinn.Platform.Storage.Authorization.Scopes;
using Altinn.Platform.Storage.Interface.Models;
using Xunit;

namespace Altinn.Platform.Storage.UnitTest.Authorization.Scopes;

public class ApiScopeRulesTests
{
    private const string AppUserRead = "test:[app]/instances.read";
    private const string AppUserWrite = "test:[app]/instances.write";
    private const string AppServiceOwnerRead = "test:[org]/[app]/serviceowner.read";
    private const string AppServiceOwnerWrite = "test:[org]/[app]/serviceowner.write";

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
    /// Caller type × app with/without apiScopes × token scope, with the expected outcome. Each row runs
    /// for Read and Write, enforced and not enforced.
    /// </summary>
    public static TheoryData<Caller, bool, TokenScope, ScopeCheckOutcome> Table()
    {
        TheoryData<Caller, bool, TokenScope, ScopeCheckOutcome> data = new();
        Caller user = Caller.User;
        data.Add(user, false, TokenScope.App, ScopeCheckOutcome.MissingBuiltIn);
        data.Add(user, false, TokenScope.BuiltIn, ScopeCheckOutcome.Ok);
        data.Add(user, false, TokenScope.BuiltInOtherLevel, ScopeCheckOutcome.MissingBuiltIn);
        data.Add(user, false, TokenScope.Portal, ScopeCheckOutcome.Ok);
        data.Add(user, false, TokenScope.Wrong, ScopeCheckOutcome.MissingBuiltIn);
        data.Add(user, false, TokenScope.SyncAdapter, ScopeCheckOutcome.SyncAdapter);
        data.Add(user, true, TokenScope.App, ScopeCheckOutcome.Ok);
        data.Add(user, true, TokenScope.BuiltIn, ScopeCheckOutcome.MissingApp);
        data.Add(user, true, TokenScope.BuiltInOtherLevel, ScopeCheckOutcome.MissingApp);
        data.Add(user, true, TokenScope.Portal, ScopeCheckOutcome.Ok);
        data.Add(user, true, TokenScope.Wrong, ScopeCheckOutcome.MissingApp);
        data.Add(user, true, TokenScope.SyncAdapter, ScopeCheckOutcome.SyncAdapter);

        Caller so = Caller.ServiceOwner;
        data.Add(so, false, TokenScope.App, ScopeCheckOutcome.MissingBuiltIn);
        data.Add(so, false, TokenScope.BuiltIn, ScopeCheckOutcome.OkServiceOwnerBuiltIn);
        data.Add(so, false, TokenScope.BuiltInOtherLevel, ScopeCheckOutcome.MissingBuiltIn);
        data.Add(so, false, TokenScope.Portal, ScopeCheckOutcome.MissingBuiltIn);
        data.Add(so, false, TokenScope.Wrong, ScopeCheckOutcome.MissingBuiltIn);
        data.Add(so, false, TokenScope.SyncAdapter, ScopeCheckOutcome.SyncAdapter);
        data.Add(so, true, TokenScope.App, ScopeCheckOutcome.OkServiceOwnerApp);
        data.Add(so, true, TokenScope.BuiltIn, ScopeCheckOutcome.OkServiceOwnerBuiltIn);
        data.Add(so, true, TokenScope.BuiltInOtherLevel, ScopeCheckOutcome.MissingApp);
        data.Add(so, true, TokenScope.Portal, ScopeCheckOutcome.MissingApp);
        data.Add(so, true, TokenScope.Wrong, ScopeCheckOutcome.MissingApp);
        data.Add(so, true, TokenScope.SyncAdapter, ScopeCheckOutcome.SyncAdapter);
        return data;
    }

    [Theory]
    [MemberData(nameof(Table))]
    public void Decide_FollowsTheScopeTable(
        Caller caller,
        bool appHasApiScopes,
        TokenScope tokenScope,
        ScopeCheckOutcome expected
    )
    {
        foreach (ScopeAccess access in new[] { ScopeAccess.Read, ScopeAccess.Write })
        {
            foreach (bool enforce in new[] { false, true })
            {
                ClaimsPrincipal user = CreateUser(caller, ScopeFor(caller, tokenScope, access));
                ScopeDecision decision = ApiScopeRules.Decide(
                    ApiScopeRules.GetScopes(user),
                    caller == Caller.ServiceOwner,
                    access,
                    CreateApp(appHasApiScopes),
                    enforce,
                    enforce,
                    ApiScopeRules.SyncAdapter
                );

                Assert.Equal(expected, decision.Outcome);
                Assert.Equal(access, decision.Access);
                Assert.Equal(enforce, decision.Enforced);
                Assert.Equal(
                    enforce
                        && expected
                            is ScopeCheckOutcome.MissingBuiltIn
                                or ScopeCheckOutcome.MissingApp,
                    decision.Refuses
                );
            }
        }
    }

    /// <summary>
    /// Only one of the checks enforced, on an app with its own scopes: whether the built-in and the app
    /// scopes are enforced, caller, token scope, the expected outcome, whether it is enforced, and whether
    /// the request is refused. Each row runs for Read and Write.
    /// </summary>
    public static TheoryData<
        bool,
        bool,
        Caller,
        TokenScope,
        ScopeCheckOutcome,
        bool,
        bool
    > MixedEnforcement()
    {
        const bool Enforce = true;
        const bool Observe = false;
        const ScopeCheckOutcome Missing = ScopeCheckOutcome.MissingApp;

        TheoryData<bool, bool, Caller, TokenScope, ScopeCheckOutcome, bool, bool> data = new();
        Caller user = Caller.User;
        // Built-in enforced, app observed.
        data.Add(Enforce, Observe, user, TokenScope.Wrong, Missing, Enforce, true);
        data.Add(Enforce, Observe, user, TokenScope.BuiltIn, Missing, Observe, false);
        data.Add(Enforce, Observe, user, TokenScope.BuiltInOtherLevel, Missing, Enforce, true);
        data.Add(Enforce, Observe, user, TokenScope.Portal, ScopeCheckOutcome.Ok, Observe, false);
        data.Add(Enforce, Observe, user, TokenScope.App, ScopeCheckOutcome.Ok, Observe, false);

        // App enforced, built-in observed.
        data.Add(Observe, Enforce, user, TokenScope.Wrong, Missing, Enforce, true);
        data.Add(Observe, Enforce, user, TokenScope.BuiltIn, Missing, Enforce, true);
        data.Add(Observe, Enforce, user, TokenScope.App, ScopeCheckOutcome.Ok, Enforce, false);

        Caller so = Caller.ServiceOwner;
        data.Add(Enforce, Observe, so, TokenScope.Wrong, Missing, Enforce, true);
        data.Add(Enforce, Observe, so, TokenScope.BuiltInOtherLevel, Missing, Enforce, true);
        data.Add(
            Enforce,
            Observe,
            so,
            TokenScope.BuiltIn,
            ScopeCheckOutcome.OkServiceOwnerBuiltIn,
            Enforce,
            false
        );
        data.Add(
            Enforce,
            Observe,
            so,
            TokenScope.App,
            ScopeCheckOutcome.OkServiceOwnerApp,
            Observe,
            false
        );
        data.Add(Observe, Enforce, so, TokenScope.Wrong, Missing, Enforce, true);
        data.Add(
            Observe,
            Enforce,
            so,
            TokenScope.BuiltIn,
            ScopeCheckOutcome.OkServiceOwnerBuiltIn,
            Observe,
            false
        );
        data.Add(
            Observe,
            Enforce,
            so,
            TokenScope.App,
            ScopeCheckOutcome.OkServiceOwnerApp,
            Enforce,
            false
        );
        return data;
    }

    [Theory]
    [MemberData(nameof(MixedEnforcement))]
    public void Decide_MixedEnforcement_NeverProtectsAppScopesLessThanBuiltIn(
        bool enforceBuiltIn,
        bool enforceApp,
        Caller caller,
        TokenScope tokenScope,
        ScopeCheckOutcome expectedOutcome,
        bool expectedEnforced,
        bool expectedRefuses
    )
    {
        foreach (ScopeAccess access in new[] { ScopeAccess.Read, ScopeAccess.Write })
        {
            ClaimsPrincipal user = CreateUser(caller, ScopeFor(caller, tokenScope, access));
            ScopeDecision decision = ApiScopeRules.Decide(
                ApiScopeRules.GetScopes(user),
                caller == Caller.ServiceOwner,
                access,
                CreateApp(true),
                enforceBuiltIn,
                enforceApp,
                ApiScopeRules.SyncAdapter
            );

            Assert.Equal(expectedOutcome, decision.Outcome);
            Assert.Equal(expectedEnforced, decision.Enforced);
            Assert.Equal(expectedRefuses, decision.Refuses);
        }
    }

    [Fact]
    public void Decide_AppScopeOfOneApp_DoesNotGiveAccessToAnother()
    {
        ScopeDecision decision = ApiScopeRules.Decide(
            new HashSet<string> { "test:app-a/instances.read" },
            false,
            ScopeAccess.Read,
            CreateApp(true, "app-b"),
            true,
            true,
            ApiScopeRules.SyncAdapter
        );

        Assert.Equal(ScopeCheckOutcome.MissingApp, decision.Outcome);
        Assert.True(decision.Refuses);
    }

    [Fact]
    public void Decide_UnknownApp_RequiresBuiltInScope()
    {
        ScopeDecision decision = ApiScopeRules.Decide(
            new HashSet<string> { "test:app-a/instances.read" },
            false,
            ScopeAccess.Read,
            null,
            true,
            true,
            ApiScopeRules.SyncAdapter
        );

        Assert.Equal(ScopeCheckOutcome.MissingBuiltIn, decision.Outcome);
    }

    [Fact]
    public void Decide_AppDefinesOnlyWriteScope_ReadUsesBuiltInScope()
    {
        Application app = CreateApp(false);
        app.ApiScopes = new ApiScopesConfiguration
        {
            Users = new ApiScopes { Write = AppUserWrite },
        };

        ScopeDecision read = ApiScopeRules.Decide(
            new HashSet<string> { ApiScopeRules.InstancesRead },
            false,
            ScopeAccess.Read,
            app,
            true,
            true,
            ApiScopeRules.SyncAdapter
        );

        Assert.Equal(ScopeCheckOutcome.Ok, read.Outcome);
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

        Assert.Equal(expected, ApiScopeRules.GetScopes(user).Contains(ApiScopeRules.InstancesRead));
    }

    [Fact]
    public void GetScopes_PrefersAltinnScopeClaim()
    {
        ClaimsPrincipal user = new(
            new ClaimsIdentity(
                [
                    new Claim("urn:altinn:scope", ApiScopeRules.InstancesWrite),
                    new Claim("scope", ApiScopeRules.InstancesRead),
                ],
                "test"
            )
        );

        IReadOnlySet<string> scopes = ApiScopeRules.GetScopes(user);

        Assert.Contains(ApiScopeRules.InstancesWrite, scopes);
        Assert.DoesNotContain(ApiScopeRules.InstancesRead, scopes);
    }

    [Theory]
    [InlineData("test:[app]/instances.read", "test:my-app/instances.read")]
    [InlineData("[org]:[app]/[app]", "ttd:my-app/my-app")]
    [InlineData(" test:static ", "test:static")]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void ResolvePlaceholders_ReplacesAppAndOrg(string? scope, string? expected)
    {
        Assert.Equal(expected, ApiScopeRules.ResolvePlaceholders(scope, "ttd", "my-app"));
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
            TokenScope.Portal => ApiScopeRules.PortalEndUser,
            TokenScope.Wrong => "altinn:something.else",
            TokenScope.SyncAdapter => ApiScopeRules.SyncAdapter,
            _ => string.Empty,
        };
    }

    private static string BuiltIn(bool serviceOwner, bool read)
    {
        if (serviceOwner)
        {
            return read
                ? ApiScopeRules.ServiceOwnerInstancesRead
                : ApiScopeRules.ServiceOwnerInstancesWrite;
        }

        return read ? ApiScopeRules.InstancesRead : ApiScopeRules.InstancesWrite;
    }

    private static ClaimsPrincipal CreateUser(Caller caller, string scope)
    {
        List<Claim> claims = caller switch
        {
            Caller.ServiceOwner =>
            [
                new Claim("urn:altinn:org", "ttd"),
                new Claim("urn:altinn:scope", scope),
            ],
            _ => [new Claim("urn:altinn:userid", "1337"), new Claim("scope", scope)],
        };

        return new ClaimsPrincipal(new ClaimsIdentity(claims, "test"));
    }

    private static Application CreateApp(bool withApiScopes, string app = "my-app")
    {
        Application application = new() { Id = $"ttd/{app}", Org = "ttd" };
        if (withApiScopes)
        {
            application.ApiScopes = new ApiScopesConfiguration
            {
                Users = new ApiScopes { Read = AppUserRead, Write = AppUserWrite },
                ServiceOwners = new ApiScopes
                {
                    Read = AppServiceOwnerRead,
                    Write = AppServiceOwnerWrite,
                },
            };
        }

        return application;
    }
}
