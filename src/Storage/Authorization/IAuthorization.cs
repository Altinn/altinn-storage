using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Altinn.Authorization.ABAC.Xacml.JsonProfile;
using Altinn.Platform.Storage.Helpers;
using Altinn.Platform.Storage.Interface.Models;
using Altinn.Platform.Storage.Models;
using Microsoft.AspNetCore.Mvc;

namespace Altinn.Platform.Storage.Authorization;

/// <summary>
/// Interface for the authorization service
/// </summary>
public interface IAuthorization
{
    /// <summary>
    /// Authorize instances, and returns a list of MesseageBoxInstances with information about read and write rights of each instance.
    /// </summary>
    /// <param name="instances">The instances to authorize.</param>
    /// <param name="keyAccessMode">Whether to also authorize write, delete, instantiate and sign.</param>
    /// <param name="unavailableWhenUndecided">
    /// Whether an instance that has no permitted action and that Altinn Authorization could not decide
    /// on gives a 503 problem instead of being left out. For reading a single instance, where the caller
    /// should be told that a retry may succeed.
    /// </param>
    /// <returns>
    /// The authorized instances, or a 503 problem when Altinn Authorization gave no response. An instance
    /// that Altinn Authorization could not decide on is left out, as a refused one is, unless
    /// <paramref name="unavailableWhenUndecided"/> is set.
    /// </returns>
    public Task<(
        List<MessageBoxInstance>? Instances,
        ProblemDetails? Problem
    )> AuthorizeMessageBoxInstances(
        List<InstanceInternal> instances,
        bool keyAccessMode,
        bool unavailableWhenUndecided = false
    );

    /// <summary>
    /// Authorizes a given action on a storage instance. The sync adapter scope bypasses nothing here.
    /// </summary>
    /// <returns>
    /// Null when the user is authorized, 403 when the user is not, and 503 when Altinn Authorization
    /// gave no decision.
    /// </returns>
    public Task<ProblemDetails?> AuthorizeInstanceAction(
        InstanceInternal instance,
        string action,
        string? task = null
    );

    /// <summary>
    /// Authorizes the current user to perform <paramref name="action"/> on <paramref name="instance"/>.
    /// The XACML request includes the instance's process context (current task or end event), and the
    /// decision is cached. A missing instance is refused without asking the PDP.
    /// </summary>
    /// <param name="instance">The instance to authorize against, or null when no instance exist.</param>
    /// <param name="action">The action to authorize, e.g. "read", "write" or "delete".</param>
    /// <param name="syncAdapterBypass">
    /// Whether a caller with the sync adapter scope (<see cref="HasSyncAdapterScope"/>) is authorized without
    /// asking the PDP, also for a missing instance. By default the PDP decides for the sync adapter as for any
    /// other caller.
    /// </param>
    /// <param name="cancellationToken">Cancels the request to Altinn Authorization.</param>
    /// <returns>
    /// Null when the user is authorized. Otherwise the problem to answer with: 403 when the user is not
    /// authorized or the instance is missing, 503 when Altinn Authorization gave no decision and a retry
    /// may succeed. With <paramref name="syncAdapterBypass"/>, the sync adapter gets null also for a missing
    /// instance, so the caller must still check that the instance exists.
    /// the <c>GetAuthorizedInstance</c> overloads makes that check.
    /// </returns>
    public Task<ProblemDetails?> AuthorizeInstanceRequest(
        InstanceInternal? instance,
        string action,
        bool syncAdapterBypass = false,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Loads the instance identified by <paramref name="instanceGuid"/> and authorizes the current user to perform
    /// <paramref name="action"/> on it. In order:
    /// <list type="number">
    /// <item>An instance of another party than <paramref name="instanceOwnerPartyId"/> is treated as missing,
    /// when the party check is enforced.</item>
    /// <item>The API scopes are checked against the scope level the endpoint declares with
    /// <see cref="Scopes.InstanceScopeAccessAttribute"/>, see <see cref="Scopes.IInstanceScopeAuthorizer"/>.
    /// A missing scope is a 403 decided without asking Altinn Authorization.</item>
    /// <item>The action is authorized as <see cref="AuthorizeInstanceRequest"/> does.</item>
    /// </list>
    /// </summary>
    /// <param name="instanceOwnerPartyId">
    /// The party id of the instance owner from the route, or null for a route without it.
    /// </param>
    /// <param name="instanceGuid">The id of the instance.</param>
    /// <param name="action">The action to authorize, e.g. "read", "write" or "delete".</param>
    /// <param name="includeElements">Whether to load the instance's data elements.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <param name="syncAdapterBypass">
    /// Whether a caller with the sync adapter scope is authorized without asking the PDP, as for
    /// <see cref="AuthorizeInstanceRequest"/>.
    /// </param>
    /// <returns>
    /// Exactly one of <c>Instance</c> and <c>Problem</c> is set. <c>Instance</c> is the loaded instance when
    /// the user is authorized and the instance exists. Otherwise <c>Problem</c> is the response to give: 404
    /// when the instance does not exist, without asking Altinn Authorization, 403 when the user is not
    /// authorized, and 503 when Altinn Authorization gave no decision.
    /// </returns>
    public Task<(InstanceInternal? Instance, ProblemDetails? Problem)> GetAuthorizedInstance(
        int? instanceOwnerPartyId,
        Guid instanceGuid,
        string action,
        bool includeElements,
        CancellationToken cancellationToken,
        bool syncAdapterBypass = false
    );

    /// <summary>
    /// Loads the instance and checks the party in the route and the API scopes as
    /// <see cref="GetAuthorizedInstance"/> does, without asking Altinn Authorization. It is for endpoints whose
    /// access rules are not a single action on the instance, such as process next after the version checks
    /// (<see cref="AuthorizeProcessNext"/>), the app owner's own access, several actions, or the lock token:
    /// the caller must authorize the returned instance itself before using it.
    /// </summary>
    /// <param name="instanceOwnerPartyId">
    /// The party id of the instance owner from the route, or null for a route without it.
    /// </param>
    /// <param name="instanceGuid">The id of the instance.</param>
    /// <param name="includeElements">Whether to load the instance's data elements.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>
    /// Exactly one of <c>Instance</c> and <c>Problem</c> is set: 404 for a missing instance, 403 for a missing
    /// scope.
    /// </returns>
    public Task<(
        InstanceInternal? Instance,
        ProblemDetails? Problem
    )> GetInstanceForOwnAuthorization(
        int? instanceOwnerPartyId,
        Guid instanceGuid,
        bool includeElements,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Loads the instance as <see cref="GetInstanceForOwnAuthorization"/> does and authorizes the current user for
    /// the instance's current task, as <see cref="AuthorizeCurrentTask"/> does.
    /// </summary>
    /// <param name="instanceOwnerPartyId">
    /// The party id of the instance owner from the route, or null for a route without it.
    /// </param>
    /// <param name="instanceGuid">The id of the instance.</param>
    /// <param name="includeElements">Whether to load the instance's data elements.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <param name="syncAdapterBypass">
    /// Whether a caller with the sync adapter scope is authorized without asking the PDP.
    /// </param>
    /// <returns>
    /// Exactly one of <c>Instance</c> and <c>Problem</c> is set, as for <see cref="GetAuthorizedInstance"/>.
    /// </returns>
    public Task<(
        InstanceInternal? Instance,
        ProblemDetails? Problem
    )> GetAuthorizedInstanceForCurrentTask(
        int? instanceOwnerPartyId,
        Guid instanceGuid,
        bool includeElements,
        CancellationToken cancellationToken,
        bool syncAdapterBypass = false
    );

    /// <summary>
    /// Authorizes the current user to work on the instance's current task: to lock the instance or a data
    /// element, or to update presentation texts or data values. The user needs one of the actions that allow
    /// process next for the task type, or "reject", since the flow type is not known before process next.
    /// An instance without a current task needs "write". The app that owns the instance is authorized without
    /// asking the PDP: it acts on behalf of a user it has already authorized.
    /// </summary>
    /// <param name="instance">The instance.</param>
    /// <param name="syncAdapterBypass">
    /// Whether a caller with the sync adapter scope is authorized without asking the PDP. By default the PDP
    /// decides for the sync adapter as for any other caller.
    /// </param>
    /// <returns>Null when authorized, otherwise 403, or 503 when Altinn Authorization gave no decision.</returns>
    public Task<ProblemDetails?> AuthorizeCurrentTask(
        InstanceInternal instance,
        bool syncAdapterBypass = false
    );

    /// <summary>
    /// Authorizes the current user to move the process to <paramref name="nextProcessState"/>, with the actions
    /// that allow process next for the current task type, or "reject" for an abandon flow. An instance without a
    /// current task (an ended or not-started process) admits only the app that owns the instance, which is
    /// authorized without asking the PDP.
    /// </summary>
    /// <param name="instance">The instance.</param>
    /// <param name="nextProcessState">
    /// The incoming process state, whose flow type can name another task to authorize for (e.g.
    /// AbandonCurrentMoveToNext).
    /// </param>
    /// <returns>Null when authorized, otherwise 403, or 503 when Altinn Authorization gave no decision.</returns>
    public Task<ProblemDetails?> AuthorizeProcessNext(
        InstanceInternal instance,
        ProcessState nextProcessState
    );

    /// <summary>
    /// Loads the instance for the process information Altinn Authorization bases its decisions on. The
    /// caller is not authorized: the endpoint that uses this is called by Altinn Authorization itself.
    /// </summary>
    /// <returns>The instance, or null when it is missing or belongs to another party.</returns>
    public Task<InstanceInternal?> GetInstanceForAuthInfo(
        int instanceOwnerPartyId,
        Guid instanceGuid,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Authorizes that the user has one or more of the actions on a storage instance. The sync adapter
    /// scope bypasses nothing here.
    /// </summary>
    /// <returns>
    /// Null when the user is authorized for at least one of the actions. Otherwise 503 when Altinn
    /// Authorization gave no decision, and 403 when it refused.
    /// </returns>
    public Task<ProblemDetails?> AuthorizeAnyOfInstanceActions(
        InstanceInternal instance,
        List<string> actions
    );

    /// <summary>
    /// Authorize storage instances, and returns the instances that the user has the right to read. The
    /// sync adapter scope bypasses nothing here.
    /// </summary>
    /// <returns>
    /// The instances the user may read, or a 503 problem when Altinn Authorization gave no response. An
    /// instance that Altinn Authorization could not decide on is left out, as a refused one is.
    /// </returns>
    public Task<(List<InstanceInternal>? Instances, ProblemDetails? Problem)> AuthorizeInstances(
        List<InstanceInternal> instances
    );

    /// <summary>
    /// Verifies that the user has at least one of the supplied scopes.
    /// </summary>
    /// <param name="requiredScope">Required scopes</param>
    /// <returns>true if the current user has any of the scopes provided.</returns>
    public bool UserHasRequiredScope(List<string> requiredScope);

    /// <summary>
    /// Verifies that the user has the supplied scope.
    /// </summary>
    /// <param name="requiredScope">Required scopes</param>
    /// <returns>true if the current user has the scope provided.</returns>
    public bool UserHasRequiredScope(string requiredScope);

    /// <summary>
    /// Whether the current user's token has the configured sync adapter scope as one of its scopes. The
    /// scopes are split on whitespace and compared as whole values, with case. The scope bypasses Altinn
    /// Authorization only where a caller asks for it: the <c>syncAdapterBypass</c> argument of
    /// <see cref="AuthorizeInstanceRequest"/> and the <c>GetAuthorizedInstance</c> overloads, and code that checks this
    /// method itself.
    /// </summary>
    /// <returns>true if the current user has the sync adapter scope.</returns>
    public bool HasSyncAdapterScope();

    /// <summary>
    /// Whether the caller is the app that owns <paramref name="instance"/>: its token's org is the instance's org.
    /// The org writes the app's policy itself, so a check of a policy action protects nothing against it. Storage
    /// cannot yet tell an app token from other service owner tokens, so any token for the org qualifies.
    /// </summary>
    public bool IsCalledByApp(InstanceInternal instance);

    /// <summary>
    /// Sends in a request and get response with result of the request
    /// </summary>
    /// <param name="xacmlJsonRequest">The Xacml Json Request</param>
    /// <returns>The Xacml Json response contains the result of the request</returns>
    public Task<XacmlJsonResponse?> GetDecisionForRequest(XacmlJsonRequestRoot xacmlJsonRequest);
}
