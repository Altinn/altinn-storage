using System.Threading;
using System.Threading.Tasks;
using Altinn.Platform.Storage.Configuration;
using Altinn.Platform.Storage.Models;
using Microsoft.AspNetCore.Mvc;

namespace Altinn.Platform.Storage.Authorization.Scopes;

/// <summary>
/// Checks the API scopes of the current request against the scope level the endpoint requires, by the rules
/// described on <see cref="InstanceScopeAuthorizer"/>.
/// The decision is made without asking Altinn Authorization and recorded on the request's trace, and a
/// missing scope is counted on a metric by client. Whether a missing scope is refused depends on
/// <see cref="InstanceScopeEnforcement"/>.
/// </summary>
public interface IInstanceScopeAuthorizer
{
    /// <summary>
    /// Checks the scopes for <paramref name="access"/> against the app of <paramref name="instance"/>. A
    /// missing instance has an unknown app, so the built-in scopes are required.
    /// <see cref="ScopeAccess.Excluded"/> is not checked.
    /// </summary>
    /// <returns>Null when the request may continue, otherwise a 403 problem that lists the scopes that give
    /// access.</returns>
    Task<ProblemDetails?> AuthorizeInstance(
        InstanceInternal? instance,
        ScopeAccess access,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Checks the scopes for <paramref name="access"/> against the app <paramref name="appId"/>, for endpoints
    /// that have no instance yet. Without an app id, or for an unknown app, the built-in scopes are required.
    /// </summary>
    /// <returns>Null when the request may continue, otherwise a 403 problem.</returns>
    Task<ProblemDetails?> AuthorizeApplication(
        string? appId,
        ScopeAccess access,
        CancellationToken cancellationToken
    );
}
