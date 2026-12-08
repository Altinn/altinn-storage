using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Altinn.Authorization.ABAC.Xacml.JsonProfile;
using Altinn.Common.AccessToken.Services;
using Altinn.Common.PEP.Interfaces;
using Altinn.Platform.Storage.Authorization;
using Altinn.Platform.Storage.Authorization.Scopes;
using Altinn.Platform.Storage.Clients;
using Altinn.Platform.Storage.Configuration;
using Altinn.Platform.Storage.Controllers;
using Altinn.Platform.Storage.Interface.Models;
using Altinn.Platform.Storage.Models;
using Altinn.Platform.Storage.Repository;
using Altinn.Platform.Storage.UnitTest.Fixture;
using Altinn.Platform.Storage.UnitTest.Mocks;
using Altinn.Platform.Storage.UnitTest.Mocks.Authentication;
using Altinn.Platform.Storage.UnitTest.Mocks.Clients;
using Altinn.Platform.Storage.UnitTest.Mocks.Repository;
using Altinn.Platform.Storage.UnitTest.Utils;
using Altinn.Platform.Storage.Wrappers;
using AltinnCore.Authentication.JwtCookie;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Wolverine;
using Xunit;

namespace Altinn.Platform.Storage.UnitTest.TestingControllers;

/// <summary>
/// The API scope check on instance endpoints, through the HTTP pipeline.
/// </summary>
public class ScopeCheckTests : IAsyncLifetime
{
    private const string AppId = "tdd/endring-av-navn";
    private const string InstancePath =
        "storage/api/v1/instances/1337/46133fb5-a9f2-45d4-90b1-f6d93ad40713";
    private const string MissingInstancePath =
        "storage/api/v1/instances/1337/0d1c1c62-6b4b-4d8f-9e4d-2b1c5b0f1a3e";
    private const string AppUserReadScope = "test:[app]/instances.read";
    private const string AppServiceOwnerWriteScope = "test:[org]/[app]/serviceowner.write";

    private readonly TestApplicationFactory<InstancesController> _factory = new();
    private TestTelemetry _telemetry = null!;
    private IServiceProvider _services = null!;

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync() => _factory.DisposeAsync().AsTask();

    [Theory]
    [InlineData(InstancePath)]
    [InlineData(MissingInstancePath)]
    public async Task Enforce_WrongScope_Returns403ProblemWithoutAskingThePdp(string path)
    {
        Mock<IPDP> pdp = new(MockBehavior.Strict);
        HttpClient client = GetClient(InstanceScopeEnforcement.All, pdp: pdp);
        SetToken(client, PrincipalUtil.GetToken(3, 1337, 3, scopes: ["altinn:something"]));

        using HttpResponseMessage response = await client.GetAsync(path);

        await AssertInsufficientScope(response, InstanceScopeAuthorizer.InstancesRead);
        pdp.VerifyNotAsked();
        await _telemetry.AssertScopeCheckAsync(response, "missing_builtin", "read");
    }

    [Theory]
    [InlineData(false, InstanceScopeAuthorizer.InstancesRead, true, "ok")]
    [InlineData(true, InstanceScopeAuthorizer.InstancesRead, false, "missing_app")]
    [InlineData(true, "test:endring-av-navn/instances.read", true, "ok")]
    public async Task Enforce_InstanceRead_RequiresTheBuiltInOrTheAppsUserScope(
        bool withApiScopes,
        string scope,
        bool allowed,
        string outcome
    )
    {
        HttpClient client = GetClient(InstanceScopeEnforcement.All, withApiScopes: withApiScopes);
        SetToken(client, PrincipalUtil.GetToken(3, 1337, 3, scopes: [scope]));

        using HttpResponseMessage response = await client.GetAsync(InstancePath);

        if (allowed)
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }
        else
        {
            await AssertInsufficientScope(response, "test:endring-av-navn/instances.read");
        }

        await _telemetry.AssertScopeCheckAsync(response, outcome, "read");
    }

    [Fact]
    public async Task Enforce_MissingAppScope_Returns403ListingTheAppsScopeWithoutAskingThePdp()
    {
        Mock<IPDP> pdp = new(MockBehavior.Strict);
        HttpClient client = GetClient(
            InstanceScopeEnforcement.AppScopes,
            pdp: pdp,
            withApiScopes: true
        );
        SetToken(
            client,
            PrincipalUtil.GetToken(3, 1337, 3, scopes: [InstanceScopeAuthorizer.InstancesRead])
        );

        using HttpResponseMessage response = await client.GetAsync(InstancePath);

        await AssertInsufficientScope(response, "test:endring-av-navn/instances.read");
        pdp.VerifyNotAsked();
    }

    [Fact]
    public async Task Enforce_OtherPartyInTheRoute_IsNotChecked()
    {
        // The instance belongs to party 1337. Only the instance guid identifies it.
        HttpClient client = GetClient(InstanceScopeEnforcement.All);
        SetToken(
            client,
            PrincipalUtil.GetToken(3, 1337, 3, scopes: [InstanceScopeAuthorizer.InstancesRead])
        );

        using HttpResponseMessage response = await client.GetAsync(
            "storage/api/v1/instances/1606/46133fb5-a9f2-45d4-90b1-f6d93ad40713"
        );

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Enforce_EndpointWithItsOwnAuthorization_Returns403ListingTheScopes()
    {
        Mock<IPDP> pdp = new(MockBehavior.Strict);
        HttpClient client = GetClient(InstanceScopeEnforcement.All, pdp: pdp);
        SetToken(client, PrincipalUtil.GetToken(3, 1337, 3, scopes: ["altinn:something"]));

        using HttpResponseMessage response = await client.PostAsync(
            $"{InstancePath}/lock",
            JsonContent.Create(new { ttlSeconds = 60 })
        );

        await AssertInsufficientScope(response, InstanceScopeAuthorizer.InstancesWrite);
        pdp.VerifyNotAsked();
        await _telemetry.AssertScopeCheckAsync(response, "missing_builtin", "write");
    }

    /// <summary>
    /// A search needs the built-in scope, also with the app id of an app that defines its own scopes.
    /// </summary>
    [Theory]
    [InlineData(InstanceScopeAuthorizer.InstancesRead, HttpStatusCode.OK)]
    [InlineData("test:endring-av-navn/instances.read", HttpStatusCode.Forbidden)]
    public async Task Enforce_SearchWithAppId_NeedsTheBuiltInScope(
        string scope,
        HttpStatusCode expected
    )
    {
        HttpClient client = GetClient(InstanceScopeEnforcement.All, withApiScopes: true);
        SetToken(client, PrincipalUtil.GetToken(3, 1337, 3, scopes: [scope]));

        using HttpResponseMessage response = await client.GetAsync(
            $"storage/api/v1/instances?appId={AppId}&instanceOwner.partyId=1337"
        );

        if (expected == HttpStatusCode.Forbidden)
        {
            await AssertInsufficientScope(response, InstanceScopeAuthorizer.InstancesRead);
        }
        else
        {
            Assert.Equal(expected, response.StatusCode);
        }
    }

    [Fact]
    public async Task Enforce_SystemUserWithoutScope_IsCheckedAsAUser()
    {
        Mock<IPDP> pdp = new(MockBehavior.Strict);
        HttpClient client = GetClient(InstanceScopeEnforcement.All, pdp: pdp);
        SetToken(
            client,
            PrincipalUtil.GetSystemUserToken(
                "49913a53-0bf9-47fc-9cad-6aa3dc825008",
                "725736800",
                scopes: ["altinn:something"]
            )
        );

        using HttpResponseMessage response = await client.GetAsync(InstancePath);

        await AssertInsufficientScope(response, InstanceScopeAuthorizer.InstancesRead);
        pdp.VerifyNotAsked();
    }

    [Fact]
    public async Task Enforce_InstantiationWithoutScope_Returns403ProblemWithoutAskingThePdp()
    {
        Mock<IPDP> pdp = new(MockBehavior.Strict);
        HttpClient client = GetClient(InstanceScopeEnforcement.All, pdp: pdp);
        SetToken(
            client,
            PrincipalUtil.GetOrgToken("tdd", scope: InstanceScopeAuthorizer.InstancesWrite)
        );

        using HttpResponseMessage response = await client.PostAsync(
            $"storage/api/v1/instances?appId={AppId}",
            JsonContent.Create(new Instance { InstanceOwner = new() { PartyId = "1337" } })
        );

        await AssertInsufficientScope(response, InstanceScopeAuthorizer.ServiceOwnerInstancesWrite);
        pdp.VerifyNotAsked();
        await _telemetry.AssertScopeCheckAsync(response, "missing_builtin", "write");
    }

    [Fact]
    public async Task Enforce_InstantiationWithTheAppsServiceOwnerScope_IsAllowed()
    {
        HttpClient client = GetClient(InstanceScopeEnforcement.All, withApiScopes: true);
        SetToken(
            client,
            PrincipalUtil.GetOrgToken("tdd", scope: "test:tdd/endring-av-navn/serviceowner.write")
        );

        using HttpResponseMessage response = await client.PostAsync(
            $"storage/api/v1/instances?appId={AppId}",
            JsonContent.Create(new Instance { InstanceOwner = new() { PartyId = "1337" } })
        );

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        await _telemetry.AssertScopeCheckAsync(response, "ok_serviceowner_app", "write");
    }

    [Theory]
    [InlineData("test:custom/syncadapter", HttpStatusCode.OK, "sync_adapter")]
    [InlineData(
        AuthorizationServiceFactory.SyncAdapterScope,
        HttpStatusCode.Forbidden,
        "missing_builtin"
    )]
    public async Task Enforce_SyncAdapter_IsRecognisedByTheConfiguredScope(
        string tokenScope,
        HttpStatusCode expected,
        string outcome
    )
    {
        HttpClient client = GetClient(
            InstanceScopeEnforcement.All,
            syncAdapterScope: "test:custom/syncadapter"
        );
        SetToken(client, PrincipalUtil.GetToken(3, 1337, 3, scopes: [tokenScope]));

        using HttpResponseMessage response = await client.GetAsync(InstancePath);

        Assert.Equal(expected, response.StatusCode);
        await _telemetry.AssertScopeCheckAsync(response, outcome, "read");
    }

    /// <summary>
    /// Sends a token without any instance scope to every endpoint of the controllers that take the
    /// authorization service or the scope authorizer, and records the scope level each one enforces: "Read"
    /// or "Write" when it answers 403 <c>insufficient_scope</c> with that level's built-in scope, otherwise
    /// "not checked". A new endpoint, or one that changes level, shows up in the snapshot diff. A refusal
    /// must come before Altinn Authorization is asked.
    /// </summary>
    [Fact]
    public async Task Enforce_InstanceEndpoints_ScopeLevels()
    {
        Mock<IPDP> pdp = new Mock<IPDP>().SetupPermit(false);
        HttpClient client = GetClient(InstanceScopeEnforcement.All, pdp: pdp);
        SetToken(client, PrincipalUtil.GetToken(3, 1337, 3, scopes: ["altinn:something"]));

        List<(RouteEndpoint Endpoint, ControllerActionDescriptor Action)> endpoints = _services
            .GetRequiredService<EndpointDataSource>()
            .Endpoints.OfType<RouteEndpoint>()
            .Select(e => (e, e.Metadata.GetMetadata<ControllerActionDescriptor>()!))
            .Where(e => e.Item2 is not null && IsInstanceController(e.Item2.ControllerTypeInfo))
            .ToList();
        Assert.NotEmpty(endpoints);

        SortedDictionary<string, string> levels = new(StringComparer.Ordinal);
        List<string> askedThePdp = [];
        foreach ((RouteEndpoint endpoint, ControllerActionDescriptor descriptor) in endpoints)
        {
            string method = endpoint.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods[0];
            string action = $"{descriptor.ControllerName}.{descriptor.ActionName}";
            using HttpRequestMessage request = CreateRequest(
                method,
                endpoint.RoutePattern.RawText!,
                action
            );
            int pdpCallsBefore = pdp.Invocations.Count;

            using HttpResponseMessage response = await client.SendAsync(request);

            string level = await GetEnforcedLevel(response);
            levels[action] = level;
            if (level != "not checked" && pdp.Invocations.Count != pdpCallsBefore)
            {
                askedThePdp.Add(action);
            }
        }

        Assert.Empty(askedThePdp);
        await VerifyXunit.Verifier.Verify(levels);
    }

    private static bool IsInstanceController(Type controller) =>
        controller
            .GetConstructors()
            .SelectMany(constructor => constructor.GetParameters())
            .Any(parameter =>
                parameter.ParameterType == typeof(IAuthorization)
                || parameter.ParameterType == typeof(IInstanceScopeAuthorizer)
            );

    private static async Task<string> GetEnforcedLevel(HttpResponseMessage response)
    {
        string body = await response.Content.ReadAsStringAsync();
        if (
            response.StatusCode != HttpStatusCode.Forbidden
            || !body.Contains("insufficient_scope", StringComparison.Ordinal)
        )
        {
            return "not checked";
        }

        if (body.Contains(InstanceScopeAuthorizer.InstancesRead, StringComparison.Ordinal))
        {
            return "Read";
        }

        return body.Contains(InstanceScopeAuthorizer.InstancesWrite, StringComparison.Ordinal)
            ? "Write"
            : body;
    }

    private static void SetToken(HttpClient client, string token) =>
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

    private static async Task AssertInsufficientScope(
        HttpResponseMessage response,
        params string[] requiredScopes
    )
    {
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        using JsonDocument problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("insufficient_scope", problem.RootElement.GetProperty("type").GetString());
        string? detail = problem.RootElement.GetProperty("detail").GetString();
        Assert.StartsWith("The token has no scope that gives ", detail);
        Assert.DoesNotContain("{", detail);
        Assert.Equal(
            requiredScopes,
            problem
                .RootElement.GetProperty("requiredScopes")
                .EnumerateArray()
                .Select(scope => scope.GetString())
        );
    }

    private HttpClient GetClient(
        InstanceScopeEnforcement enforcement,
        Mock<IPDP>? pdp = null,
        bool withApiScopes = false,
        string? syncAdapterScope = null
    )
    {
        Mock<IApplicationRepository> applicationRepository = new();
        applicationRepository
            .Setup(r =>
                r.FindOne(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())
            )
            .ReturnsAsync(
                (string appId, string org, CancellationToken _) =>
                    new Application
                    {
                        Id = appId,
                        Org = org,
                        Title = new() { { "nb", "Test" } },
                        DataTypes = [],
                        PartyTypesAllowed = new(),
                        ApiScopes = withApiScopes
                            ? new ApiScopesConfiguration
                            {
                                Users = new ApiScopes { Read = AppUserReadScope },
                                ServiceOwners = new ApiScopes { Write = AppServiceOwnerWriteScope },
                            }
                            : null,
                    }
            );

        var factory = _factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureTestServices(services =>
            {
                services.AddMockRepositories();
                services.AddSingleton(applicationRepository.Object);
                services.AddSingleton(new Mock<IKeyVaultClientWrapper>().Object);
                services.AddSingleton<
                    IPartiesWithInstancesClient,
                    PartiesWithInstancesClientMock
                >();
                services.AddSingleton<IPDP, PepWithPDPAuthorizationMockSI>();
                if (pdp is not null)
                {
                    services.AddSingleton(pdp.Object);
                }

                services.AddSingleton<
                    IPostConfigureOptions<JwtCookieOptions>,
                    JwtCookiePostConfigureOptionsStub
                >();
                services.AddSingleton<IPublicSigningKeyProvider, PublicSigningKeyProviderMock>();
                services.AddSingleton(new Mock<IMessageBus>().Object);
                services.PostConfigure<GeneralSettings>(settings =>
                {
                    settings.InstanceScopeEnforcement = enforcement;
                    if (syncAdapterScope is not null)
                    {
                        settings.InstanceSyncAdapterScope = syncAdapterScope;
                    }
                });
            });
        });

        HttpClient client = factory.CreateClient();
        TestTelemetry.IdentifyRequests(client);
        _telemetry = factory.Services.GetRequiredService<TestTelemetry>();
        _services = factory.Services;
        return client;
    }

    /// <summary>
    /// A request to the test instance that gets past the endpoint's own validation of the request, so the
    /// scope check is reached.
    /// </summary>
    private static HttpRequestMessage CreateRequest(
        string method,
        string routeTemplate,
        string action
    )
    {
        const string instanceGuid = "46133fb5-a9f2-45d4-90b1-f6d93ad40713";
        string dataGuid = Guid.NewGuid().ToString();
        string path = Regex.Replace(routeTemplate, @"\{([^}:?]+)[^}]*\}", match =>
            match.Groups[1].Value switch
            {
                "instanceOwnerPartyId" => "1337",
                "instanceGuid" => instanceGuid,
                "dataGuid" => dataGuid,
                _ => Guid.NewGuid().ToString(),
            }
        );
        (string query, string body) = action switch
        {
            "Data.CreateAndUploadData" => ("?dataType=default", "content"),
            "Data.Update" => ("", $$"""{"id":"{{dataGuid}}","instanceGuid":"{{instanceGuid}}"}"""),
            "InstanceEvents.Post" => (
                "",
                $$"""{"instanceId":"1337/{{instanceGuid}}","eventType":"Saved"}"""
            ),
            "InstanceLock.UpdateInstanceLock" => ("", """{"ttlSeconds":60}"""),
            "InstanceMutations.CommitMutation" => ("", """{"dataValues":{"key":"value"}}"""),
            "Instances.Post" => ($"?appId={AppId}", """{"instanceOwner":{"partyId":"1337"}}"""),
            "Instances.UpdateReadStatus" => ("?status=Read", "{}"),
            "Instances.UpdateSubstatus" => ("", """{"label":"label"}"""),
            "Instances.UpdatePresentationTexts" => ("", """{"texts":{"key":"value"}}"""),
            "Instances.UpdateDataValues" => ("", """{"values":{"key":"value"}}"""),
            "Process.PutInstanceAndEvents" => (
                "",
                """{"state":{"started":"2026-01-01T00:00:00Z"},"events":[]}"""
            ),
            "Sign.Sign" => (
                "",
                """{"signee":{"userId":"3"},"signatureDocumentDataType":"signature"}"""
            ),
            _ => ("", "{}"),
        };

        HttpRequestMessage request = new(new HttpMethod(method), "/" + path + query);
        if (method is "POST" or "PUT" or "PATCH")
        {
            request.Content =
                action == "Data.CreateAndUploadData"
                    ? new StringContent(body, Encoding.UTF8, "application/octet-stream")
                    : new StringContent(body, Encoding.UTF8, "application/json");
        }

        if (action == "InstanceLock.UpdateInstanceLock")
        {
            request.Headers.Add(
                "Altinn-Storage-Lock-Token",
                new LockToken(1, new byte[20]).CreateToken()
            );
        }

        return request;
    }
}
