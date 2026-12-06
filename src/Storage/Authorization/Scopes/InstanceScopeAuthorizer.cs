using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Altinn.AccessManagement.Core.Models;
using Altinn.Platform.Storage.Configuration;
using Altinn.Platform.Storage.Helpers;
using Altinn.Platform.Storage.Interface.Models;
using Altinn.Platform.Storage.Models;
using Altinn.Platform.Storage.Repository;
using Altinn.Platform.Storage.Telemetry;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Altinn.Platform.Storage.Authorization.Scopes;

/// <summary>
/// Checks API scopes for instance endpoints, see <see cref="IInstanceScopeAuthorizer"/>.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>A token with the sync adapter scope is accepted on every instance endpoint.</item>
/// <item>A service owner (a token with the <c>urn:altinn:org</c> claim) needs the built-in service owner
/// scope for the level, or the app's <c>apiScopes.serviceOwners</c> scope when the app sets one. The built-in
/// scope is accepted even then, because such a token is assumed to come from the app itself.</item>
/// <item>A user or system user needs the app's <c>apiScopes.users</c> scope for the level when the app sets
/// one, otherwise the built-in user scope. <c>altinn:portal/enduser</c> is always accepted.</item>
/// </list>
/// <c>[app]</c> in an app's scopes is replaced with the app's name, as app-lib does. An unknown app,
/// such as the app of a missing instance, has no scopes of its own, so the built-in rules apply. Whether a
/// missing scope refuses the request depends on <see cref="InstanceScopeEnforcement"/>: a missing app scope
/// from <see cref="InstanceScopeEnforcement.AppScopes"/>, a missing built-in scope only at
/// <see cref="InstanceScopeEnforcement.All"/>.
/// </remarks>
/// <param name="httpContextAccessor">Gives the request, its endpoint and its user.</param>
/// <param name="applicationRepository">Loads the app metadata with the app's <c>apiScopes</c>.</param>
/// <param name="settings">Which scope checks are enforced, and the sync adapter scope.</param>
/// <param name="logger">The logger.</param>
public sealed partial class InstanceScopeAuthorizer(
    IHttpContextAccessor httpContextAccessor,
    IApplicationRepository applicationRepository,
    IOptions<GeneralSettings> settings,
    ILogger<InstanceScopeAuthorizer> logger
) : IInstanceScopeAuthorizer
{
    /// <summary>
    /// The scope of tokens from the Altinn portal, accepted for users on every app.
    /// </summary>
    public const string PortalEndUser = "altinn:portal/enduser";

    /// <summary>
    /// The built-in scope for users reading instances.
    /// </summary>
    public const string InstancesRead = "altinn:instances.read";

    /// <summary>
    /// The built-in scope for users changing instances.
    /// </summary>
    public const string InstancesWrite = "altinn:instances.write";

    /// <summary>
    /// The built-in scope for service owners reading instances.
    /// </summary>
    public const string ServiceOwnerInstancesRead = "altinn:serviceowner/instances.read";

    /// <summary>
    /// The built-in scope for service owners changing instances.
    /// </summary>
    public const string ServiceOwnerInstancesWrite = "altinn:serviceowner/instances.write";

    private static readonly object _recordedKey = new();

    private readonly GeneralSettings _settings = settings.Value;

    private InstanceScopeEnforcement Enforcement => _settings.InstanceScopeEnforcement;

    /// <summary>
    /// The scopes of the token: the <c>urn:altinn:scope</c> claim of the identity the token validation
    /// creates (<c>AuthenticationTypes.Federation</c>), or the <c>scope</c> claim when it is missing, split on
    /// whitespace. Scopes are compared ordinally, as whole values.
    /// </summary>
    public static IReadOnlySet<string> GetScopes(ClaimsPrincipal user)
    {
        string? claim = user.Identities.FirstOrDefault(i =>
                i.AuthenticationType == "AuthenticationTypes.Federation"
            )
            ?.FindFirst("urn:altinn:scope")
            ?.Value
            ?? user.FindFirst("scope")?.Value;
        return new HashSet<string>(
            claim?.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries) ?? [],
            StringComparer.Ordinal
        );
    }

    /// <summary>
    /// Whether the token has <paramref name="scope"/> as one of its scopes, see <see cref="GetScopes"/>.
    /// A null or empty scope is never held.
    /// </summary>
    public static bool HasScope(ClaimsPrincipal user, string? scope) =>
        !string.IsNullOrEmpty(scope) && GetScopes(user).Contains(scope);

    /// <inheritdoc/>
    public async Task<ProblemDetails?> AuthorizeInstance(
        InstanceInternal? instance,
        ScopeAccess access,
        CancellationToken cancellationToken
    )
    {
        if (access == ScopeAccess.Excluded)
        {
            return null;
        }

        Application? application = instance is null
            ? null
            : await LoadApplication(instance.AppId, cancellationToken);
        return CheckScopes(GetHttpContext().User, access, application, instance?.AppId);
    }

    /// <inheritdoc/>
    public async Task<ProblemDetails?> AuthorizeApplication(
        string? appId,
        ScopeAccess access,
        CancellationToken cancellationToken
    )
    {
        if (access == ScopeAccess.Excluded)
        {
            return null;
        }

        Application? application = await LoadApplication(appId, cancellationToken);
        return CheckScopes(GetHttpContext().User, access, application, appId);
    }

    /// <summary>
    /// Checks the token's scopes against the rules and records the decision on the request's trace. A
    /// missing scope is also counted on <see cref="Metrics.MissingScopes"/>.
    /// </summary>
    /// <returns>Null when the request may continue, otherwise a 403 problem that lists the scopes that
    /// give access.</returns>
    private ProblemDetails? CheckScopes(
        ClaimsPrincipal user,
        ScopeAccess access,
        Application? application,
        string? appId
    )
    {
        IReadOnlySet<string> scopes = GetScopes(user);
        if (HasScope(user, _settings.InstanceSyncAdapterScope))
        {
            return Allowed("sync_adapter", access);
        }

        if (user.GetOrg() is not null)
        {
            string builtIn = BuiltInScope(serviceOwner: true, access);
            string? appScope = AppScope(application?.ApiScopes?.ServiceOwners, access, application);
            if (scopes.Contains(builtIn))
            {
                return Allowed("ok_serviceowner_builtin", access);
            }

            if (appScope is null)
            {
                return Missing(user, appDefined: false, access, [builtIn], appId);
            }

            return scopes.Contains(appScope)
                ? Allowed("ok_serviceowner_app", access)
                : Missing(user, appDefined: true, access, [builtIn, appScope], appId);
        }

        string? userAppScope = AppScope(application?.ApiScopes?.Users, access, application);
        string required = userAppScope ?? BuiltInScope(serviceOwner: false, access);
        return scopes.Contains(PortalEndUser) || scopes.Contains(required)
            ? Allowed("ok", access)
            : Missing(user, appDefined: userAppScope is not null, access, [required], appId);
    }

    private ProblemDetails? Allowed(string outcome, ScopeAccess access)
    {
        Record(outcome, access, out _);
        return null;
    }

    /// <param name="user">The caller.</param>
    /// <param name="appDefined">Whether the missing scope is one the app defines.</param>
    /// <param name="access">The scope level the endpoint requires.</param>
    /// <param name="requiredScopes">The scopes an API client can request for this access, any one of which is
    /// enough. <c>altinn:portal/enduser</c>, which Altinn's own portal uses, is accepted for users but not
    /// listed.</param>
    /// <param name="appId">The app, for the request trace.</param>
    private ProblemDetails? Missing(
        ClaimsPrincipal user,
        bool appDefined,
        ScopeAccess access,
        IReadOnlyList<string> requiredScopes,
        string? appId
    )
    {
        bool refuse = appDefined
            ? Enforcement != InstanceScopeEnforcement.RecordOnly
            : Enforcement == InstanceScopeEnforcement.All;
        string outcome = appDefined ? "missing_app" : "missing_builtin";

        if (Record(outcome, access, out Activity? trace))
        {
            string? clientId = user.FindFirstValue("client_id");
            Metrics.MissingScopes.Add(
                1,
                new KeyValuePair<string, object?>("client.id", clientId),
                new KeyValuePair<string, object?>("scope_check", outcome)
            );

            // Identifies the client. The token itself is never recorded.
            trace?.SetTag("scope_refused", refuse);
            trace?.SetTag("scope_app_id", appId);
            trace?.SetTag("client.id", clientId);
            trace?.SetTag("client.consumer.id", GetConsumerId(user));
            trace?.SetTag(
                "scope_token_scopes",
                string.Join(' ', GetScopes(user).Order(StringComparer.Ordinal))
            );
        }

        return refuse ? AuthorizationProblems.InsufficientScope(access, requiredScopes) : null;
    }

    /// <summary>
    /// Adds the decision to the request's trace as the <c>scope_check</c> and <c>scope_access</c> tags,
    /// unless the request already has a decision. An endpoint that checks several times records its first
    /// decision only.
    /// </summary>
    /// <param name="outcome">The decision.</param>
    /// <param name="access">The scope level the endpoint requires.</param>
    /// <param name="trace">The request's trace, or null when the request is not traced.</param>
    /// <returns>Whether this is the request's first decision.</returns>
    private bool Record(string outcome, ScopeAccess access, out Activity? trace)
    {
        HttpContext httpContext = GetHttpContext();
        trace = null;
        if (!httpContext.Items.TryAdd(_recordedKey, outcome))
        {
            return false;
        }

        trace = httpContext.Features.Get<IHttpActivityFeature>()?.Activity;
        trace?.SetTag("scope_check", outcome);
        trace?.SetTag("scope_access", access.ToName());
        return true;
    }

    private static string BuiltInScope(bool serviceOwner, ScopeAccess access) =>
        (serviceOwner, access) switch
        {
            (true, ScopeAccess.Read) => ServiceOwnerInstancesRead,
            (true, _) => ServiceOwnerInstancesWrite,
            (false, ScopeAccess.Read) => InstancesRead,
            (false, _) => InstancesWrite,
        };

    /// <summary>
    /// The app's own scope for the level, with <c>[app]</c> replaced, or null when the app
    /// sets none.
    /// </summary>
    private static string? AppScope(
        ApiScopes? apiScopes,
        ScopeAccess access,
        Application? application
    )
    {
        string? scope = access == ScopeAccess.Read ? apiScopes?.Read : apiScopes?.Write;
        if (application is null || string.IsNullOrWhiteSpace(scope))
        {
            return null;
        }

        string[] appIdParts = application.Id.Split('/');
        string app = appIdParts.Length > 1 ? appIdParts[1] : appIdParts[0];
        return scope.Replace("[app]", app, StringComparison.Ordinal);
    }

    private async Task<Application?> LoadApplication(
        string? appId,
        CancellationToken cancellationToken
    )
    {
        if (string.IsNullOrEmpty(appId))
        {
            return null;
        }

        string[] parts = appId.Split('/');
        if (parts.Length != 2 || parts[0].Length == 0 || parts[1].Length == 0)
        {
            return null;
        }

        try
        {
            return await applicationRepository.FindOne(appId, parts[0], cancellationToken);
        }
        catch (Exception e)
            when (e is not OperationCanceledException
                && Enforcement == InstanceScopeEnforcement.RecordOnly
            )
        {
            // When nothing is enforced, the app's own scopes cannot refuse the request, so a failure to load
            // them must not fail it either. The built-in rules apply instead.
            LogApplicationLoadFailed(logger, e, appId);
            return null;
        }
    }

    private HttpContext GetHttpContext() =>
        httpContextAccessor.HttpContext
        ?? throw new InvalidOperationException("API scopes are checked only within a request.");

    /// <summary>
    /// The organization number of the consumer claim, or null.
    /// </summary>
    private static string? GetConsumerId(ClaimsPrincipal user)
    {
        string? consumer = user.FindFirstValue("consumer");
        if (string.IsNullOrWhiteSpace(consumer))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<OrgClaim>(consumer)?.ID;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "Could not load the app metadata of {AppId} to check its API scopes; the built-in scope rules apply"
    )]
    private static partial void LogApplicationLoadFailed(
        ILogger logger,
        Exception exception,
        string appId
    );
}
