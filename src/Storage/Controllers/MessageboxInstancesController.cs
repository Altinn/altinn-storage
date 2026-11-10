using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Altinn.Platform.Storage.Authorization;
using Altinn.Platform.Storage.Helpers;
using Altinn.Platform.Storage.Interface.Enums;
using Altinn.Platform.Storage.Interface.Models;
using Altinn.Platform.Storage.Models;
using Altinn.Platform.Storage.OpenApi;
using Altinn.Platform.Storage.Repository;
using Altinn.Platform.Storage.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Altinn.Platform.Storage.Controllers;

/// <summary>
/// Implements the message box endpoints that were built for the Altinn 2 message box.
/// </summary>
/// <remarks>
/// The Dialogporten adapter is the known consumer: it calls the DELETE endpoint when a dialog is deleted.
/// Check its use before changing or removing these endpoints.
/// </remarks>
[Route("storage/api/v1/sbl/instances")]
[ApiController]
[ExcludeFromPublicStorageApi]
public class MessageBoxInstancesController : StorageControllerBase
{
    private readonly IInstanceRepository _instanceRepository;
    private readonly IInstanceEventRepository _instanceEventRepository;
    private readonly ITextRepository _textRepository;
    private readonly IApplicationRepository _applicationRepository;
    private readonly IAuthorization _authorizationService;
    private readonly IApplicationService _applicationService;

    /// <summary>
    /// Initializes a new instance of the <see cref="MessageBoxInstancesController"/> class
    /// </summary>
    /// <param name="instanceRepository">the instance repository handler</param>
    /// <param name="instanceEventRepository">the instance event repository handler</param>
    /// <param name="textRepository">the text repository handler</param>
    /// <param name="applicationRepository">the application repository handler</param>
    /// <param name="authorizationService">the authorization service</param>
    /// <param name="applicationService">the application service</param>
    public MessageBoxInstancesController(
        IInstanceRepository instanceRepository,
        IInstanceEventRepository instanceEventRepository,
        ITextRepository textRepository,
        IApplicationRepository applicationRepository,
        IAuthorization authorizationService,
        IApplicationService applicationService
    )
    {
        _instanceRepository = instanceRepository;
        _instanceEventRepository = instanceEventRepository;
        _textRepository = textRepository;
        _applicationRepository = applicationRepository;
        _authorizationService = authorizationService;
        _applicationService = applicationService;
    }

    /// <summary>
    /// Gets all instances in a given state for a given instance owner.
    /// </summary>
    /// <param name="instanceOwnerPartyId">the instance owner id</param>
    /// <param name="instanceGuid">the instance guid</param>
    /// <param name="language"> language id en, nb, nn-NO"</param>
    /// <param name="cancellationToken">CancellationToken</param>
    /// <returns>list of instances</returns>
    [Authorize]
    [HttpGet("{instanceOwnerPartyId:int}/{instanceGuid:guid}")]
    [ProducesResponseType<MessageBoxInstance>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(
        StatusCodes.Status404NotFound,
        "application/problem+json"
    )]
    [ProducesResponseType<ProblemDetails>(
        StatusCodes.Status403Forbidden,
        "application/problem+json"
    )]
    [ProducesResponseType<ProblemDetails>(
        StatusCodes.Status503ServiceUnavailable,
        "application/problem+json"
    )]
    public async Task<ActionResult> GetMessageBoxInstance(
        int instanceOwnerPartyId,
        Guid instanceGuid,
        [FromQuery] string? language,
        CancellationToken cancellationToken
    )
    {
        string[] acceptedLanguages = { "en", "nb", "nn" };
        string languageId = "nb";

        if (language != null && acceptedLanguages.Contains(language.ToLower()))
        {
            languageId = language;
        }

        InstanceInternal? instance = await _instanceRepository.GetOne(
            instanceGuid,
            false,
            cancellationToken
        );

        if (instance == null)
        {
            return Problem(
                InstanceProblems.InstanceNotFound($"Could not find instance {instanceGuid}")
            );
        }

        bool includeInstantiate = false;
        if (instance.Status.IsArchived)
        {
            var application = await _applicationRepository.FindOne(
                instance.AppId,
                instance.AppId.Split("/")[0],
                cancellationToken
            );
            includeInstantiate = application?.CopyInstanceSettings?.Enabled == true;
        }

        (List<MessageBoxInstance>? authorizedInstanceList, ProblemDetails? authorizationProblem) =
            await _authorizationService.AuthorizeMessageBoxInstances(
                [instance],
                includeInstantiate,
                unavailableWhenUndecided: true
            );
        if (authorizedInstanceList is null)
        {
            return Problem(authorizationProblem!);
        }

        if (authorizedInstanceList.Count <= 0)
        {
            return Problem(AuthorizationProblems.Forbidden());
        }

        MessageBoxInstance authorizedInstance = authorizedInstanceList[0];

        // get app texts and exchange all text keys.
        List<TextResource> texts = await _textRepository.Get(
            new List<string> { instance.AppId },
            languageId
        );
        InstanceHelper.ReplaceTextKeys(
            new List<MessageBoxInstance> { authorizedInstance },
            texts,
            languageId
        );

        return Ok(authorizedInstance);
    }

    /// <summary>
    /// Gets all instances in a given state for a given instance owner.
    /// </summary>
    /// <param name="instanceOwnerPartyId">the instance owner id</param>
    /// <param name="instanceGuid">the instance guid</param>
    /// <returns>list of instances</returns>
    [Authorize]
    [HttpGet("{instanceOwnerPartyId:int}/{instanceGuid:guid}/events")]
    [ProducesResponseType<List<SblInstanceEvent>>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(
        StatusCodes.Status404NotFound,
        "application/problem+json"
    )]
    [ProducesResponseType<ProblemDetails>(
        StatusCodes.Status403Forbidden,
        "application/problem+json"
    )]
    [ProducesResponseType<ProblemDetails>(
        StatusCodes.Status503ServiceUnavailable,
        "application/problem+json"
    )]
    public async Task<ActionResult> GetMessageBoxInstanceEvents(
        [FromRoute] int instanceOwnerPartyId,
        [FromRoute] Guid instanceGuid
    )
    {
        (_, ProblemDetails? problem) = await _authorizationService.GetAuthorizedInstance(
            instanceOwnerPartyId,
            instanceGuid,
            AuthorizationActions.Read,
            includeElements: false,
            CancellationToken.None,
            syncAdapterBypass: true
        );
        if (problem is not null)
        {
            return Problem(problem);
        }

        string[] eventTypes =
        {
            InstanceEventType.Created.ToString(),
            InstanceEventType.Deleted.ToString(),
            InstanceEventType.Saved.ToString(),
            InstanceEventType.Submited.ToString(),
            InstanceEventType.Undeleted.ToString(),
            InstanceEventType.SubstatusUpdated.ToString(),
            InstanceEventType.Signed.ToString(),
            InstanceEventType.SentToSign.ToString(),
            InstanceEventType.SentToPayment.ToString(),
            InstanceEventType.SentToSendIn.ToString(),
            InstanceEventType.SentToFormFill.ToString(),
            InstanceEventType.InstanceForwarded.ToString(),
            InstanceEventType.InstanceRightRevoked.ToString(),
            InstanceEventType.NotificationSentSms.ToString(),
            InstanceEventType.MessageArchived.ToString(),
            InstanceEventType.MessageRead.ToString(),
        };

        List<InstanceEvent> allInstanceEvents = await _instanceEventRepository.ListInstanceEvents(
            instanceGuid,
            eventTypes,
            null,
            null
        );

        List<InstanceEvent> filteredInstanceEvents = InstanceEventHelper.RemoveDuplicateEvents(
            allInstanceEvents
        );

        return Ok(InstanceHelper.ConvertToSBLInstanceEvent(filteredInstanceEvents));
    }

    /// <summary>
    /// Marks an instance for deletion in storage.
    /// </summary>
    /// <param name="instanceGuid">instance id</param>
    /// <param name="instanceOwnerPartyId">instance owner</param>
    /// <param name="hard">if true is marked for hard delete.</param>
    /// <param name="cancellationToken">CancellationToken</param>
    /// <returns>true if instance was successfully deleted</returns>
    /// DELETE /instances/{instanceId}?instanceOwnerPartyId={instanceOwnerPartyId}?hard={bool}
    [Authorize]
    [HttpDelete("{instanceOwnerPartyId:int}/{instanceGuid:guid}")]
    [ProducesResponseType<bool>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(
        StatusCodes.Status409Conflict,
        "application/problem+json"
    )]
    [ProducesResponseType<ProblemDetails>(
        StatusCodes.Status404NotFound,
        "application/problem+json"
    )]
    [ProducesResponseType<ProblemDetails>(
        StatusCodes.Status403Forbidden,
        "application/problem+json"
    )]
    [ProducesResponseType<ProblemDetails>(
        StatusCodes.Status503ServiceUnavailable,
        "application/problem+json"
    )]
    public async Task<ActionResult> Delete(
        Guid instanceGuid,
        int instanceOwnerPartyId,
        bool hard,
        CancellationToken cancellationToken
    )
    {
        (InstanceInternal? instance, ProblemDetails? problem) =
            await _authorizationService.GetAuthorizedInstance(
                instanceOwnerPartyId,
                instanceGuid,
                AuthorizationActions.Delete,
                includeElements: false,
                cancellationToken,
                syncAdapterBypass: true
            );
        if (instance is null)
        {
            return Problem(problem!);
        }

        instance.Status ??= new InstanceStatus();

        (Application appInfo, ProblemDetails appInfoProblem) =
            await _applicationService.GetApplicationOrErrorAsync(instance.AppId);

        if (appInfoProblem is not null)
        {
            return Problem(appInfoProblem);
        }

        if (InstanceHelper.IsPreventedFromDeletion(instance.Status, appInfo))
        {
            return Problem(AuthorizationProblems.DeletionPrevented());
        }

        DateTime now = DateTime.UtcNow;

        List<string> updateProperties = [];
        updateProperties.Add(nameof(instance.Status));
        updateProperties.Add(nameof(instance.Status.IsSoftDeleted));
        updateProperties.Add(nameof(instance.Status.SoftDeleted));
        if (hard)
        {
            instance.Status.IsHardDeleted = true;
            instance.Status.IsSoftDeleted = true;
            instance.Status.HardDeleted = now;
            instance.Status.SoftDeleted ??= now;
            updateProperties.Add(nameof(instance.Status.IsHardDeleted));
            updateProperties.Add(nameof(instance.Status.HardDeleted));
        }
        else
        {
            instance.Status.IsSoftDeleted = true;
            instance.Status.SoftDeleted = now;
        }

        instance.LastChangedBy = User.GetUserOrOrgNo();
        instance.LastChanged = now;
        updateProperties.Add(nameof(instance.LastChanged));
        updateProperties.Add(nameof(instance.LastChangedBy));

        InstanceEvent instanceEvent = new InstanceEvent
        {
            Created = DateTime.UtcNow,
            EventType = InstanceEventType.Deleted.ToString(),
            InstanceId = $"{instance.InstanceOwner.PartyId}/{instance.Id}",
            InstanceOwnerPartyId = instance.InstanceOwner.PartyId,
            User = new PlatformUser
            {
                UserId = User.GetUserId(),
                AuthenticationLevel = User.GetAuthenticationLevel(),
                OrgId = User.GetOrg(),
                SystemUserId = User.GetSystemUserId(),
                SystemUserOwnerOrgNo = User.GetSystemUserOwner(),
            },
        };

        try
        {
            await _instanceRepository.Update(
                instance,
                updateProperties,
                cancellationToken: cancellationToken
            );
            await _instanceEventRepository.InsertInstanceEvent(instanceEvent, instance);
        }
        catch (ProcessStatusConflictException e)
        {
            return Problem(InstanceProblems.ProcessStatusConflict(e));
        }

        return Ok(true);
    }
}
