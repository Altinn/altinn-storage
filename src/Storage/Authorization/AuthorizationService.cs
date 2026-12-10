using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Altinn.Authorization.ABAC.Xacml.JsonProfile;
using Altinn.Common.PEP.Configuration;
using Altinn.Common.PEP.Constants;
using Altinn.Common.PEP.Helpers;
using Altinn.Common.PEP.Interfaces;
using Altinn.Platform.Storage.Authorization.Scopes;
using Altinn.Platform.Storage.Configuration;
using Altinn.Platform.Storage.Helpers;
using Altinn.Platform.Storage.Interface.Models;
using Altinn.Platform.Storage.Models;
using Altinn.Platform.Storage.Repository;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Altinn.Platform.Storage.Authorization;

/// <summary>
/// Implementation of the Storage Authorization service
/// </summary>
/// <remarks>
/// Initializes a new instance of the <see cref="AuthorizationService"/> class.
/// </remarks>
/// <param name="pdp">Policy decision point</param>
/// <param name="claimsPrincipalProvider">A service providing access to the current <see cref="ClaimsPrincipal"/>.</param>
/// <param name="logger">The logger</param>
/// <param name="settings">General configuration settings</param>
/// <param name="memoryCache">The memory cache</param>
/// <param name="pepSettings">The settings for pep</param>
/// <param name="instanceRepository">Repository used to load the instance an authorization decision concerns.</param>
/// <param name="scopeAuthorizer">Checks the API scopes before Altinn Authorization is asked.</param>
/// <param name="dataRepository">Repository used to find the data type of a data element.</param>
/// <param name="applicationRepository">Repository used to find a data type's required actions.</param>
public class AuthorizationService(
    IPDP pdp,
    IClaimsPrincipalProvider claimsPrincipalProvider,
    ILogger<AuthorizationService> logger,
    IOptions<GeneralSettings> settings,
    IMemoryCache memoryCache,
    IOptions<PepSettings> pepSettings,
    IInstanceRepository instanceRepository,
    IInstanceScopeAuthorizer scopeAuthorizer,
    IDataRepository dataRepository,
    IApplicationRepository applicationRepository
) : IAuthorization
{
    private readonly IDataRepository _dataRepository = dataRepository;
    private readonly IApplicationRepository _applicationRepository = applicationRepository;
    private readonly IInstanceScopeAuthorizer _scopeAuthorizer = scopeAuthorizer;
    private readonly IPDP _pdp = pdp;
    private readonly IInstanceRepository _instanceRepository = instanceRepository;
    private readonly IClaimsPrincipalProvider _claimsPrincipalProvider = claimsPrincipalProvider;
    private readonly ILogger<AuthorizationService> _logger = logger;
    private readonly GeneralSettings _settings = settings.Value;
    private readonly IMemoryCache _memoryCache = memoryCache;
    private readonly PepSettings _pepSettings = pepSettings.Value;

    private const string XacmlResourceTaskId = "urn:altinn:task";
    private const string XacmlResourceEndId = "urn:altinn:end-event";
    private const string XacmlResourceActionId = "urn:oasis:names:tc:xacml:1.0:action:action-id";
    private const string DefaultIssuer = "Altinn";
    private const string DefaultType = "string";
    private const string SubjectId = "s";
    private const string ActionId = "a";
    private const string ResourceId = "r";

    /// <inheritdoc />
    public async Task<(
        List<MessageBoxInstance>? Instances,
        ProblemDetails? Problem
    )> AuthorizeMessageBoxInstances(
        List<InstanceInternal> instances,
        bool keyAccessMode,
        bool unavailableWhenUndecided = false
    )
    {
        if (instances.Count == 0)
        {
            return ([], null);
        }

        SortedList<Guid, MessageBoxInstance> authorizedInstanceList = [];
        List<string> actionTypes = [AuthorizationActions.Read];
        if (_settings.AuthorizeA2ListInstancesWrite || keyAccessMode)
        {
            actionTypes.Add(AuthorizationActions.Write);
        }

        if (_settings.AuthorizeA2ListInstancesDelete || keyAccessMode)
        {
            actionTypes.Add(AuthorizationActions.Delete);
        }

        if (keyAccessMode)
        {
            actionTypes.Add(AuthorizationActions.Instantiate);
        }

        if (
            (_settings.AuthorizeA2ListInstancesSign || keyAccessMode)
            && instances.Exists(i =>
                "Signing".Equals(
                    i.Process?.CurrentTask?.AltinnTaskType?.ToString(),
                    StringComparison.InvariantCultureIgnoreCase
                )
            )
        )
        {
            actionTypes.Add(AuthorizationActions.Sign);
        }

        ClaimsPrincipal user = _claimsPrincipalProvider.GetUser();
        XacmlJsonRequestRoot xacmlJsonRequest = CreateMultiDecisionRequest(
            user,
            instances,
            actionTypes
        );

        XacmlJsonResponse? response = await AskPdp(xacmlJsonRequest);
        if (response?.Response is not { Count: > 0 })
        {
            LogNoDecision(nameof(AuthorizeMessageBoxInstances), xacmlJsonRequest);
            return (null, AuthorizationProblems.AuthorizationUnavailable());
        }

        // An instance is listed when any of its actions is permitted. An instance that Altinn
        // Authorization could not decide on is left out, as a refused one is: it may stay undecided, for
        // example when its app has no policy, and must not make the whole list fail.
        int undecidedResults = 0;
        HashSet<Guid?> undecidedInstances = [];
        foreach (XacmlJsonResult result in response.Response)
        {
            if (!AuthorizationProblems.IsDecided(result))
            {
                undecidedResults++;
                undecidedInstances.Add(GetInstanceAndAction(result).InstanceGuid);
                continue;
            }

            (Guid? instanceGuid, string? actiontype) = GetInstanceAndAction(result);
            if (instanceGuid is null || !DecisionHelper.ValidateDecisionResult(result, user))
            {
                continue;
            }

            InstanceInternal authorizedInstance = instances.First(i => i.Id == instanceGuid);

            if (
                !authorizedInstanceList.TryGetValue(
                    authorizedInstance.Id,
                    out MessageBoxInstance? authorizedMessageBoxInstance
                )
            )
            {
                authorizedMessageBoxInstance = InstanceHelper.ConvertToMessageBoxInstance(
                    authorizedInstance
                );
                authorizedInstanceList[authorizedInstance.Id] = authorizedMessageBoxInstance;
            }

            switch (actiontype)
            {
                case AuthorizationActions.Write:
                    authorizedMessageBoxInstance.AuthorizedForWrite = true;
                    break;
                case AuthorizationActions.Delete:
                    authorizedMessageBoxInstance.AllowDelete = true;
                    break;
                case AuthorizationActions.Instantiate:
                    authorizedMessageBoxInstance.AllowNewCopy = true;
                    break;
                case AuthorizationActions.Sign:
                    authorizedMessageBoxInstance.AuthorizedForSign = true;
                    break;
                case AuthorizationActions.Read:
                    break;
            }
        }

        // A result that names no instance may be about any of them.
        if (
            unavailableWhenUndecided
            && instances.Exists(i =>
                !authorizedInstanceList.ContainsKey(i.Id)
                && (undecidedInstances.Contains(null) || undecidedInstances.Contains(i.Id))
            )
        )
        {
            LogNoDecision(nameof(AuthorizeMessageBoxInstances), xacmlJsonRequest);
            return (null, AuthorizationProblems.AuthorizationUnavailable());
        }

        LogUndecidedResults(
            nameof(AuthorizeMessageBoxInstances),
            undecidedResults,
            xacmlJsonRequest
        );

        return (authorizedInstanceList.Values.ToList(), null);
    }

    /// <summary>
    /// The instance and the action that a result of a multi-decision request is about, from the
    /// attributes the PDP returns with it.
    /// </summary>
    private static (Guid? InstanceGuid, string? Action) GetInstanceAndAction(XacmlJsonResult result)
    {
        string? instanceId = null;
        string? action = null;
        foreach (
            XacmlJsonAttribute attribute in result.Category?.SelectMany(c => c.Attribute ?? [])
                ?? []
        )
        {
            if (attribute.AttributeId == XacmlResourceActionId)
            {
                action = attribute.Value;
            }
            else if (attribute.AttributeId == AltinnXacmlUrns.InstanceId)
            {
                instanceId = attribute.Value;
            }
        }

        string[]? parts = instanceId?.Split('/');
        return (
            parts is [_, var guid] && Guid.TryParse(guid, out Guid instanceGuid)
                ? instanceGuid
                : null,
            action
        );
    }

    /// <inheritdoc />
    public async Task<ProblemDetails?> AuthorizeInstanceAction(
        InstanceInternal instance,
        string action,
        string? task = null
    )
    {
        if (instance.Id != Guid.Empty)
        {
            return await AskActions(
                instance,
                [action],
                requireAll: true,
                task,
                CancellationToken.None
            );
        }

        ClaimsPrincipal user = _claimsPrincipalProvider.GetUser();
        XacmlJsonRequestRoot request = DecisionHelper.CreateDecisionRequest(
            instance.Org,
            instance.AppId.Split('/')[1],
            user,
            action,
            int.Parse(instance.InstanceOwner.PartyId),
            null
        );
        XacmlJsonResponse? response = await AskPdp(request);
        return ToProblem(response, user, nameof(AuthorizeInstanceAction), request);
    }

    /// <inheritdoc />
    public async Task<(InstanceInternal? Instance, ProblemDetails? Problem)> GetAuthorizedInstance(
        Guid instanceGuid,
        IReadOnlyList<string> actions,
        ScopeAccess access,
        bool includeElements,
        CancellationToken cancellationToken,
        bool syncAdapterBypass = false
    )
    {
        if (actions.Count == 0)
        {
            throw new ArgumentException("At least one action is required.", nameof(actions));
        }

        (InstanceInternal? instance, ProblemDetails? problem) = await LoadInstance(
            instanceGuid,
            access,
            includeElements,
            cancellationToken
        );
        problem ??= await AuthorizeAnyInstanceAction(
            instance,
            actions,
            syncAdapterBypass,
            cancellationToken
        );
        return problem is null ? (instance, null) : (null, problem);
    }

    /// <summary>
    /// Loads the instance for the loaders and checks the API scopes, see <see cref="AuthorizeScopes"/>.
    /// </summary>
    private async Task<(InstanceInternal? Instance, ProblemDetails? Problem)> LoadInstance(
        Guid instanceGuid,
        ScopeAccess access,
        bool includeElements,
        CancellationToken cancellationToken
    )
    {
        InstanceInternal? instance = await _instanceRepository.GetOne(
            instanceGuid,
            includeElements,
            cancellationToken
        );
        return
            await AuthorizeScopes(instance, instanceGuid, access, cancellationToken) is { } problem
            ? (null, problem)
            : (instance, null);
    }

    /// <inheritdoc />
    public async Task<ProblemDetails?> AuthorizeScopes(
        [NotNull] InstanceInternal? instance,
        Guid instanceGuid,
        ScopeAccess access,
        CancellationToken cancellationToken
    )
    {
        // [NotNull] tells callers that the instance exists when no problem is returned. With a problem, the
        // caller answers with it and doesn't use the instance, so returning one for a null instance is fine.
#pragma warning disable CS8777
        if (
            await _scopeAuthorizer.AuthorizeInstance(instance, access, cancellationToken) is
            { } scopeProblem
        )
        {
            return scopeProblem;
        }

        // Altinn Authorization looks a missing instance up in Storage and cannot decide, so it is not asked.
        return instance is null ? AuthorizationProblems.NotFound(instanceGuid) : null;
#pragma warning restore CS8777
    }

    /// <inheritdoc />
    public async Task<(
        InstanceInternal? Instance,
        ProblemDetails? Problem
    )> GetAuthorizedInstanceForCurrentTask(
        Guid instanceGuid,
        ScopeAccess access,
        bool includeElements,
        CancellationToken cancellationToken,
        bool syncAdapterBypass = false
    )
    {
        (InstanceInternal? instance, ProblemDetails? problem) = await LoadInstance(
            instanceGuid,
            access,
            includeElements,
            cancellationToken
        );
        if (instance is null)
        {
            return (null, problem);
        }

        problem = await AuthorizeCurrentTask(instance, syncAdapterBypass);
        return problem is null ? (instance, null) : (null, problem);
    }

    /// <inheritdoc />
    public async Task<ProblemDetails?> AuthorizeCurrentTask(
        InstanceInternal instance,
        bool syncAdapterBypass = false
    )
    {
        string? taskId = instance.Process?.CurrentTask?.ElementId;
        List<string> actions = instance.Process?.CurrentTask is null
            ? [AuthorizationActions.Write]
            : GetActionsThatAllowProcessNextForTaskType(
                instance.Process.CurrentTask.AltinnTaskType
            );

        // The flow type is not known before process next, so "reject" for an abandon flow is allowed too.
        actions.Add(AuthorizationActions.Reject);

        if ((syncAdapterBypass && HasSyncAdapterScope()) || IsCalledByApp(instance))
        {
            RecordChecked(instance, actions, permitted: actions);
            return null;
        }

        return await AuthorizeAnyTaskAction(instance, actions, taskId);
    }

    /// <inheritdoc />
    public async Task<ProblemDetails?> AuthorizeProcessNext(
        InstanceInternal instance,
        ProcessState nextProcessState
    )
    {
        ArgumentNullException.ThrowIfNull(nextProcessState);

        if (instance.Process?.CurrentTask is null)
        {
            return IsCalledByApp(instance) ? null : AuthorizationProblems.Forbidden();
        }

        string taskId = instance.Process.CurrentTask.ElementId;
        List<string> actions;
        if (nextProcessState.CurrentTask?.FlowType == "AbandonCurrentMoveToNext")
        {
            actions = [AuthorizationActions.Reject];
        }
        else if (
            nextProcessState.CurrentTask?.FlowType is not null
            && nextProcessState.CurrentTask.FlowType != "CompleteCurrentMoveToNext"
        )
        {
            actions = GetActionsThatAllowProcessNextForTaskType(
                nextProcessState.CurrentTask.AltinnTaskType
            );
            taskId = nextProcessState.CurrentTask.ElementId;
        }
        else
        {
            actions = GetActionsThatAllowProcessNextForTaskType(
                instance.Process.CurrentTask.AltinnTaskType
            );
        }

        if (IsCalledByApp(instance))
        {
            if (IsCurrentTask(instance, taskId))
            {
                RecordChecked(instance, actions, permitted: actions);
            }

            return null;
        }

        if (actions.Count == 0)
        {
            return AuthorizationProblems.Forbidden();
        }

        return await AuthorizeAnyTaskAction(instance, actions, taskId);
    }

    /// <summary>
    /// The actions that let a user complete a task of the given Altinn task type with process next.
    /// </summary>
    /// <param name="taskType">The Altinn task type, e.g. "data" or "signing".</param>
    /// <returns>The actions, any one of which is enough.</returns>
    public static List<string> GetActionsThatAllowProcessNextForTaskType(string? taskType)
    {
        return taskType switch
        {
            null => [],
            "data" or "feedback" or "pdf" or "eFormidling" or "fiksArkiv" or "subformPdf" =>
            [
                AuthorizationActions.Write,
            ],
            "payment" => ["pay", AuthorizationActions.Write],
            "confirmation" => ["confirm"],
            "signing" => [AuthorizationActions.Sign, AuthorizationActions.Write],
            _ => [taskType],
        };
    }

    /// <summary>
    /// Asks about all the actions on the task in one request. See <see cref="AskActions"/>.
    /// </summary>
    private Task<ProblemDetails?> AuthorizeAnyTaskAction(
        InstanceInternal instance,
        List<string> actions,
        string? taskId
    ) => AskActions(instance, actions, requireAll: false, taskId, CancellationToken.None);

    /// <inheritdoc />
    public async Task<(
        InstanceInternal? Instance,
        ProblemDetails? Problem
    )> GetAuthorizedInstanceForDataElement(
        Guid instanceGuid,
        Guid dataElementId,
        ScopeAccess access,
        CancellationToken cancellationToken,
        bool syncAdapterBypass = false
    )
    {
        if (access is not (ScopeAccess.Read or ScopeAccess.Write))
        {
            throw new ArgumentOutOfRangeException(
                nameof(access),
                access,
                "A data element is read or written."
            );
        }

        (InstanceInternal? instance, ProblemDetails? problem) = await LoadInstance(
            instanceGuid,
            access,
            includeElements: false,
            cancellationToken
        );
        if (instance is null)
        {
            return (null, problem);
        }

        DataElementInternal? dataElement = await _dataRepository.Read(
            instanceGuid,
            dataElementId,
            cancellationToken
        );
        return await AuthorizeDataAccess(
            instance,
            dataElement?.DataType,
            access,
            syncAdapterBypass,
            cancellationToken
        );
    }

    /// <inheritdoc />
    public async Task<(
        InstanceInternal? Instance,
        ProblemDetails? Problem
    )> GetAuthorizedInstanceForNewData(
        Guid instanceGuid,
        string dataTypeId,
        CancellationToken cancellationToken,
        bool syncAdapterBypass = false
    )
    {
        (InstanceInternal? instance, ProblemDetails? problem) = await LoadInstance(
            instanceGuid,
            ScopeAccess.Write,
            includeElements: false,
            cancellationToken
        );
        if (instance is null)
        {
            return (null, problem);
        }

        return await AuthorizeDataAccess(
            instance,
            dataTypeId,
            ScopeAccess.Write,
            syncAdapterBypass,
            cancellationToken
        );
    }

    /// <summary>
    /// Authorizes the instance action of <paramref name="access"/> and the action the data type requires for
    /// it, in one request. Without the data type, such as for a missing data element or an undeclared data type,
    /// only the instance action is asked about, and the caller reports what is missing.
    /// </summary>
    private async Task<(InstanceInternal? Instance, ProblemDetails? Problem)> AuthorizeDataAccess(
        InstanceInternal instance,
        string? dataTypeId,
        ScopeAccess access,
        bool syncAdapterBypass,
        CancellationToken cancellationToken
    )
    {
        DataType? dataType = null;
        if (dataTypeId is not null)
        {
            Application? application = await _applicationRepository.FindOne(
                instance.AppId,
                instance.Org,
                cancellationToken
            );
            dataType = application?.DataTypes?.FirstOrDefault(type => type.Id == dataTypeId);
        }

        (string instanceAction, string? dataTypeAction) =
            access == ScopeAccess.Read
                ? (AuthorizationActions.Read, dataType?.ActionRequiredToRead)
                : (AuthorizationActions.Write, dataType?.ActionRequiredToWrite);

        List<string> actions = [];
        if (syncAdapterBypass && HasSyncAdapterScope())
        {
            RecordChecked(instance, [instanceAction], [instanceAction]);
        }
        else
        {
            actions.Add(instanceAction);
        }

        if (!string.IsNullOrWhiteSpace(dataTypeAction))
        {
            if (IsCalledByApp(instance))
            {
                RecordChecked(instance, [dataTypeAction], [dataTypeAction]);
            }
            else
            {
                actions.Add(dataTypeAction);
            }
        }

        ProblemDetails? problem =
            actions.Count == 0
                ? null
                : await AskActions(instance, actions, requireAll: true, null, cancellationToken);
        return problem is null ? (instance, null) : (null, problem);
    }

    /// <inheritdoc />
    public bool IsCalledByApp(InstanceInternal instance) =>
        _claimsPrincipalProvider.GetUser().GetOrg() is { } org && org == instance.Org;

    /// <inheritdoc />
    public Task<ProblemDetails?> AuthorizeInstanceRequest(
        InstanceInternal? instance,
        string action,
        bool syncAdapterBypass = false,
        CancellationToken cancellationToken = default
    ) => AuthorizeAnyInstanceAction(instance, [action], syncAdapterBypass, cancellationToken);

    /// <summary>
    /// Authorizes any one of <paramref name="actions"/> on the instance's current task, see
    /// <see cref="AskActions"/>. With <paramref name="syncAdapterBypass"/>, the sync adapter is authorized for
    /// all of them without asking, also for a missing instance.
    /// </summary>
    private async Task<ProblemDetails?> AuthorizeAnyInstanceAction(
        InstanceInternal? instance,
        IReadOnlyList<string> actions,
        bool syncAdapterBypass,
        CancellationToken cancellationToken
    )
    {
        if (syncAdapterBypass && HasSyncAdapterScope())
        {
            if (instance is not null)
            {
                RecordChecked(instance, actions, permitted: actions);
            }

            return null;
        }

        // Altinn Authorization looks a missing instance up in Storage and answers Indeterminate, so it
        // is not asked. Every caller gets the same answer whether or not the instance exists.
        if (instance is null)
        {
            return AuthorizationProblems.Forbidden();
        }

        return await AskActions(instance, actions, requireAll: false, null, cancellationToken);
    }

    /// <summary>
    /// Asks Altinn Authorization, in one request, which of <paramref name="actions"/> the caller may perform on
    /// <paramref name="instance"/> in <paramref name="taskId"/>, or the instance's current task when it is
    /// null. The decision is cached. On the current task, the answers are recorded in
    /// <see cref="InstanceInternal.CheckedActions"/>. A single action is a plain request; several are a
    /// multi request (<see cref="CreateMultiDecisionRequest"/>) whose results name their action.
    /// </summary>
    /// <param name="instance">The instance.</param>
    /// <param name="actions">The actions to ask about. There must be at least one.</param>
    /// <param name="requireAll">Whether every action must be permitted, or any one of them is enough.</param>
    /// <param name="taskId">The task to ask about, or null for the instance's current task.</param>
    /// <param name="cancellationToken">Cancels the request to Altinn Authorization.</param>
    /// <returns>
    /// Null when the caller is authorized. Otherwise 403 when an answer that refuses access can't change on a
    /// retry: with <paramref name="requireAll"/>, one action is denied; without it, every action is denied.
    /// 503 when Altinn Authorization gave no decision on an action that could still have authorized the caller.
    /// </returns>
    private async Task<ProblemDetails?> AskActions(
        InstanceInternal instance,
        IReadOnlyList<string> actions,
        bool requireAll,
        string? taskId,
        CancellationToken cancellationToken
    )
    {
        string[] distinct = [.. actions.Distinct(StringComparer.Ordinal)];
        if (distinct.Length == 0)
        {
            throw new ArgumentException("At least one action is required.", nameof(actions));
        }

        ClaimsPrincipal user = _claimsPrincipalProvider.GetUser();
        XacmlJsonRequestRoot request;
        if (distinct.Length == 1)
        {
            request = DecisionHelper.CreateDecisionRequest(null, null, user, distinct[0]);
            SetResourceFromInstance(request, instance);
        }
        else
        {
            request = CreateMultiDecisionRequest(user, [instance], [.. distinct]);
        }

        if (taskId is not null)
        {
            SetTask(request, taskId);
        }

        XacmlJsonResponse? response = await GetDecisionForRequestWithCache(
            request,
            cancellationToken
        );

        HashSet<string> permitted = new(StringComparer.Ordinal);
        List<XacmlJsonResult> results = response?.Response ?? [];

        // A plain request has one result. Several can't be told apart, so they authorize nothing.
        bool denied = distinct.Length == 1 && results.Count > 1;
        foreach (XacmlJsonResult result in denied ? [] : results)
        {
            if (!AuthorizationProblems.IsDecided(result))
            {
                continue;
            }

            if (!DecisionHelper.ValidateDecisionResult(result, user))
            {
                denied = true;
                continue;
            }

            permitted.UnionWith(
                distinct.Length == 1
                    ? distinct
                    : GetAttributeValues(result.Category, XacmlResourceActionId)
                        .Where(distinct.Contains)
            );
        }

        if (IsCurrentTask(instance, taskId))
        {
            RecordChecked(instance, distinct, [.. permitted]);
        }

        if (requireAll ? permitted.Count == distinct.Length : permitted.Count > 0)
        {
            return null;
        }

        // A denial can't change on a retry. For any one action to be enough, every one must have been denied.
        if (requireAll ? denied : AuthorizationProblems.HasDecision(response))
        {
            return AuthorizationProblems.Forbidden();
        }

        LogNoDecision(nameof(AskActions), request);
        return AuthorizationProblems.AuthorizationUnavailable();
    }

    /// <summary>
    /// Whether <paramref name="taskId"/> is the instance's current task. Null means the current task.
    /// </summary>
    private static bool IsCurrentTask(InstanceInternal instance, string? taskId) =>
        taskId is null || taskId == instance.Process?.CurrentTask?.ElementId;

    /// <summary>
    /// Records in <see cref="InstanceInternal.CheckedActions"/> that <paramref name="actions"/> were checked,
    /// and that those in <paramref name="permitted"/> are authorized.
    /// </summary>
    private static void RecordChecked(
        InstanceInternal instance,
        IReadOnlyList<string> actions,
        IReadOnlyList<string> permitted
    )
    {
        foreach (string action in actions)
        {
            instance.CheckedActions[action] = permitted.Contains(action);
        }
    }

    /// <summary>
    /// Makes every resource in <paramref name="request"/> name <paramref name="taskId"/> as its task, instead
    /// of the instance's current task or end event.
    /// </summary>
    private static void SetTask(XacmlJsonRequestRoot request, string taskId)
    {
        foreach (XacmlJsonCategory resource in request.Request.Resource)
        {
            resource.Attribute.RemoveAll(attribute =>
                attribute.AttributeId is XacmlResourceTaskId or XacmlResourceEndId
            );
            resource.Attribute.Insert(
                0,
                DecisionHelper.CreateXacmlJsonAttribute(
                    XacmlResourceTaskId,
                    taskId,
                    DefaultType,
                    DefaultIssuer
                )
            );
        }
    }

    /// <summary>
    /// Turns a single PDP decision into the problem to answer with: null when the user is authorized,
    /// 503 when Altinn Authorization gave no decision, and 403 otherwise.
    /// </summary>
    private ProblemDetails? ToProblem(
        XacmlJsonResponse? response,
        ClaimsPrincipal user,
        string operation,
        XacmlJsonRequestRoot request
    )
    {
        if (!AuthorizationProblems.HasDecision(response))
        {
            LogNoDecision(operation, request);
            return AuthorizationProblems.AuthorizationUnavailable();
        }

        return DecisionHelper.ValidatePdpDecision(response.Response, user)
            ? null
            : AuthorizationProblems.Forbidden();
    }

    /// <summary>
    /// Logs that Altinn Authorization gave no decision. The subject is left out, because it holds the
    /// caller's identifiers.
    /// </summary>
    private void LogNoDecision(string operation, XacmlJsonRequestRoot request) =>
        _logger.LogWarning(
            "// Authorization Helper // {Operation} got no decision from Altinn Authorization for actions {Actions} on {ResourceCount} resources of apps {Apps}.",
            operation,
            string.Join(',', GetAttributeValues(request.Request.Action, XacmlResourceActionId)),
            request.Request.Resource?.Count ?? 0,
            GetApps(request)
        );

    /// <summary>
    /// Logs that a list left out instances because Altinn Authorization gave no decision on some of
    /// their actions. The subject is left out, because it holds the caller's identifiers.
    /// </summary>
    private void LogUndecidedResults(
        string operation,
        int undecidedResults,
        XacmlJsonRequestRoot request
    )
    {
        if (undecidedResults == 0)
        {
            return;
        }

        _logger.LogWarning(
            "// Authorization Helper // {Operation} got no decision on {UndecidedResults} of the results for actions {Actions} on {ResourceCount} resources of apps {Apps}, and left those out.",
            operation,
            undecidedResults,
            string.Join(',', GetAttributeValues(request.Request.Action, XacmlResourceActionId)),
            request.Request.Resource?.Count ?? 0,
            GetApps(request)
        );
    }

    private static string GetApps(XacmlJsonRequestRoot request) =>
        string.Join(
            ',',
            GetAttributeValues(request.Request.Resource, AltinnXacmlUrns.OrgId)
                .Zip(
                    GetAttributeValues(request.Request.Resource, AltinnXacmlUrns.AppId),
                    (org, app) => $"{org}/{app}"
                )
                .Distinct()
        );

    private static IEnumerable<string> GetAttributeValues(
        List<XacmlJsonCategory> categories,
        string attributeId
    ) =>
        (categories ?? [])
            .SelectMany(category => category.Attribute ?? [])
            .Where(attribute => attribute.AttributeId == attributeId)
            .Select(attribute => attribute.Value);

    /// <summary>
    /// Asks Altinn Authorization for a decision. A request that times out gives no decision, like an
    /// unanswered one, so that the caller can retry. Cancellation by the caller is passed on.
    /// </summary>
    private async Task<XacmlJsonResponse?> AskPdp(
        XacmlJsonRequestRoot request,
        CancellationToken cancellationToken = default
    )
    {
        try
        {
            return await _pdp.GetDecisionForRequest(request, cancellationToken);
        }
        catch (TaskCanceledException e)
            when (e.InnerException is TimeoutException && !cancellationToken.IsCancellationRequested
            )
        {
            _logger.LogWarning(
                e,
                "// Authorization Helper // The request to Altinn Authorization timed out."
            );
            return null;
        }
    }

    /// <inheritdoc />
    public async Task<(
        List<InstanceInternal>? Instances,
        ProblemDetails? Problem
    )> AuthorizeInstances(List<InstanceInternal> instances)
    {
        if (instances.Count == 0)
        {
            return ([], null);
        }

        List<InstanceInternal> authorizedInstanceList = [];
        List<string> actionTypes = new() { AuthorizationActions.Read };

        ClaimsPrincipal user = _claimsPrincipalProvider.GetUser();
        XacmlJsonRequestRoot xacmlJsonRequest = CreateMultiDecisionRequest(
            user,
            instances,
            actionTypes
        );
        XacmlJsonResponse? response = await AskPdp(xacmlJsonRequest);
        if (response?.Response is not { Count: > 0 })
        {
            LogNoDecision(nameof(AuthorizeInstances), xacmlJsonRequest);
            return (null, AuthorizationProblems.AuthorizationUnavailable());
        }

        // An instance that Altinn Authorization could not decide on is left out, as a refused one is.
        LogUndecidedResults(
            nameof(AuthorizeInstances),
            response.Response.Count(result => !AuthorizationProblems.IsDecided(result)),
            xacmlJsonRequest
        );
        foreach (
            XacmlJsonResult result in response.Response.Where(result =>
                AuthorizationProblems.IsDecided(result)
                && DecisionHelper.ValidateDecisionResult(result, user)
            )
        )
        {
            string instanceId = string.Empty;

            // Loop through all attributes in Category from the response
            foreach (var attributes in result.Category.Select(category => category.Attribute))
            {
                foreach (
                    var attribute in attributes.Where(a =>
                        a.AttributeId.Equals(AltinnXacmlUrns.InstanceId)
                    )
                )
                {
                    instanceId = attribute.Value;
                }
            }

            Guid instanceGuid = Guid.Parse(instanceId.Split('/')[1]);
            if (instances.Find(i => i.Id == instanceGuid) is { } instance)
            {
                authorizedInstanceList.Add(instance);
            }
        }

        return (authorizedInstanceList, null);
    }

    /// <inheritdoc />
    public bool UserHasRequiredScope(List<string> requiredScope)
    {
        var contextScope = GetContextScope();

        if (!string.IsNullOrWhiteSpace(contextScope))
        {
            // A null or empty required scope must never match: null would throw in Contains and
            // empty would match any scope, silently granting access on a misconfiguration.
            return requiredScope.Exists(scope =>
                !string.IsNullOrEmpty(scope)
                && contextScope.Contains(scope, StringComparison.InvariantCultureIgnoreCase)
            );
        }

        return false;
    }

    /// <inheritdoc />
    public bool UserHasRequiredScope(string requiredScope)
    {
        // A null or empty required scope must never match: null would throw in Contains and
        // empty would match any scope, silently granting access on a misconfiguration.
        if (string.IsNullOrEmpty(requiredScope))
        {
            return false;
        }

        var contextScope = GetContextScope();

        if (!string.IsNullOrWhiteSpace(contextScope))
        {
            return contextScope.Contains(
                requiredScope,
                StringComparison.InvariantCultureIgnoreCase
            );
        }

        return false;
    }

    /// <inheritdoc />
    public async Task<XacmlJsonResponse?> GetDecisionForRequest(
        XacmlJsonRequestRoot xacmlJsonRequest
    )
    {
        return await AskPdp(xacmlJsonRequest);
    }

    /// <summary>
    /// Gets the decision from the cache when present, otherwise asks the PDP and caches a non-null response.
    /// </summary>
    private async Task<XacmlJsonResponse?> GetDecisionForRequestWithCache(
        XacmlJsonRequestRoot request,
        CancellationToken cancellationToken
    )
    {
        string cacheKey = GetCacheKeyForDecisionRequest(request);

        if (!_memoryCache.TryGetValue(cacheKey, out XacmlJsonResponse? response))
        {
            // Key not in cache, so get decision from PDP.
            response = await AskPdp(request, cancellationToken);

            // Set the cache options
            MemoryCacheEntryOptions cacheEntryOptions = new MemoryCacheEntryOptions()
                .SetPriority(CacheItemPriority.High)
                .SetAbsoluteExpiration(new TimeSpan(0, _pepSettings.PdpDecisionCachingTimeout, 0));
            if (AuthorizationProblems.HasDecision(response))
            {
                _memoryCache.Set(cacheKey, response, cacheEntryOptions);
            }
        }

        return response;
    }

    /// <summary>
    /// Creates multi decision request.
    /// </summary>
    public static XacmlJsonRequestRoot CreateMultiDecisionRequest(
        ClaimsPrincipal user,
        List<InstanceInternal> instances,
        List<string> actionTypes
    )
    {
        ArgumentNullException.ThrowIfNull(user);

        XacmlJsonRequest request = new() { AccessSubject = new List<XacmlJsonCategory>() };

        request.AccessSubject.Add(CreateMultipleSubjectCategory(user.Claims));
        request.Action = CreateMultipleActionCategory(actionTypes);
        request.Resource = CreateMultipleResourceCategory(instances);
        request.MultiRequests = CreateMultiRequestsCategory(
            request.AccessSubject,
            request.Action,
            request.Resource
        );

        XacmlJsonRequestRoot jsonRequest = new() { Request = request };

        return jsonRequest;
    }

    /// <summary>
    /// Replaces the resource attributes with the instance's identity and process context so the PDP has it all.
    /// </summary>
    private static void SetResourceFromInstance(
        XacmlJsonRequestRoot request,
        InstanceInternal instance
    )
    {
        var instanceProps = GetInstanceProperties(instance);

        XacmlJsonCategory resource = new() { Attribute = [] };
        if (instanceProps.Task != null)
        {
            AddResourceAttribute(resource, XacmlResourceTaskId, instanceProps.Task);
        }
        else
        {
            AddResourceAttribute(resource, XacmlResourceEndId, instance.Process?.EndEvent);
        }

        AddResourceAttribute(
            resource,
            AltinnXacmlUrns.InstanceId,
            instanceProps.InstanceId,
            includeResult: true
        );
        AddResourceAttribute(resource, AltinnXacmlUrns.PartyId, instanceProps.InstanceOwnerPartyId);
        AddResourceAttribute(resource, AltinnXacmlUrns.OrgId, instanceProps.Org);
        AddResourceAttribute(resource, AltinnXacmlUrns.AppId, instanceProps.App);

        request.Request.Resource = [resource];
    }

    /// <summary>
    /// Adds a resource attribute unless the value is empty.
    /// </summary>
    private static void AddResourceAttribute(
        XacmlJsonCategory resource,
        string attributeId,
        string? value,
        bool includeResult = false
    )
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        resource.Attribute.Add(
            DecisionHelper.CreateXacmlJsonAttribute(
                attributeId,
                value,
                DefaultType,
                DefaultIssuer,
                includeResult
            )
        );
    }

    private string? GetContextScope()
    {
        ClaimsPrincipal user = _claimsPrincipalProvider.GetUser();
        string? contextScope = user
            .Identities?.FirstOrDefault(i =>
                i.AuthenticationType != null
                && i.AuthenticationType.Equals("AuthenticationTypes.Federation")
            )
            ?.Claims.Where(c => c.Type.Equals("urn:altinn:scope"))
            ?.Select(c => c.Value)
            .FirstOrDefault();

        contextScope ??= user
            .Claims.Where(c => c.Type.Equals("scope"))
            .Select(c => c.Value)
            .FirstOrDefault();

        return contextScope;
    }

    private static (
        string? InstanceId,
        Guid InstanceGuid,
        string? Task,
        string InstanceOwnerPartyId,
        string Org,
        string App
    ) GetInstanceProperties(InstanceInternal instance)
    {
        string? instanceId =
            instance.Id == Guid.Empty ? null : $"{instance.InstanceOwner.PartyId}/{instance.Id}";
        Guid instanceGuid = instance.Id;
        string? task = instance.Process?.CurrentTask?.ElementId;
        string instanceOwnerPartyId = instance.InstanceOwner.PartyId;
        string org = instance.Org;
        string app = instance.AppId.Split("/")[1];

        return (instanceId, instanceGuid, task, instanceOwnerPartyId, org, app);
    }

    private static XacmlJsonCategory CreateMultipleSubjectCategory(IEnumerable<Claim> claims)
    {
        XacmlJsonCategory subjectAttributes = DecisionHelper.CreateSubjectCategory(claims);
        subjectAttributes.Id = SubjectId + "1";

        return subjectAttributes;
    }

    private static List<XacmlJsonCategory> CreateMultipleActionCategory(List<string> actionTypes)
    {
        List<XacmlJsonCategory> actionCategories = new();
        int counter = 1;

        foreach (string actionType in actionTypes)
        {
            XacmlJsonCategory actionCategory;
            actionCategory = DecisionHelper.CreateActionCategory(actionType, true);
            actionCategory.Id = ActionId + counter.ToString();
            actionCategories.Add(actionCategory);
            counter++;
        }

        return actionCategories;
    }

    private static List<XacmlJsonCategory> CreateMultipleResourceCategory(
        List<InstanceInternal> instances
    )
    {
        List<XacmlJsonCategory> resourcesCategories = new();
        int counter = 1;

        foreach (InstanceInternal instance in instances)
        {
            XacmlJsonCategory resourceCategory = new()
            {
                Attribute = new List<XacmlJsonAttribute>(),
            };

            var instanceProps = GetInstanceProperties(instance);

            if (instanceProps.Task != null)
            {
                resourceCategory.Attribute.Add(
                    DecisionHelper.CreateXacmlJsonAttribute(
                        XacmlResourceTaskId,
                        instanceProps.Task,
                        DefaultType,
                        DefaultIssuer
                    )
                );
            }
            else if (instance.Process?.EndEvent != null)
            {
                resourceCategory.Attribute.Add(
                    DecisionHelper.CreateXacmlJsonAttribute(
                        XacmlResourceEndId,
                        instance.Process.EndEvent,
                        DefaultType,
                        DefaultIssuer
                    )
                );
            }
            else if (
                instance.DataValues != null
                && (
                    instance.DataValues.ContainsKey("A1ArchRef")
                    || instance.DataValues.ContainsKey("A2ArchRef")
                )
            )
            {
                // Add a dummy end event for migrated a1/a2 instances
                resourceCategory.Attribute.Add(
                    DecisionHelper.CreateXacmlJsonAttribute(
                        XacmlResourceEndId,
                        "MigratedA1A2",
                        DefaultType,
                        DefaultIssuer
                    )
                );
            }

            if (!string.IsNullOrWhiteSpace(instanceProps.InstanceId))
            {
                resourceCategory.Attribute.Add(
                    DecisionHelper.CreateXacmlJsonAttribute(
                        AltinnXacmlUrns.InstanceId,
                        instanceProps.InstanceId,
                        DefaultType,
                        DefaultIssuer,
                        true
                    )
                );
            }
            else if (instanceProps.InstanceGuid != Guid.Empty)
            {
                resourceCategory.Attribute.Add(
                    DecisionHelper.CreateXacmlJsonAttribute(
                        AltinnXacmlUrns.InstanceId,
                        instanceProps.InstanceOwnerPartyId + "/" + instanceProps.InstanceGuid,
                        DefaultType,
                        DefaultIssuer,
                        true
                    )
                );
            }

            resourceCategory.Attribute.Add(
                DecisionHelper.CreateXacmlJsonAttribute(
                    AltinnXacmlUrns.PartyId,
                    instanceProps.InstanceOwnerPartyId,
                    DefaultType,
                    DefaultIssuer
                )
            );
            resourceCategory.Attribute.Add(
                DecisionHelper.CreateXacmlJsonAttribute(
                    AltinnXacmlUrns.OrgId,
                    instanceProps.Org,
                    DefaultType,
                    DefaultIssuer
                )
            );
            resourceCategory.Attribute.Add(
                DecisionHelper.CreateXacmlJsonAttribute(
                    AltinnXacmlUrns.AppId,
                    instanceProps.App,
                    DefaultType,
                    DefaultIssuer
                )
            );
            resourceCategory.Id = ResourceId + counter.ToString();
            resourcesCategories.Add(resourceCategory);
            counter++;
        }

        return resourcesCategories;
    }

    private static XacmlJsonMultiRequests CreateMultiRequestsCategory(
        List<XacmlJsonCategory> subjects,
        List<XacmlJsonCategory> actions,
        List<XacmlJsonCategory> resources
    )
    {
        List<string> subjectIds = subjects.Select(s => s.Id).ToList();
        List<string> actionIds = actions.Select(a => a.Id).ToList();
        List<string> resourceIds = resources.Select(r => r.Id).ToList();

        XacmlJsonMultiRequests multiRequests = new()
        {
            RequestReference = CreateRequestReference(subjectIds, actionIds, resourceIds),
        };

        return multiRequests;
    }

    private static List<XacmlJsonRequestReference> CreateRequestReference(
        List<string> subjectIds,
        List<string> actionIds,
        List<string> resourceIds
    )
    {
        List<XacmlJsonRequestReference> references = new();

        foreach (string resourceId in resourceIds)
        {
            foreach (string actionId in actionIds)
            {
                foreach (string subjectId in subjectIds)
                {
                    XacmlJsonRequestReference reference = new();
                    List<string> referenceId = new() { subjectId, actionId, resourceId };
                    reference.ReferenceId = referenceId;
                    references.Add(reference);
                }
            }
        }

        return references;
    }

    /// <summary>
    /// This method creates a uniqe cache key based on all relevant attributes in a decision request
    /// </summary>
    /// <param name="request">The decision request</param>
    /// <returns>The cache key</returns>
    private static string GetCacheKeyForDecisionRequest(XacmlJsonRequestRoot request)
    {
        StringBuilder resourceKey = new();
        foreach (XacmlJsonCategory category in request.Request.Resource)
        {
            foreach (XacmlJsonAttribute atr in category.Attribute)
            {
                resourceKey.Append(atr.AttributeId + ":" + atr.Value + ";");
            }
        }

        StringBuilder subjectKey = new();
        foreach (XacmlJsonCategory category in request.Request.AccessSubject)
        {
            foreach (XacmlJsonAttribute atr in category.Attribute)
            {
                subjectKey.Append(atr.AttributeId + ":" + atr.Value + ";");
            }
        }

        StringBuilder actionKey = new();
        foreach (XacmlJsonCategory category in request.Request.Action)
        {
            foreach (XacmlJsonAttribute atr in category.Attribute)
            {
                actionKey.Append(atr.AttributeId + ":" + atr.Value + ";");
            }
        }

        return MemoryCachePrefixes.PdpDecision
            + subjectKey.ToString()
            + actionKey.ToString()
            + resourceKey.ToString();
    }

    /// <inheritdoc />
    public bool HasSyncAdapterScope() =>
        InstanceScopeAuthorizer.HasScope(
            _claimsPrincipalProvider.GetUser(),
            _settings.InstanceSyncAdapterScope
        );
}
