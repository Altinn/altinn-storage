using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using Altinn.Authorization.ABAC.Xacml.JsonProfile;
using Altinn.Platform.Storage.Authorization.Scopes;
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
    /// Authorizes a given action on a storage instance, in <paramref name="task"/> or the instance's current task.
    /// The sync adapter scope bypasses nothing here. For an existing instance the decision is cached, and on the
    /// current task the answer is recorded in <see cref="InstanceInternal.CheckedActions"/>. An instance that is not
    /// created yet is asked about without its process, and the decision is not cached.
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
    /// decision is cached. A missing instance is refused without asking the PDP. The answer is recorded in
    /// <see cref="InstanceInternal.CheckedActions"/>.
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
    /// instance, so the caller must check that the instance exists itself. <see cref="GetAuthorizedInstance"/>
    /// and <see cref="GetAuthorizedInstanceForCurrentTask"/> do.
    /// </returns>
    public Task<ProblemDetails?> AuthorizeInstanceRequest(
        InstanceInternal? instance,
        string action,
        bool syncAdapterBypass = false,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Loads the instance identified by <paramref name="instanceGuid"/> and authorizes the current user to perform
    /// any one of <paramref name="actions"/> on it. In order:
    /// <list type="number">
    /// <item>The API scopes are checked against <paramref name="access"/> and the scopes the instance's app
    /// defines, see <see cref="IInstanceScopeAuthorizer"/>. A missing instance has an unknown app, so the built-in
    /// scopes are required. A missing scope is a 403 that lists the scopes that give access, decided without
    /// asking Altinn Authorization.</item>
    /// <item>A missing instance is a 404, decided without asking Altinn Authorization.</item>
    /// <item>Altinn Authorization is asked about all the actions in one request, on the instance's current
    /// task. One permitted action is enough, even when it gave no decision on another. The answer for each
    /// action is recorded in <see cref="InstanceInternal.CheckedActions"/>, so the endpoint can check them
    /// later without asking again.</item>
    /// </list>
    /// </summary>
    /// <param name="instanceGuid">The id of the instance.</param>
    /// <param name="actions">The actions, any one of which is enough, e.g. ["read"] or ["write", "unlock"].</param>
    /// <param name="access">The API scope level the endpoint requires, see <see cref="ScopeAccess"/>.</param>
    /// <param name="includeElements">Whether to load the instance's data elements.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <param name="syncAdapterBypass">
    /// Whether a caller with the sync adapter scope is authorized for all <paramref name="actions"/> without
    /// asking the PDP, as for <see cref="AuthorizeInstanceRequest"/>.
    /// </param>
    /// <returns>
    /// Exactly one of <c>Instance</c> and <c>Problem</c> is set. <c>Instance</c> is the loaded instance when
    /// the user is authorized and the instance exists. Otherwise <c>Problem</c> is the response to give, from
    /// the first step above that refuses: 403 for a missing scope, 404 when the instance does not exist, 403
    /// when the user is authorized for none of the actions, and 503 when none is permitted and Altinn
    /// Authorization gave no decision on one of them.
    /// </returns>
    /// <exception cref="ArgumentException"><paramref name="actions"/> is empty.</exception>
    public Task<(InstanceInternal? Instance, ProblemDetails? Problem)> GetAuthorizedInstance(
        Guid instanceGuid,
        IReadOnlyList<string> actions,
        ScopeAccess access,
        bool includeElements,
        CancellationToken cancellationToken,
        bool syncAdapterBypass = false
    );

    /// <summary>
    /// Loads and checks the instance as <see cref="GetAuthorizedInstance"/> does, but authorizes the current user
    /// for the instance's current task, as <see cref="AuthorizeCurrentTask"/> does, instead of a single action.
    /// </summary>
    /// <param name="instanceGuid">The id of the instance.</param>
    /// <param name="access">The API scope level the endpoint requires, see <see cref="ScopeAccess"/>.</param>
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
        Guid instanceGuid,
        ScopeAccess access,
        bool includeElements,
        CancellationToken cancellationToken,
        bool syncAdapterBypass = false
    );

    /// <summary>
    /// Checks the API scopes of the current request for an instance that an endpoint loaded itself with
    /// <see cref="Repository.IInstanceRepository.GetOne"/>, as the loaders do: the scopes first, also for a
    /// missing instance, whose app is unknown so the built-in scopes are required, and then 404 for a missing
    /// instance. Altinn Authorization is not asked; the endpoint applies its own rule afterwards.
    /// </summary>
    /// <param name="instance">The loaded instance, or null when it doesn't exist. When no problem is returned, it
    /// is not null. When a problem is returned, the caller must answer with it and not use the instance.</param>
    /// <param name="instanceGuid">The id of the instance, for the 404.</param>
    /// <param name="access">The API scope level the endpoint requires, see <see cref="ScopeAccess"/>.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>
    /// Null when the endpoint may go on. Otherwise 403 <c>insufficient_scope</c> for a missing scope, or 404
    /// <c>instance_not_found</c> for a missing instance.
    /// </returns>
    public Task<ProblemDetails?> AuthorizeScopes(
        [NotNull] InstanceInternal? instance,
        Guid instanceGuid,
        ScopeAccess access,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Authorizes the current user to work on the instance's current task: to lock the instance or a data
    /// element, or to update presentation texts or data values. The user needs one of the actions that allow
    /// process next for the task type, or "reject", since the flow type is not known before process next.
    /// An instance without a current task needs "write". The actions are asked about in one request, and the
    /// answers are recorded in <see cref="InstanceInternal.CheckedActions"/>. The app that owns the
    /// instance is authorized for all of them without asking the PDP: it acts on behalf of a user it has
    /// already authorized.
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
    /// Authorizes the current user to move the process to <paramref name="nextProcessState"/>. Its flow type
    /// decides what the user needs:
    /// <list type="bullet">
    /// <item>none or "CompleteCurrentMoveToNext": one of the actions that allow process next for the current
    /// task's type, on the current task;</item>
    /// <item>"AbandonCurrentMoveToNext": "reject" on the current task;</item>
    /// <item>any other: one of the actions that allow process next for the next task's type, on the next
    /// task.</item>
    /// </list>
    /// The actions are asked about in one request, and the decision is cached. The answers on the current task
    /// are recorded in <see cref="InstanceInternal.CheckedActions"/>; those on the next task are not. The app that
    /// owns the instance is authorized without asking the PDP. An instance without a current task (an ended or
    /// not-started process) admits only that app.
    /// </summary>
    /// <param name="instance">The instance.</param>
    /// <param name="nextProcessState">The incoming process state.</param>
    /// <returns>Null when authorized, otherwise 403, or 503 when Altinn Authorization gave no decision.</returns>
    public Task<ProblemDetails?> AuthorizeProcessNext(
        InstanceInternal instance,
        ProcessState nextProcessState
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
    /// <see cref="AuthorizeInstanceRequest"/>, <see cref="GetAuthorizedInstance"/> and
    /// <see cref="GetAuthorizedInstanceForCurrentTask"/>, and code that checks this method itself.
    /// </summary>
    /// <returns>true if the current user has the sync adapter scope.</returns>
    public bool HasSyncAdapterScope();

    /// <summary>
    /// Loads the instance identified by <paramref name="instanceGuid"/> as <see cref="GetAuthorizedInstance"/> does,
    /// and authorizes the current user to read or write the data element <paramref name="dataElementId"/>. The
    /// user needs both "read" or "write" on the instance and the action the element's data type requires for it
    /// (<see cref="DataType.ActionRequiredToRead"/> or <see cref="DataType.ActionRequiredToWrite"/>), asked about
    /// in one request on the current task. The app that owns the instance is authorized for the data type's action
    /// without asking (<see cref="IsCalledByApp"/>). When the data element, the app or the data type is not
    /// found, only the instance action is checked, and the caller reports what is missing.
    /// </summary>
    /// <param name="instanceGuid">The id of the instance.</param>
    /// <param name="dataElementId">The id of the data element.</param>
    /// <param name="access">Whether the endpoint reads or writes the data element (<see cref="ScopeAccess.Read"/> or
    /// <see cref="ScopeAccess.Write"/>), and so which of the data type's actions it needs. It is also the API scope
    /// level the endpoint requires.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <param name="syncAdapterBypass">
    /// Whether a caller with the sync adapter scope is authorized for the instance action without asking. The data
    /// type's action is still asked about.
    /// </param>
    /// <returns>
    /// Exactly one of <c>Instance</c> and <c>Problem</c> is set, as for <see cref="GetAuthorizedInstance"/>. Both
    /// actions must be permitted: a refused one is a 403, and otherwise an action Altinn Authorization gave no
    /// decision on is a 503.
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="access"/> is <see cref="ScopeAccess.Excluded"/>.</exception>
    public Task<(
        InstanceInternal? Instance,
        ProblemDetails? Problem
    )> GetAuthorizedInstanceForDataElement(
        Guid instanceGuid,
        Guid dataElementId,
        ScopeAccess access,
        CancellationToken cancellationToken,
        bool syncAdapterBypass = false
    );

    /// <summary>
    /// Loads the instance identified by <paramref name="instanceGuid"/> as <see cref="GetAuthorizedInstance"/> does,
    /// and authorizes the current user to create a data element of the data type <paramref name="dataTypeId"/>:
    /// "write" on the instance and the data type's <see cref="DataType.ActionRequiredToWrite"/>, asked about in one
    /// request as <see cref="GetAuthorizedInstanceForDataElement"/> does for writing an existing element. The app
    /// that owns the instance is authorized for the data type's action without asking. When the app or the data
    /// type is not found, only "write" is checked, and the caller reports what is missing. The API scope level is
    /// always <see cref="ScopeAccess.Write"/>.
    /// </summary>
    /// <param name="instanceGuid">The id of the instance.</param>
    /// <param name="dataTypeId">The id of the data type of the new data element.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <param name="syncAdapterBypass">
    /// Whether a caller with the sync adapter scope is authorized for "write" without asking. The data type's
    /// action is still asked about.
    /// </param>
    /// <returns>
    /// Exactly one of <c>Instance</c> and <c>Problem</c> is set, as for
    /// <see cref="GetAuthorizedInstanceForDataElement"/>.
    /// </returns>
    public Task<(
        InstanceInternal? Instance,
        ProblemDetails? Problem
    )> GetAuthorizedInstanceForNewData(
        Guid instanceGuid,
        string dataTypeId,
        CancellationToken cancellationToken,
        bool syncAdapterBypass = false
    );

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
