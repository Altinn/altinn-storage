#nullable disable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Web;
using Altinn.Platform.Storage.Authorization;
using Altinn.Platform.Storage.Configuration;
using Altinn.Platform.Storage.Extensions;
using Altinn.Platform.Storage.Helpers;
using Altinn.Platform.Storage.Interface.Enums;
using Altinn.Platform.Storage.Interface.Models;
using Altinn.Platform.Storage.Models;
using Altinn.Platform.Storage.Repository;
using Altinn.Platform.Storage.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;
using Newtonsoft.Json;

namespace Altinn.Platform.Storage.Controllers;

/// <summary>
/// API for committing a batch of mutations for a single instance
/// </summary>
/// <param name="dataRepository">the data repository handler</param>
/// <param name="blobRepository">the blob repository handler</param>
/// <param name="instanceMutationRepository">the aggregate instance mutation repository.</param>
/// <param name="applicationRepository">the application repository</param>
/// <param name="dataService">A data service with data element related business logic.</param>
/// <param name="instanceEventService">An instance event service with event related business logic.</param>
/// <param name="generalSettings">the general settings.</param>
/// <param name="authorizationService">The authorization service</param>
/// <param name="processAuthorizer">The process-state authorizer.</param>
[Route("storage/api/v1/instances/{instanceOwnerPartyId:int}/{instanceGuid:guid}/mutations")]
[ApiController]
public class InstanceMutationsController(
    IDataRepository dataRepository,
    IBlobRepository blobRepository,
    IInstanceMutationRepository instanceMutationRepository,
    IApplicationRepository applicationRepository,
    IDataService dataService,
    IInstanceEventService instanceEventService,
    IOptions<GeneralSettings> generalSettings,
    IAuthorization authorizationService,
    IProcessAuthorizer processAuthorizer
) : StorageControllerBase
{
    private const long _requestSizeLimit = 2000 * 1024 * 1024;

    /// <summary>
    /// Maximum size of the mutation JSON document, whether sent as the multipart
    /// <c>mutation</c> section or as a plain <c>application/json</c> body. The document is
    /// buffered in memory before deserialization, so it must stay bounded independently of
    /// <see cref="_requestSizeLimit"/>.
    /// </summary>
    private const int _maxMutationJsonSize = 1024 * 1024 * 4;

    private const int _maxCallerResultLength = 4096;

    private static readonly FormOptions _defaultFormOptions = new();

    /// <summary>
    /// Commits a batch of mutations for a single instance.
    /// For multipart requests, the first part must be the <c>mutation</c> JSON field;
    /// each subsequent part must match exactly one <c>contentPartName</c> in the request.
    /// Unknown, duplicate, or missing file parts are rejected with 400 Bad Request.
    /// </summary>
    /// <remarks>
    /// After the request is validated, the instance is loaded and the caller is authorized to
    /// <c>write</c> to it. Then idempotent replay
    /// is checked before process-state, presentation-text, data-value, substatus, caller-result,
    /// per-data-type write, complete-confirmation, and delete-instance authorization. A mutation that
    /// carries only a caller result writes only its idempotency record and raises no version, so its
    /// replay is found when it is applied, after authorization. A complete confirmation
    /// additionally requires the <c>complete</c> action and is recorded for the calling
    /// organisation only; an organisation that already has a confirmation keeps the one it has, and
    /// the remaining operations commit either way. Only the instance's own organisation can set the
    /// substatus or a caller result. An admitted replay is a no-op and uses the snapshot
    /// returned by replay admission. For non-replays, operation-specific authorization is evaluated
    /// against the controller's instance snapshot; data-element update and delete references missing
    /// from that snapshot are rejected by later plan validation. Process-state authorization admits a
    /// mutation on an instance without a current task only from the app that owns the instance. A
    /// delete-instance mutation returns 403 while the application's
    /// <c>PreventInstanceDeletionForDays</c> period, counted from when the instance was archived, has
    /// not passed. A missing instance returns 404 before any authorization.
    /// <c>processState.state</c> cannot be combined with data-element creates, updates, or deletes
    /// (400). A data-element create, update, or delete of a data type with <c>taskIds</c> returns 409
    /// unless the instance's current task is in <c>taskIds</c>; once the process has ended, elements
    /// of a data type with <c>autoDeleteOnProcessEnd</c> may still be deleted.
    /// A request with no operations and an idempotency key is a lookup that commits nothing and needs
    /// only <c>write</c> on the instance. When a mutation is committed under the key it returns that
    /// mutation's replay, 412 when the instance has moved past the version the mutation produced or
    /// the expected instance version is not the one it was committed on, or 409 when the key belongs
    /// to another instance. When no mutation is committed under the key it returns 204 if the version
    /// preconditions hold, and 412 otherwise.
    /// </remarks>
    /// <param name="instanceOwnerPartyId">The party id of the instance owner.</param>
    /// <param name="instanceGuid">The id of the instance that should be mutated.</param>
    /// <param name="cancellationToken">CancellationToken</param>
    /// <param name="ifInstanceVersionMatch">Optional expected aggregate instance version.</param>
    /// <param name="ifProcessStateVersionMatch">Optional expected process-state version.</param>
    /// <param name="idempotencyKeyHeader">Optional idempotency key. Requires an expected instance version, and is required with a caller result. With no operations in the request, the key is looked up and nothing is committed.</param>
    /// <returns>The updated instance, including current blob version ids on its data elements. No content when a lookup finds no mutation committed under the key.</returns>
    [Authorize]
    [HttpPost]
    [DisableFormValueModelBinding]
    [RequestSizeLimit(_requestSizeLimit)]
    [Consumes("application/json", "multipart/form-data")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [Produces("application/json")]
    [ProducesResponseType<ProblemDetails>(
        StatusCodes.Status400BadRequest,
        "application/problem+json"
    )]
    [ProducesResponseType<ProblemDetails>(
        StatusCodes.Status403Forbidden,
        "application/problem+json"
    )]
    [ProducesResponseType<ProblemDetails>(
        StatusCodes.Status404NotFound,
        "application/problem+json"
    )]
    [ProducesResponseType<ProblemDetails>(
        StatusCodes.Status409Conflict,
        "application/problem+json"
    )]
    [ProducesResponseType<ProblemDetails>(
        StatusCodes.Status412PreconditionFailed,
        "application/problem+json"
    )]
    [ProducesResponseType<ProblemDetails>(
        StatusCodes.Status415UnsupportedMediaType,
        "application/problem+json"
    )]
    [ProducesResponseType<ProblemDetails>(
        StatusCodes.Status422UnprocessableEntity,
        "application/problem+json"
    )]
    [ProducesResponseType<ProblemDetails>(
        StatusCodes.Status503ServiceUnavailable,
        "application/problem+json"
    )]
    public async Task<ActionResult<InstanceMutationResponse>> CommitMutation(
        [FromRoute] int instanceOwnerPartyId,
        [FromRoute] Guid instanceGuid,
        CancellationToken cancellationToken,
        [FromHeader(Name = StorageHeaders.IfInstanceVersionMatch)]
            string ifInstanceVersionMatch = null,
        [FromHeader(Name = StorageHeaders.IfProcessStateVersionMatch)]
            string ifProcessStateVersionMatch = null,
        [FromHeader(Name = StorageHeaders.IdempotencyKey)] string idempotencyKeyHeader = null
    )
    {
        (VersionPreconditions preconditions, ProblemDetails preconditionProblem) =
            VersionPreconditionHelper.TryParse(ifInstanceVersionMatch, ifProcessStateVersionMatch);
        if (preconditionProblem is not null)
        {
            return Problem(preconditionProblem);
        }

        (Guid? idempotencyKey, ProblemDetails idempotencyKeyProblem) =
            TryReadMutationIdempotencyKey(idempotencyKeyHeader, preconditions);
        if (idempotencyKeyProblem is not null)
        {
            return Problem(idempotencyKeyProblem);
        }

        if (User.GetUserOrOrgNo() is null)
        {
            return Problem(AuthorizationProblems.Forbidden());
        }

        (
            InstanceMutationRequest mutationRequest,
            MultipartReader multipartReader,
            ProblemDetails requestProblem
        ) = await ReadMutationRequestEnvelope(cancellationToken);
        if (requestProblem is not null)
        {
            return Problem(requestProblem);
        }

        bool isReplayLookup = !HasMutationOperations(mutationRequest);
        ProblemDetails requestValidationProblem = ValidateMutationRequest(
            mutationRequest,
            preconditions,
            idempotencyKey,
            instanceOwnerPartyId,
            instanceGuid
        );
        if (requestValidationProblem is not null)
        {
            return Problem(requestValidationProblem);
        }

        (InstanceInternal instance, ProblemDetails problem) =
            await authorizationService.GetAuthorizedInstance(
                instanceOwnerPartyId,
                instanceGuid,
                AuthorizationActions.Write,
                includeElements: true,
                cancellationToken,
                syncAdapterBypass: true
            );
        if (problem is not null)
        {
            return Problem(problem);
        }

        StorageVersions snapshotVersions = instance.Versions;

        (Application application, ProblemDetails applicationProblem) = await GetApplicationAsync(
            instance.AppId,
            instance.Org,
            cancellationToken
        );
        if (application is null)
        {
            return Problem(applicationProblem);
        }

        Dictionary<Guid, DataElementInternal> existingDataElementsById = instance.Data.ToDictionary(
            e => e.Id,
            e => e
        );

        ActionResult<InstanceMutationResponse> replayResponse = await TryReplayMutation(
            instance,
            preconditions,
            idempotencyKey,
            isReplayLookup,
            cancellationToken
        );
        if (replayResponse is not null)
        {
            return replayResponse;
        }

        if (
            preconditions.InstanceVersion is not null
            && preconditions.InstanceVersion != snapshotVersions.InstanceVersion
        )
        {
            return Problem(
                VersionPreconditionHelper.VersionMismatch(
                    Response,
                    new InstanceVersionMismatchException(
                        snapshotVersions.InstanceVersion,
                        snapshotVersions.ProcessStateVersion
                    )
                )
            );
        }

        if (
            preconditions.ProcessStateVersion is not null
            && preconditions.ProcessStateVersion != snapshotVersions.ProcessStateVersion
        )
        {
            return Problem(
                VersionPreconditionHelper.VersionMismatch(
                    Response,
                    new ProcessStateVersionMismatchException(
                        snapshotVersions.InstanceVersion,
                        snapshotVersions.ProcessStateVersion
                    )
                )
            );
        }

        if (isReplayLookup)
        {
            return NoContent();
        }

        ProblemDetails authorizationProblem = await AuthorizeMutationRequest(
            mutationRequest,
            instance,
            existingDataElementsById,
            application
        );
        if (authorizationProblem is not null)
        {
            return Problem(authorizationProblem);
        }

        if (mutationRequest.DeleteInstance is not null)
        {
            if (
                InstanceHelper.IsPreventedFromDeletion(
                    instance.Status ?? new InstanceStatus(),
                    application
                )
            )
            {
                return Problem(AuthorizationProblems.DeletionPrevented());
            }
        }

        (AppliedMutation appliedMutation, ProblemDetails mutationProblem) = await ApplyMutation(
            mutationRequest,
            multipartReader,
            instance,
            existingDataElementsById,
            application,
            preconditions,
            snapshotVersions.ProcessStateVersion,
            idempotencyKey,
            cancellationToken
        );
        if (mutationProblem is not null)
        {
            return Problem(mutationProblem);
        }

        PreparedMutation preparedMutation = appliedMutation.PreparedMutation;
        InstanceMutationApplyResult applyResult = appliedMutation.ApplyResult;
        InstanceInternal updatedInstanceInternal = applyResult.Instance;

        await RunCommittedMutationSideEffects(
            applyResult,
            preparedMutation,
            updatedInstanceInternal,
            application
        );

        return BuildMutationResponse(
            updatedInstanceInternal,
            applyResult.CreatedDataElementIds,
            applyResult.CallerResult,
            applyResult.Replayed
        );
    }

    private async Task<ActionResult<InstanceMutationResponse>> TryReplayMutation(
        InstanceInternal snapshot,
        VersionPreconditions preconditions,
        Guid? idempotencyKey,
        bool isReplayLookup,
        CancellationToken cancellationToken
    )
    {
        // A mutation with operations at the current version finds its replay when it is applied.
        if (
            idempotencyKey is null
            || preconditions.InstanceVersion is null
            || (
                !isReplayLookup
                && preconditions.InstanceVersion.Value == snapshot.Versions.InstanceVersion
            )
        )
        {
            return null;
        }

        try
        {
            InstanceMutationApplyResult committedMutation =
                await instanceMutationRepository.FindCommittedMutation(
                    snapshot,
                    preconditions.InstanceVersion.Value,
                    idempotencyKey.Value,
                    cancellationToken
                );
            if (committedMutation is null)
            {
                return null;
            }

            return BuildMutationResponse(
                committedMutation.Instance,
                committedMutation.CreatedDataElementIds,
                committedMutation.CallerResult,
                replayed: true
            );
        }
        catch (StorageVersionMismatchException exception)
        {
            return Problem(VersionPreconditionHelper.VersionMismatch(Response, exception));
        }
        catch (RepositoryException exception) when (exception.StatusCodeSuggestion.HasValue)
        {
            return Problem(InstanceProblems.Repository(exception));
        }
    }

    private static ProblemDetails ValidateAndInitializeInstanceEvents(
        InstanceMutationRequest mutationRequest,
        int instanceOwnerPartyId,
        Guid instanceGuid
    )
    {
        foreach (InstanceEvent instanceEvent in mutationRequest.ProcessState?.Events ?? [])
        {
            PlatformUser user = instanceEvent.User;
            bool validUserObject = ProcessController.ValidateInstanceEventUserObject(
                user?.UserId,
                user?.OrgId,
                user?.SystemUserId,
                user?.SystemUserOwnerOrgNo,
                user?.EndUserSystemId
            );
            if (!validUserObject)
            {
                return InvalidMutationRequest(
                    $"Invalid user object in {nameof(instanceEvent.User)}"
                );
            }

            if (
                instanceEvent.InstanceId is not null
                && instanceEvent.InstanceId != $"{instanceOwnerPartyId}/{instanceGuid}"
            )
            {
                return InvalidMutationRequest(
                    "Instance ID in InstanceEvent does not match the Instance ID"
                );
            }

            instanceEvent.Id ??= Guid.NewGuid();
            instanceEvent.InstanceId ??= $"{instanceOwnerPartyId}/{instanceGuid}";
            instanceEvent.Created ??= DateTime.UtcNow;
        }

        return null;
    }

    private async Task<ProblemDetails> AuthorizeMutationRequest(
        InstanceMutationRequest mutationRequest,
        InstanceInternal instance,
        Dictionary<Guid, DataElementInternal> existingDataElementsById,
        Application application
    )
    {
        ProblemDetails deleteInstanceProblem = await AuthorizeDeleteInstanceMutation(
            mutationRequest,
            instance
        );
        if (deleteInstanceProblem is not null)
        {
            return deleteInstanceProblem;
        }

        ProblemDetails completeConfirmationProblem = await AuthorizeCompleteConfirmationMutation(
            mutationRequest,
            instance
        );
        if (completeConfirmationProblem is not null)
        {
            return completeConfirmationProblem;
        }

        // Only the instance's own org may set the substatus or store a caller result
        if (
            (mutationRequest.Substatus is not null || mutationRequest.CallerResult is not null)
            && User.GetOrg() != instance.Org
        )
        {
            return AuthorizationProblems.Forbidden();
        }

        if (
            mutationRequest.ProcessState?.State is { } nextProcessState
            && await processAuthorizer.AuthorizeProcessNext(instance, nextProcessState)
                is { } processNextProblem
        )
        {
            return processNextProblem;
        }

        if (
            mutationRequest.PresentationTexts?.Count > 0
            && await processAuthorizer.AuthorizePresentationTextsUpdate(instance)
                is { } presentationTextsProblem
        )
        {
            return presentationTextsProblem;
        }

        if (
            mutationRequest.DataValues?.Count > 0
            && await processAuthorizer.AuthorizeDataValuesUpdate(instance, syncAdapterBypass: true)
                is { } dataValuesProblem
        )
        {
            return dataValuesProblem;
        }

        HashSet<string> checkedDataTypeIds = new(StringComparer.Ordinal);
        foreach (
            (string dataTypeId, _) in EnumerateRequestedDataTypeWrites(
                mutationRequest,
                existingDataElementsById
            )
        )
        {
            if (!checkedDataTypeIds.Add(dataTypeId))
            {
                continue;
            }

            // Data types not declared in the application metadata are rejected with 400 by plan
            // validation after replay admission.
            DataType dataType = application.DataTypes.FirstOrDefault(e => e.Id == dataTypeId);
            if (dataType is null)
            {
                continue;
            }

            if (
                await dataType.AuthorizeWrite(authorizationService, instance) is { } dataTypeProblem
            )
            {
                return dataTypeProblem;
            }
        }

        return null;
    }

    private static ProblemDetails ValidateTaskBindings(
        InstanceMutationRequest mutationRequest,
        Dictionary<Guid, DataElementInternal> existingDataElementsById,
        InstanceInternal instance,
        Application application
    )
    {
        foreach (
            (string dataTypeId, bool isDelete) in EnumerateRequestedDataTypeWrites(
                mutationRequest,
                existingDataElementsById
            )
        )
        {
            // Plan validation rejects undeclared data types with 400.
            DataType dataType = application.DataTypes.FirstOrDefault(e => e.Id == dataTypeId);
            if (dataType?.GetTaskBindingConflict(instance, isDelete) is { } conflict)
            {
                return conflict;
            }
        }

        return null;
    }

    private static IEnumerable<(string DataTypeId, bool IsDelete)> EnumerateRequestedDataTypeWrites(
        InstanceMutationRequest mutationRequest,
        Dictionary<Guid, DataElementInternal> existingDataElementsById
    )
    {
        foreach (
            InstanceMutationCreateDataElement create in (
                mutationRequest.CreateDataElements ?? []
            ).Where(create => !string.IsNullOrWhiteSpace(create.DataType))
        )
        {
            yield return (create.DataType, false);
        }

        // Updates and deletes resolve the data type from the existing element; elements that no
        // longer exist (e.g. in a replayed request) are validated after replay admission.
        foreach (
            InstanceMutationUpdateDataElement update in mutationRequest.UpdateDataElements ?? []
        )
        {
            if (
                existingDataElementsById.TryGetValue(
                    update.DataElementId,
                    out DataElementInternal existingDataElement
                ) && !string.IsNullOrWhiteSpace(existingDataElement.DataType)
            )
            {
                yield return (existingDataElement.DataType, false);
            }
        }

        foreach (
            InstanceMutationDeleteDataElement delete in mutationRequest.DeleteDataElements ?? []
        )
        {
            if (
                existingDataElementsById.TryGetValue(
                    delete.DataElementId,
                    out DataElementInternal existingDataElement
                ) && !string.IsNullOrWhiteSpace(existingDataElement.DataType)
            )
            {
                yield return (existingDataElement.DataType, true);
            }
        }
    }

    private async Task<(AppliedMutation Result, ProblemDetails Problem)> ApplyMutation(
        InstanceMutationRequest mutationRequest,
        MultipartReader multipartReader,
        InstanceInternal instance,
        Dictionary<Guid, DataElementInternal> existingDataElementsById,
        Application application,
        VersionPreconditions preconditions,
        int snapshotProcessStateVersion,
        Guid? idempotencyKey,
        CancellationToken cancellationToken
    )
    {
        List<StagedBlob> stagedBlobs = [];
        bool applyAttempted = false;

        try
        {
            ProcessStatusHelper.EnsureExpectedStatus(
                instance,
                mutationRequest.ExpectedProcessStatus
            );

            ProblemDetails taskBindingProblem = ValidateTaskBindings(
                mutationRequest,
                existingDataElementsById,
                instance,
                application
            );
            if (taskBindingProblem is not null)
            {
                return (null, taskBindingProblem);
            }

            (DataElementMutationPlan plan, ProblemDetails validationProblem) =
                BuildDataElementMutationPlan(
                    mutationRequest,
                    multipartReader,
                    existingDataElementsById,
                    application
                );
            if (validationProblem is not null)
            {
                return (null, validationProblem);
            }

            NormalizeEmptyValuesAsRemovals(mutationRequest.PresentationTexts);
            NormalizeEmptyValuesAsRemovals(mutationRequest.DataValues);

            InstanceMutationStamp stamp = new(DateTime.UtcNow, User.GetUserOrOrgNo());
            InstanceChangesAndEvents instanceChangesAndEvents = BuildInstanceChangesAndEvents(
                mutationRequest,
                instance,
                stamp
            );

            Dictionary<string, StagedFileContent> stagedByPartName = new(StringComparer.Ordinal);
            if (multipartReader is not null)
            {
                ProblemDetails streamingProblem;
                (stagedByPartName, streamingProblem) = await StreamFilePartsAndStageBlobs(
                    multipartReader,
                    plan,
                    instance,
                    application,
                    stagedBlobs,
                    cancellationToken
                );
                if (streamingProblem is not null)
                {
                    await CleanupStagedBlobs(stagedBlobs);
                    return (null, streamingProblem);
                }
            }

            PreparedMutation preparedMutation = AssembleMutation(
                plan,
                instance,
                instanceChangesAndEvents,
                stamp,
                preconditions,
                snapshotProcessStateVersion,
                idempotencyKey,
                mutationRequest.CallerResult,
                stagedByPartName
            );

            applyAttempted = true;
            InstanceMutationApplyResult applyResult = await instanceMutationRepository.Apply(
                instance.Id,
                instance.InternalId,
                preparedMutation.Commit,
                cancellationToken
            );

            if (applyResult.Replayed)
            {
                await CleanupStagedBlobs(stagedBlobs);
            }

            return (new AppliedMutation(preparedMutation, applyResult), null);
        }
        catch (StorageVersionMismatchException exception)
        {
            await CleanupStagedBlobs(stagedBlobs);
            return (null, VersionPreconditionHelper.VersionMismatch(Response, exception));
        }
        catch (DataElementBlobVersionMismatchException exception)
        {
            await CleanupStagedBlobs(stagedBlobs);
            VersionPreconditionHelper.WriteVersionResponseHeaders(
                Response,
                exception.CurrentInstanceVersion,
                exception.CurrentProcessStateVersion
            );

            return (null, InstanceProblems.DataElementBlobVersionMismatch(exception));
        }
        catch (ProcessStatusConflictException exception)
        {
            await CleanupStagedBlobs(stagedBlobs);
            return (null, InstanceProblems.ProcessStatusConflict(exception));
        }
        catch (RepositoryException exception) when (exception.StatusCodeSuggestion.HasValue)
        {
            await CleanupStagedBlobs(stagedBlobs);
            return (null, InstanceProblems.Repository(exception));
        }
        catch (Exception exception)
        {
            if (!applyAttempted || DataService.IndicatesDefiniteRollback(exception))
            {
                await CleanupStagedBlobs(stagedBlobs);
            }

            throw;
        }
    }

    private static (
        DataElementMutationPlan Plan,
        ProblemDetails Problem
    ) BuildDataElementMutationPlan(
        InstanceMutationRequest mutationRequest,
        MultipartReader multipartReader,
        Dictionary<Guid, DataElementInternal> existingDataElementsById,
        Application application
    )
    {
        DataElementMutationPlan plan = new();
        ProblemDetails duplicateDataElementIdProblem = ValidateUniqueDataElementIds(
            mutationRequest
        );
        if (duplicateDataElementIdProblem is not null)
        {
            return (null, duplicateDataElementIdProblem);
        }

        ProblemDetails validationProblem = PlanDataElementCreations(
            mutationRequest,
            application,
            plan
        );
        if (validationProblem is not null)
        {
            return (null, validationProblem);
        }

        validationProblem = PlanDataElementUpdates(
            mutationRequest,
            existingDataElementsById,
            application,
            plan
        );
        if (validationProblem is not null)
        {
            return (null, validationProblem);
        }

        if (multipartReader is null && plan.ExpectedFileParts.Count > 0)
        {
            return (
                null,
                InvalidMutationRequest("File parts require a multipart/form-data request.")
            );
        }

        validationProblem = PlanDataElementDeletions(
            mutationRequest,
            existingDataElementsById,
            application,
            plan
        );
        if (validationProblem is not null)
        {
            return (null, validationProblem);
        }

        return (plan, null);
    }

    private static ProblemDetails ValidateUniqueDataElementIds(
        InstanceMutationRequest mutationRequest
    )
    {
        HashSet<Guid> seen = [];
        foreach (
            Guid dataElementId in (
                mutationRequest.UpdateDataElements?.Select(update => update.DataElementId) ?? []
            ).Concat(
                mutationRequest.DeleteDataElements?.Select(delete => delete.DataElementId) ?? []
            )
        )
        {
            if (dataElementId == Guid.Empty)
            {
                continue;
            }

            if (!seen.Add(dataElementId))
            {
                return InvalidMutationRequest(
                    $"dataElementId '{dataElementId}' is referenced by more than one operation."
                );
            }
        }

        return null;
    }

    private InstanceChangesAndEvents BuildInstanceChangesAndEvents(
        InstanceMutationRequest mutationRequest,
        InstanceInternal instance,
        InstanceMutationStamp stamp
    )
    {
        ProcessState processState = mutationRequest.ProcessState?.State;
        ProcessState processStateForEvents = processState ?? instance.Process;
        List<InstanceEvent> instanceEvents = [.. mutationRequest.ProcessState?.Events ?? []];

        InstanceMutationStatusChanges statusChanges = null;
        if (mutationRequest.DeleteInstance is not null)
        {
            statusChanges = new InstanceMutationStatusChanges
            {
                IsHardDeleted = true,
                IsSoftDeleted = true,
                HardDeleted = Change<DateTime?>.Set(stamp.LastChanged),
                SoftDeleted = Change<DateTime?>.Set(
                    instance.Status?.SoftDeleted ?? stamp.LastChanged
                ),
            };
        }

        if (instance.Process?.Ended is null && processState?.Ended is not null)
        {
            statusChanges = (statusChanges ?? new InstanceMutationStatusChanges()) with
            {
                IsArchived = true,
                Archived = Change<DateTime?>.Set(processState.Ended),
            };
        }

        List<CompleteConfirmation> addedCompleteConfirmations = null;
        if (mutationRequest.AddCompleteConfirmation)
        {
            addedCompleteConfirmations =
            [
                new CompleteConfirmation
                {
                    StakeholderId = User.GetOrg(),
                    ConfirmedOn = stamp.LastChanged,
                },
            ];
        }

        if (mutationRequest.Substatus is not null)
        {
            statusChanges = (statusChanges ?? new InstanceMutationStatusChanges()) with
            {
                Substatus = mutationRequest.Substatus,
            };
        }

        InstanceMutationChanges changes = null;
        if (
            processState is not null
            || statusChanges is not null
            || addedCompleteConfirmations is not null
            || mutationRequest.PresentationTexts?.Count > 0
            || mutationRequest.DataValues?.Count > 0
        )
        {
            changes = new InstanceMutationChanges
            {
                Process = processState,
                Status = statusChanges,
                CompleteConfirmations = addedCompleteConfirmations,
                PresentationTexts =
                    mutationRequest.PresentationTexts?.Count > 0
                        ? mutationRequest.PresentationTexts
                        : null,
                DataValues =
                    mutationRequest.DataValues?.Count > 0 ? mutationRequest.DataValues : null,
            };
        }

        if (mutationRequest.DeleteInstance is not null)
        {
            InstanceEvent deletedEvent = instanceEventService.BuildInstanceEvent(
                InstanceEventType.Deleted,
                instance
            );
            deletedEvent.ProcessInfo = processStateForEvents;
            instanceEvents.Add(deletedEvent);
        }

        if (addedCompleteConfirmations is not null)
        {
            InstanceEvent confirmedEvent = instanceEventService.BuildInstanceEvent(
                InstanceEventType.ConfirmedComplete,
                instance
            );
            confirmedEvent.ProcessInfo = processStateForEvents;
            instanceEvents.Add(confirmedEvent);
        }

        if (mutationRequest.Substatus is not null)
        {
            InstanceEvent substatusEvent = instanceEventService.BuildInstanceEvent(
                InstanceEventType.SubstatusUpdated,
                instance
            );
            substatusEvent.ProcessInfo = processStateForEvents;
            instanceEvents.Add(substatusEvent);
        }

        return new InstanceChangesAndEvents(changes, processStateForEvents, instanceEvents);
    }

    private async Task RunCommittedMutationSideEffects(
        InstanceMutationApplyResult applyResult,
        PreparedMutation preparedMutation,
        InstanceInternal updatedInstanceInternal,
        Application application
    )
    {
        if (applyResult.Replayed)
        {
            return;
        }

        foreach (FileScanCandidate fileScanCandidate in preparedMutation.FileScanCandidates)
        {
            await dataService.StartFileScan(
                updatedInstanceInternal,
                fileScanCandidate.DataType,
                fileScanCandidate.DataElement,
                fileScanCandidate.BlobTimestamp,
                application.StorageAccountNumber,
                CancellationToken.None
            );
        }

        // Preserve versioned blobs for workflow retries; orphan cleanup reclaims them after its grace period.
        foreach (
            DataElementInternal dataElementInternal in preparedMutation.DataElementsForBlobCleanup
        )
        {
            await dataService.DeleteLegacyDataElementBlob(
                updatedInstanceInternal,
                dataElementInternal,
                application.StorageAccountNumber
            );
        }
    }

    private static ProblemDetails PlanDataElementCreations(
        InstanceMutationRequest mutationRequest,
        Application application,
        DataElementMutationPlan plan
    )
    {
        foreach (
            InstanceMutationCreateDataElement create in mutationRequest.CreateDataElements ?? []
        )
        {
            if (string.IsNullOrWhiteSpace(create.DataType))
            {
                return InvalidMutationRequest("createDataElements[].dataType is required.");
            }

            if (string.IsNullOrWhiteSpace(create.ContentPartName))
            {
                return InvalidMutationRequest("createDataElements[].contentPartName is required.");
            }

            Guid dataElementId = Guid.NewGuid();
            if (
                !plan.ExpectedFileParts.TryAdd(
                    create.ContentPartName,
                    new ExpectedFilePart(dataElementId)
                )
            )
            {
                return InvalidMutationRequest(
                    $"contentPartName '{create.ContentPartName}' is referenced by more than one operation."
                );
            }

            (DataType dataType, ProblemDetails dataTypeProblem) = GetDataType(
                application,
                create.DataType
            );
            if (dataType is null)
            {
                return dataTypeProblem;
            }

            plan.CreateDataElements.Add(
                new PlannedDataElementCreation(create, dataElementId, dataType)
            );
        }

        return null;
    }

    private static ProblemDetails PlanDataElementUpdates(
        InstanceMutationRequest mutationRequest,
        Dictionary<Guid, DataElementInternal> existingDataElements,
        Application application,
        DataElementMutationPlan plan
    )
    {
        foreach (
            InstanceMutationUpdateDataElement update in mutationRequest.UpdateDataElements ?? []
        )
        {
            if (update.DataElementId == Guid.Empty)
            {
                return InvalidMutationRequest("updateDataElements[].dataElementId is required.");
            }

            if (
                !existingDataElements.TryGetValue(
                    update.DataElementId,
                    out DataElementInternal dataElement
                )
            )
            {
                return InstanceProblems.DataElementNotFound(update.DataElementId);
            }

            (Guid? expectedCurrentBlobVersion, ProblemDetails blobVersionProblem) =
                TryParseExpectedBlobVersion(update.ExpectedCurrentBlobVersion);
            if (blobVersionProblem is not null)
            {
                return blobVersionProblem;
            }

            (DataType dataType, ProblemDetails dataTypeProblem) = GetDataType(
                application,
                dataElement.DataType
            );
            if (dataType is null)
            {
                return dataTypeProblem;
            }

            InstanceMutationDataElementChanges changes = BuildMetadataChanges(update);
            bool hasContentUpdate = !string.IsNullOrWhiteSpace(update.ContentPartName);
            if (hasContentUpdate)
            {
                if (dataElement.Locked && !dataType.IsTaskBound())
                {
                    return InstanceProblems.DataElementLocked(update.DataElementId);
                }

                if (
                    !plan.ExpectedFileParts.TryAdd(
                        update.ContentPartName,
                        new ExpectedFilePart(update.DataElementId)
                    )
                )
                {
                    return InvalidMutationRequest(
                        $"contentPartName '{update.ContentPartName}' is referenced by more than one operation."
                    );
                }
            }

            if (!hasContentUpdate && changes.IsEmpty)
            {
                return InvalidMutationRequest(
                    $"No metadata or content changes were supplied for data element {update.DataElementId}."
                );
            }

            plan.UpdateDataElements.Add(
                new PlannedDataElementUpdate(
                    update,
                    dataElement,
                    dataType,
                    changes,
                    expectedCurrentBlobVersion,
                    hasContentUpdate
                )
            );
        }

        return null;
    }

    private void AddDataElementContentUpdate(
        PlannedDataElementUpdate plannedUpdate,
        IReadOnlyDictionary<string, StagedFileContent> stagedByPartName,
        InstanceInternal instance,
        PreparedMutationBuilder builder
    )
    {
        InstanceMutationUpdateDataElement update = plannedUpdate.Update;
        DataElementInternal dataElement = plannedUpdate.ExistingDataElement;
        if (!stagedByPartName.TryGetValue(update.ContentPartName, out StagedFileContent staged))
        {
            throw new InvalidOperationException(
                $"Invariant violation: expected staged content for part '{update.ContentPartName}' but none was found."
            );
        }

        string contentType = FirstNonEmpty(update.ContentType, staged.ContentType);
        string filename = FirstNonEmpty(update.Filename, staged.FileName);
        FileScanResult fileScanResult = plannedUpdate.DataType.EnableFileScan
            ? FileScanResult.Pending
            : FileScanResult.NotApplicable;
        InstanceMutationDataElementChanges changes = plannedUpdate.Changes with
        {
            ContentType = Change<string>.Set(contentType),
            Filename = Change<string>.Set(filename),
            Refs = Change<IReadOnlyList<Guid>>.Set(update.Refs),
            References = Change<IReadOnlyList<Reference>>.Set(
                CreateGeneratedFromTaskReferences(update.GeneratedFromTask)
            ),
            Size = staged.Size,
            BlobStoragePath = Change<string>.Set(staged.BlobStoragePath),
            FileScanResult = fileScanResult,
            IsRead = User.GetOrg() == instance.Org ? false : null,
        };

        DataElementInternal scanElement = CloneDataElementForScan(
            dataElement,
            staged,
            contentType,
            filename,
            fileScanResult
        );
        builder.AddDataElementContentUpdate(
            new DataElementUpdate(
                update.DataElementId,
                changes,
                plannedUpdate.ExpectedCurrentBlobVersion,
                IgnoreLock: plannedUpdate.DataType.IsTaskBound(),
                NewBlobVersion: BlobVersionId.Decode(staged.BlobVersionId)
            ),
            scanElement,
            plannedUpdate.DataType,
            staged.BlobTimestamp
        );
    }

    private static ProblemDetails PlanDataElementDeletions(
        InstanceMutationRequest mutationRequest,
        Dictionary<Guid, DataElementInternal> existingDataElements,
        Application application,
        DataElementMutationPlan plan
    )
    {
        foreach (
            InstanceMutationDeleteDataElement delete in mutationRequest.DeleteDataElements ?? []
        )
        {
            if (delete.DataElementId == Guid.Empty)
            {
                return InvalidMutationRequest("deleteDataElements[].dataElementId is required.");
            }

            if (
                !existingDataElements.TryGetValue(
                    delete.DataElementId,
                    out DataElementInternal dataElement
                )
            )
            {
                return InstanceProblems.DataElementNotFound(delete.DataElementId);
            }

            (DataType dataType, ProblemDetails dataTypeProblem) = GetDataType(
                application,
                dataElement.DataType
            );
            if (dataType is null)
            {
                return dataTypeProblem;
            }

            plan.DeleteDataElements.Add(new PlannedDataElementDeletion(dataElement));
        }

        return null;
    }

    private PreparedMutation AssembleMutation(
        DataElementMutationPlan plan,
        InstanceInternal instance,
        InstanceChangesAndEvents instanceChangesAndEvents,
        InstanceMutationStamp stamp,
        VersionPreconditions preconditions,
        int snapshotProcessStateVersion,
        Guid? idempotencyKey,
        string callerResult,
        IReadOnlyDictionary<string, StagedFileContent> stagedByPartName
    )
    {
        PreparedMutationBuilder builder = new(
            instanceChangesAndEvents,
            stamp,
            preconditions,
            snapshotProcessStateVersion,
            idempotencyKey,
            callerResult,
            (eventType, dataElement) =>
            {
                InstanceEvent instanceEvent = instanceEventService.BuildInstanceEvent(
                    eventType,
                    instance,
                    dataElement
                );
                instanceEvent.ProcessInfo = instanceChangesAndEvents.ProcessStateForEvents;
                return instanceEvent;
            }
        );

        foreach (PlannedDataElementCreation plannedCreate in plan.CreateDataElements)
        {
            InstanceMutationCreateDataElement create = plannedCreate.Create;
            if (!stagedByPartName.TryGetValue(create.ContentPartName, out StagedFileContent staged))
            {
                throw new InvalidOperationException(
                    $"Invariant violation: expected staged content for part '{create.ContentPartName}' but none was found."
                );
            }

            DataElementInternal dataElement = new()
            {
                Id = plannedCreate.DataElementId,
                InstanceGuid = instance.Id,
                DataType = create.DataType,
                ContentType = FirstNonEmpty(create.ContentType, staged.ContentType),
                CreatedBy = stamp.LastChangedBy,
                Created = stamp.LastChanged,
                Filename = FirstNonEmpty(create.Filename, staged.FileName),
                Size = staged.Size,
                Refs = create.Refs,
                BlobStoragePath = staged.BlobStoragePath,
                FileScanResult = plannedCreate.DataType.EnableFileScan
                    ? FileScanResult.Pending
                    : FileScanResult.NotApplicable,
                Locked = create.Locked ?? false,
                IsRead = User.GetOrg() != instance.Org,
                References = CreateGeneratedFromTaskReferences(create.GeneratedFromTask),
                Metadata = create.Metadata,
                UserDefinedMetadata = create.UserDefinedMetadata,
                Tags = create.Tags,
                BlobVersionId = staged.BlobVersionId,
            };

            builder.AddDataElementCreation(
                dataElement,
                plannedCreate.DataType,
                staged.BlobTimestamp
            );
        }

        foreach (PlannedDataElementUpdate plannedUpdate in plan.UpdateDataElements)
        {
            if (plannedUpdate.HasContentUpdate)
            {
                AddDataElementContentUpdate(plannedUpdate, stagedByPartName, instance, builder);
            }
            else
            {
                builder.AddDataElementMetadataUpdate(
                    new DataElementUpdate(
                        plannedUpdate.Update.DataElementId,
                        plannedUpdate.Changes,
                        plannedUpdate.ExpectedCurrentBlobVersion,
                        IgnoreLock: plannedUpdate.DataType.IsTaskBound()
                            || plannedUpdate.Update.Locked == false
                    )
                );
            }
        }

        foreach (PlannedDataElementDeletion plannedDelete in plan.DeleteDataElements)
        {
            builder.AddDataElementDeletion(plannedDelete.ExistingDataElement);
        }

        return builder.Build();
    }

    private ActionResult<InstanceMutationResponse> BuildMutationResponse(
        InstanceInternal updatedInstanceInternal,
        IReadOnlyList<string> createdDataElementIds,
        string callerResult,
        bool replayed
    )
    {
        Instance updatedInstance = updatedInstanceInternal.ToApiModel();
        updatedInstance.SetPlatformSelfLinks($"{generalSettings.Value.Hostname}/storage/api/v1/");
        VersionPreconditionHelper.WriteVersionResponseHeaders(Response, updatedInstanceInternal);

        return Ok(
            new InstanceMutationResponse
            {
                Instance = updatedInstance,
                CreatedDataElementIds = [.. createdDataElementIds],
                Replayed = replayed,
                CallerResult = callerResult,
            }
        );
    }

    private async Task<(
        InstanceMutationRequest Request,
        MultipartReader Reader,
        ProblemDetails Problem
    )> ReadMutationRequestEnvelope(CancellationToken cancellationToken)
    {
        MultipartReader multipartReader = null;
        using MemoryStream mutationJsonStream = new();

        if (MultipartRequestHelper.IsMultipartContentType(Request.ContentType))
        {
            string boundary;
            try
            {
                boundary = MultipartRequestHelper.GetBoundary(
                    MediaTypeHeaderValue.Parse(Request.ContentType),
                    _defaultFormOptions.MultipartBoundaryLengthLimit
                );
            }
            catch (InvalidDataException exception)
            {
                return (null, null, InvalidMultipartBody(exception.Message));
            }

            multipartReader = new MultipartReader(boundary, Request.Body);
            MultipartSection section = await multipartReader.ReadNextSectionAsync(
                cancellationToken
            );
            if (
                section is null
                || !ContentDispositionHeaderValue.TryParse(
                    section.ContentDisposition,
                    out ContentDispositionHeaderValue contentDisposition
                )
                || !MultipartRequestHelper.HasFormDataContentDisposition(contentDisposition)
                || HeaderUtilities.RemoveQuotes(contentDisposition.Name).Value != "mutation"
            )
            {
                return (
                    null,
                    null,
                    InvalidMultipartBody(
                        "Multipart aggregate mutation requests must start with a 'mutation' JSON field."
                    )
                );
            }

            if (
                !await TryReadBodyWithinLimitAsync(
                    section.Body,
                    mutationJsonStream,
                    _maxMutationJsonSize,
                    cancellationToken
                )
            )
            {
                return (
                    null,
                    null,
                    InvalidMutationRequest("Mutation JSON exceeds maximum allowed size.")
                );
            }
        }
        else if (
            Request.ContentType?.StartsWith("application/json", StringComparison.OrdinalIgnoreCase)
            == true
        )
        {
            if (
                !await TryReadBodyWithinLimitAsync(
                    Request.Body,
                    mutationJsonStream,
                    _maxMutationJsonSize,
                    cancellationToken
                )
            )
            {
                return (
                    null,
                    null,
                    InvalidMutationRequest("Mutation JSON exceeds maximum allowed size.")
                );
            }
        }
        else
        {
            return (
                null,
                null,
                InvalidMutationRequest(
                    "Aggregate mutation requests must be application/json or multipart/form-data."
                )
            );
        }

        try
        {
            mutationJsonStream.Position = 0;
            using var jsonReader = new JsonTextReader(new StreamReader(mutationJsonStream));
            JsonSerializer serializer = new() { CheckAdditionalContent = true };
            InstanceMutationRequest request = serializer.Deserialize<InstanceMutationRequest>(
                jsonReader
            );
            return request is null
                ? (null, null, InvalidMutationRequest("The mutation request body is required."))
                : (request, multipartReader, null);
        }
        catch (JsonException exception)
        {
            return (
                null,
                null,
                InvalidMutationRequest(
                    $"Unable to parse mutation request JSON: {exception.Message}"
                )
            );
        }
    }

    private static async Task<bool> TryReadBodyWithinLimitAsync(
        Stream source,
        MemoryStream destination,
        int limit,
        CancellationToken cancellationToken
    )
    {
        byte[] buffer = new byte[81920];
        int totalBytes = 0;
        int bytesRead;
        while ((bytesRead = await source.ReadAsync(buffer, cancellationToken)) > 0)
        {
            if (totalBytes + bytesRead > limit)
            {
                return false;
            }

            await destination.WriteAsync(buffer.AsMemory(0, bytesRead), cancellationToken);
            totalBytes += bytesRead;
        }

        return true;
    }

    private async Task<(
        Dictionary<string, StagedFileContent> Staged,
        ProblemDetails Problem
    )> StreamFilePartsAndStageBlobs(
        MultipartReader reader,
        DataElementMutationPlan plan,
        InstanceInternal instance,
        Application application,
        List<StagedBlob> stagedBlobs,
        CancellationToken cancellationToken
    )
    {
        Dictionary<string, StagedFileContent> staged = new(StringComparer.Ordinal);

        MultipartSection section;
        try
        {
            while ((section = await reader.ReadNextSectionAsync(cancellationToken)) is not null)
            {
                if (
                    !ContentDispositionHeaderValue.TryParse(
                        section.ContentDisposition,
                        out ContentDispositionHeaderValue contentDisposition
                    )
                )
                {
                    return (
                        null,
                        InvalidMultipartBody(
                            "Multipart section is missing a Content-Disposition header."
                        )
                    );
                }

                string name = HeaderUtilities.RemoveQuotes(contentDisposition.Name).Value;
                if (string.IsNullOrEmpty(name))
                {
                    return (
                        null,
                        InvalidMultipartBody(
                            "Multipart section Content-Disposition is missing a name."
                        )
                    );
                }

                if (name == "mutation")
                {
                    return (
                        null,
                        InvalidMultipartBody(
                            "Multipart aggregate mutation requests must contain only one 'mutation' field."
                        )
                    );
                }

                if (!plan.ExpectedFileParts.TryGetValue(name, out ExpectedFilePart expected))
                {
                    return (null, InvalidMultipartBody($"Unexpected multipart part '{name}'."));
                }

                if (staged.ContainsKey(name))
                {
                    return (
                        null,
                        InvalidMultipartBody(
                            $"Multipart file part name '{name}' was supplied more than once."
                        )
                    );
                }

                (
                    string blobVersionId,
                    string blobStoragePath,
                    long size,
                    DateTimeOffset blobTimestamp,
                    ProblemDetails stageProblem
                ) = await StageBlob(
                    instance,
                    application,
                    expected.TargetDataElementId,
                    section.Body,
                    stagedBlobs,
                    cancellationToken
                );
                if (stageProblem is not null)
                {
                    return (null, stageProblem);
                }

                string fileName = HttpUtility.UrlDecode(contentDisposition.GetFilename());
                staged[name] = new StagedFileContent(
                    blobVersionId,
                    blobStoragePath,
                    size,
                    blobTimestamp,
                    section.ContentType,
                    fileName
                );
            }
        }
        catch (InvalidDataException exception)
        {
            return (null, InvalidMultipartBody($"Malformed multipart body: {exception.Message}"));
        }
        catch (IOException exception)
        {
            // Streaming interleaves reading the request body with writing to blob storage, but
            // the blob SDK wraps its own failures in RequestFailedException (propagated as 500),
            // so an IOException here comes from reading the client's request body.
            return (
                null,
                InvalidMultipartBody($"Error reading multipart body: {exception.Message}")
            );
        }

        foreach (
            string partName in plan.ExpectedFileParts.Keys.Where(partName =>
                !staged.ContainsKey(partName)
            )
        )
        {
            return (
                null,
                InvalidMultipartBody($"No multipart file part named '{partName}' was supplied.")
            );
        }

        return (staged, null);
    }

    private static bool HasMutationOperations(InstanceMutationRequest request) =>
        request.CreateDataElements?.Count > 0
        || request.UpdateDataElements?.Count > 0
        || request.DeleteDataElements?.Count > 0
        || request.DeleteInstance is not null
        || request.DataValues?.Count > 0
        || request.PresentationTexts?.Count > 0
        || request.AddCompleteConfirmation
        || request.Substatus is not null
        || request.ProcessState?.State is not null
        || request.ProcessState?.Events?.Count > 0
        || request.CallerResult is not null;

    private static ProblemDetails ValidateMutationRequest(
        InstanceMutationRequest request,
        VersionPreconditions preconditions,
        Guid? idempotencyKey,
        int instanceOwnerPartyId,
        Guid instanceGuid
    )
    {
        if (!HasMutationOperations(request) && idempotencyKey is null)
        {
            return InvalidMutationRequest(
                "The mutation request must contain at least one operation."
            );
        }

        return ValidateDeleteInstanceRequest(request, preconditions, idempotencyKey)
            ?? ValidateProcessStateRequest(request)
            ?? ValidateSubstatus(request)
            ?? ValidateCallerResult(request, idempotencyKey)
            ?? ValidateAndInitializeInstanceEvents(request, instanceOwnerPartyId, instanceGuid);
    }

    private static ProblemDetails ValidateDeleteInstanceRequest(
        InstanceMutationRequest request,
        VersionPreconditions preconditions,
        Guid? idempotencyKey
    )
    {
        if (request.DeleteInstance is null)
        {
            return null;
        }

        if (!request.DeleteInstance.Hard)
        {
            return InvalidMutationRequest("deleteInstance.hard must be true.");
        }

        bool hasUnrelatedMutationOperations =
            request.CreateDataElements?.Count > 0
            || request.UpdateDataElements?.Count > 0
            || request.DataValues?.Count > 0
            || request.PresentationTexts?.Count > 0
            || request.AddCompleteConfirmation
            || request.Substatus is not null;
        bool isStandaloneDelete =
            !hasUnrelatedMutationOperations
            && request.DeleteDataElements?.Count is not > 0
            && request.ProcessState?.State is null
            && request.ProcessState?.Events?.Count is not > 0
            && request.ExpectedProcessStatus is null or ProcessStatus.Idle;
        bool isTerminalWorkflowDelete =
            !hasUnrelatedMutationOperations
            && IsTerminalWorkflowDeleteInstanceRequest(request, preconditions, idempotencyKey);
        if (!isStandaloneDelete && !isTerminalWorkflowDelete)
        {
            return InvalidMutationRequest(
                "deleteInstance cannot be combined with other aggregate mutation operations."
            );
        }

        return null;
    }

    private static ProblemDetails ValidateSubstatus(InstanceMutationRequest request)
    {
        if (request.Substatus is not null && string.IsNullOrEmpty(request.Substatus.Label))
        {
            return InvalidMutationRequest("substatus.label is required.");
        }

        return null;
    }

    private static ProblemDetails ValidateCallerResult(
        InstanceMutationRequest request,
        Guid? idempotencyKey
    )
    {
        if (request.CallerResult is null)
        {
            return null;
        }

        if (idempotencyKey is null)
        {
            return InvalidMutationRequest(
                $"callerResult requires {StorageHeaders.IdempotencyKey}."
            );
        }

        if (request.CallerResult.Length is 0 or > _maxCallerResultLength)
        {
            return InvalidMutationRequest(
                $"callerResult must be 1 to {_maxCallerResultLength} characters long."
            );
        }

        // PostgreSQL text cannot hold a NUL character.
        if (request.CallerResult.Contains('\0'))
        {
            return InvalidMutationRequest("callerResult must not contain a NUL character.");
        }

        return null;
    }

    private static bool IsTerminalWorkflowDeleteInstanceRequest(
        InstanceMutationRequest request,
        VersionPreconditions preconditions,
        Guid? idempotencyKey
    )
    {
        // The process-ending workflow save is the only mixed hard-delete mutation. Its ended
        // process state, status handoff, version fences, and retry identity make it distinct
        // from an ordinary client combining deletion with unrelated aggregate operations.
        ProcessState processState = request.ProcessState?.State;
        return processState?.Ended is not null
            && processState.CurrentTask is null
            && !string.IsNullOrWhiteSpace(processState.EndEvent)
            && processState.Status == ProcessStatus.Idle
            && request.ExpectedProcessStatus == ProcessStatus.Processing
            && preconditions.InstanceVersion is not null
            && preconditions.ProcessStateVersion is not null
            && idempotencyKey is not null;
    }

    private static ProblemDetails ValidateProcessStateRequest(InstanceMutationRequest request)
    {
        if (
            request.ProcessState?.State is not null
            && (
                request.CreateDataElements?.Count > 0
                || request.UpdateDataElements?.Count > 0
                || request.DeleteDataElements?.Count > 0
            )
        )
        {
            return InvalidMutationRequest(
                "processState.state cannot be combined with data element creates, updates or deletes."
            );
        }

        return null;
    }

    private async Task<ProblemDetails> AuthorizeDeleteInstanceMutation(
        InstanceMutationRequest request,
        InstanceInternal instance
    )
    {
        if (request.DeleteInstance is null)
        {
            return null;
        }

        return await authorizationService.AuthorizeInstanceRequest(
            instance,
            AuthorizationActions.Delete,
            syncAdapterBypass: true
        );
    }

    private async Task<ProblemDetails> AuthorizeCompleteConfirmationMutation(
        InstanceMutationRequest request,
        InstanceInternal instance
    )
    {
        if (!request.AddCompleteConfirmation)
        {
            return null;
        }

        if (User.GetOrg() is null)
        {
            return AuthorizationProblems.Forbidden();
        }

        return await authorizationService.AuthorizeInstanceRequest(
            instance,
            AuthorizationActions.Complete
        );
    }

    private static (Guid? IdempotencyKey, ProblemDetails Problem) TryReadMutationIdempotencyKey(
        string idempotencyKeyHeader,
        VersionPreconditions preconditions
    )
    {
        if (string.IsNullOrWhiteSpace(idempotencyKeyHeader))
        {
            return (null, null);
        }

        if (!Guid.TryParse(idempotencyKeyHeader, out Guid parsedIdempotencyKey))
        {
            return (
                null,
                InvalidMutationRequest($"{StorageHeaders.IdempotencyKey} must be a valid GUID.")
            );
        }

        if (preconditions.InstanceVersion is null)
        {
            return (
                null,
                InvalidMutationRequest(
                    $"{StorageHeaders.IdempotencyKey} requires {StorageHeaders.IfInstanceVersionMatch}."
                )
            );
        }

        return (parsedIdempotencyKey, null);
    }

    private static void NormalizeEmptyValuesAsRemovals(Dictionary<string, string> values)
    {
        if (values is null)
        {
            return;
        }

        foreach (
            string key in values
                .Where(entry => string.IsNullOrEmpty(entry.Value))
                .Select(entry => entry.Key)
                .ToList()
        )
        {
            values[key] = null;
        }
    }

    private async Task CleanupStagedBlobs(List<StagedBlob> stagedBlobs)
    {
        foreach (StagedBlob stagedBlob in stagedBlobs)
        {
            await DataService.DeleteAllocatedBlobVersion(
                blobRepository,
                dataRepository,
                stagedBlob.Org,
                stagedBlob.DataElementId,
                stagedBlob.BlobStoragePath,
                stagedBlob.BlobVersionId,
                stagedBlob.StorageAccountNumber
            );
        }
    }

    private async Task<(
        string BlobVersionId,
        string BlobStoragePath,
        long Size,
        DateTimeOffset BlobTimestamp,
        ProblemDetails Problem
    )> StageBlob(
        InstanceInternal instance,
        Application application,
        Guid dataElementId,
        Stream content,
        List<StagedBlob> stagedBlobs,
        CancellationToken cancellationToken
    )
    {
        string blobVersionId = await dataRepository.CreateBlobVersionId(
            instance.Id,
            dataElementId,
            instance.AppId,
            instance.Org,
            application.StorageAccountNumber,
            cancellationToken
        );
        string versionedBlobStoragePath = DataElementHelper.GetVersionedBlobPath(
            instance.AppId,
            instance.Id,
            blobVersionId
        );

        try
        {
            (long blobSize, DateTimeOffset blobTimestamp) = await blobRepository.WriteBlob(
                instance.Org,
                content,
                versionedBlobStoragePath,
                application.StorageAccountNumber
            );

            if (blobSize == 0)
            {
                await DataService.DeleteAllocatedBlobVersion(
                    blobRepository,
                    dataRepository,
                    instance.Org,
                    dataElementId,
                    versionedBlobStoragePath,
                    blobVersionId,
                    application.StorageAccountNumber
                );
                return (null, null, 0, default, InstanceProblems.EmptyFile());
            }

            stagedBlobs.Add(
                new StagedBlob(
                    instance.Org,
                    dataElementId,
                    blobVersionId,
                    versionedBlobStoragePath,
                    application.StorageAccountNumber
                )
            );
            return (blobVersionId, versionedBlobStoragePath, blobSize, blobTimestamp, null);
        }
        catch
        {
            await DataService.DeleteAllocatedBlobVersion(
                blobRepository,
                dataRepository,
                instance.Org,
                dataElementId,
                versionedBlobStoragePath,
                blobVersionId,
                application.StorageAccountNumber
            );
            throw;
        }
    }

    private static InstanceMutationDataElementChanges BuildMetadataChanges(
        InstanceMutationUpdateDataElement update
    )
    {
        return new InstanceMutationDataElementChanges
        {
            ContentType = update.ContentType is null
                ? default
                : Change<string>.Set(update.ContentType),
            Filename = update.Filename is null ? default : Change<string>.Set(update.Filename),
            Refs = update.Refs is null ? default : Change<IReadOnlyList<Guid>>.Set(update.Refs),
            References = update.GeneratedFromTask is null
                ? default
                : Change<IReadOnlyList<Reference>>.Set(
                    CreateGeneratedFromTaskReferences(update.GeneratedFromTask)
                ),
            Metadata = update.Metadata is null
                ? default
                : Change<IReadOnlyList<KeyValueEntry>>.Set(update.Metadata),
            UserDefinedMetadata = update.UserDefinedMetadata is null
                ? default
                : Change<IReadOnlyList<KeyValueEntry>>.Set(update.UserDefinedMetadata),
            Tags = update.Tags is null ? default : Change<IReadOnlyList<string>>.Set(update.Tags),
            Locked = update.Locked,
        };
    }

    private static (Guid? BlobVersion, ProblemDetails Problem) TryParseExpectedBlobVersion(
        string expectedCurrentBlobVersion
    )
    {
        if (string.IsNullOrWhiteSpace(expectedCurrentBlobVersion))
        {
            return (null, null);
        }

        string blobVersionId = expectedCurrentBlobVersion.Trim();
        if (!BlobVersionId.TryDecode(blobVersionId, out Guid blobVersion))
        {
            return (
                null,
                InvalidMutationRequest(
                    "expectedCurrentBlobVersion must identify a blob version id."
                )
            );
        }

        return (blobVersion, null);
    }

    private static DataElementInternal CloneDataElementForScan(
        DataElementInternal dataElement,
        StagedFileContent staged,
        string contentType,
        string filename,
        FileScanResult fileScanResult
    )
    {
        DataElementInternal clone =
            System.Text.Json.JsonSerializer.Deserialize<DataElementInternal>(
                System.Text.Json.JsonSerializer.Serialize(dataElement)
            );
        clone.BlobStoragePath = staged.BlobStoragePath;
        clone.BlobVersionId = staged.BlobVersionId;
        clone.ContentType = contentType;
        clone.Filename = filename;
        clone.Size = staged.Size;
        clone.FileScanResult = fileScanResult;
        return clone;
    }

    private static string FirstNonEmpty(string primary, string fallback) =>
        string.IsNullOrEmpty(primary) ? fallback : primary;

    private static List<Reference> CreateGeneratedFromTaskReferences(string generatedFromTask)
    {
        if (string.IsNullOrEmpty(generatedFromTask))
        {
            return [];
        }

        return
        [
            new Reference
            {
                Relation = RelationType.GeneratedFrom,
                Value = generatedFromTask,
                ValueType = ReferenceType.Task,
            },
        ];
    }

    private async Task<(Application Application, ProblemDetails Problem)> GetApplicationAsync(
        string appId,
        string org,
        CancellationToken cancellationToken = default
    )
    {
        Application application = await applicationRepository.FindOne(
            appId,
            org,
            cancellationToken
        );

        return application is null
            ? (null, InstanceProblems.ApplicationNotFound(appId))
            : (application, null);
    }

    private static (DataType DataType, ProblemDetails Problem) GetDataType(
        Application application,
        string dataTypeId
    )
    {
        DataType dataTypeDefinition = application.DataTypes.FirstOrDefault(e => e.Id == dataTypeId);

        return dataTypeDefinition is null
            ? (null, InstanceProblems.DataTypeNotDeclared())
            : (dataTypeDefinition, null);
    }

    private static ProblemDetails InvalidMutationRequest(string detail) =>
        new()
        {
            Status = StatusCodes.Status400BadRequest,
            Type = "invalid_mutation_request",
            Title = "Invalid mutation request",
            Detail = detail,
        };

    private static ProblemDetails InvalidMultipartBody(string detail) =>
        new()
        {
            Status = StatusCodes.Status400BadRequest,
            Type = "invalid_multipart_body",
            Title = "Invalid multipart body",
            Detail = detail,
        };

    private sealed record StagedBlob(
        string Org,
        Guid DataElementId,
        string BlobVersionId,
        string BlobStoragePath,
        int? StorageAccountNumber
    );

    private sealed class DataElementMutationPlan
    {
        public Dictionary<string, ExpectedFilePart> ExpectedFileParts { get; } =
            new(StringComparer.Ordinal);

        public List<PlannedDataElementCreation> CreateDataElements { get; } = [];

        public List<PlannedDataElementUpdate> UpdateDataElements { get; } = [];

        public List<PlannedDataElementDeletion> DeleteDataElements { get; } = [];
    }

    private sealed record PlannedDataElementCreation(
        InstanceMutationCreateDataElement Create,
        Guid DataElementId,
        DataType DataType
    );

    private sealed record PlannedDataElementUpdate(
        InstanceMutationUpdateDataElement Update,
        DataElementInternal ExistingDataElement,
        DataType DataType,
        InstanceMutationDataElementChanges Changes,
        Guid? ExpectedCurrentBlobVersion,
        bool HasContentUpdate
    );

    private sealed record ExpectedFilePart(Guid TargetDataElementId);

    private sealed record StagedFileContent(
        string BlobVersionId,
        string BlobStoragePath,
        long Size,
        DateTimeOffset BlobTimestamp,
        string ContentType,
        string FileName
    );

    private sealed record PlannedDataElementDeletion(DataElementInternal ExistingDataElement);

    private sealed record PreparedMutation(
        InstanceMutationCommit Commit,
        IReadOnlyList<FileScanCandidate> FileScanCandidates,
        IReadOnlyList<DataElementInternal> DataElementsForBlobCleanup
    );

    private sealed record AppliedMutation(
        PreparedMutation PreparedMutation,
        InstanceMutationApplyResult ApplyResult
    );

    private sealed record InstanceChangesAndEvents(
        InstanceMutationChanges Changes,
        ProcessState ProcessStateForEvents,
        List<InstanceEvent> InstanceEvents
    );

    private sealed class PreparedMutationBuilder(
        InstanceChangesAndEvents instanceChangesAndEvents,
        InstanceMutationStamp stamp,
        VersionPreconditions preconditions,
        int snapshotProcessStateVersion,
        Guid? idempotencyKey,
        string callerResult,
        Func<InstanceEventType, DataElementInternal, InstanceEvent> buildInstanceEvent
    )
    {
        private readonly List<DataElementCreation> _createDataElements = [];

        private readonly List<DataElementUpdate> _updateDataElements = [];

        private readonly List<DataElementDeletion> _deleteDataElements = [];

        private readonly List<FileScanCandidate> _fileScanCandidates = [];

        private readonly List<(
            InstanceEventType EventType,
            DataElementInternal DataElement
        )> _pendingDataElementEvents = [];

        private readonly List<DataElementInternal> _dataElementsForBlobCleanup = [];

        public void AddDataElementCreation(
            DataElementInternal dataElement,
            DataType dataType,
            DateTimeOffset blobTimestamp
        )
        {
            _createDataElements.Add(
                new DataElementCreation(
                    dataElement,
                    BlobVersionId.Decode(dataElement.BlobVersionId)
                )
            );
            _fileScanCandidates.Add(new FileScanCandidate(dataElement, dataType, blobTimestamp));
            _pendingDataElementEvents.Add((InstanceEventType.Created, dataElement));
        }

        public void AddDataElementMetadataUpdate(DataElementUpdate update) =>
            _updateDataElements.Add(update);

        public void AddDataElementContentUpdate(
            DataElementUpdate update,
            DataElementInternal dataElement,
            DataType dataType,
            DateTimeOffset blobTimestamp
        )
        {
            _updateDataElements.Add(update);
            _fileScanCandidates.Add(new FileScanCandidate(dataElement, dataType, blobTimestamp));
            _pendingDataElementEvents.Add((InstanceEventType.Saved, dataElement));
        }

        public void AddDataElementDeletion(DataElementInternal dataElement)
        {
            _deleteDataElements.Add(new DataElementDeletion(dataElement.Id, IgnoreLock: true));
            _pendingDataElementEvents.Add((InstanceEventType.Deleted, dataElement));
            _dataElementsForBlobCleanup.Add(dataElement);
        }

        public PreparedMutation Build()
        {
            List<InstanceEvent> instanceEvents = [.. instanceChangesAndEvents.InstanceEvents];
            foreach (
                (
                    InstanceEventType eventType,
                    DataElementInternal dataElement
                ) in _pendingDataElementEvents
            )
            {
                instanceEvents.Add(buildInstanceEvent(eventType, dataElement));
            }

            InstanceMutationCommit commit = new()
            {
                Stamp = stamp,
                CreateDataElements = _createDataElements,
                UpdateDataElements = _updateDataElements,
                DeleteDataElements = _deleteDataElements,
                InstanceChanges = instanceChangesAndEvents.Changes,
                ExpectedInstanceVersion = preconditions.InstanceVersion,
                ExpectedProcessStateVersion = snapshotProcessStateVersion,
                InstanceEvents = instanceEvents,
                IdempotencyKey = idempotencyKey,
                CallerResult = callerResult,
            };

            return new PreparedMutation(
                commit,
                [.. _fileScanCandidates],
                [.. _dataElementsForBlobCleanup]
            );
        }
    }

    private sealed record FileScanCandidate(
        DataElementInternal DataElement,
        DataType DataType,
        DateTimeOffset BlobTimestamp
    );
}
