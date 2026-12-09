using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Altinn.Common.PEP.Interfaces;
using Altinn.Platform.Storage.Authorization;
using Altinn.Platform.Storage.Clients;
using Altinn.Platform.Storage.Configuration;
using Altinn.Platform.Storage.Controllers;
using Altinn.Platform.Storage.Extensions;
using Altinn.Platform.Storage.Interface.Enums;
using Altinn.Platform.Storage.Interface.Models;
using Altinn.Platform.Storage.Models;
using Altinn.Platform.Storage.Repository;
using Altinn.Platform.Storage.Services;
using Altinn.Platform.Storage.UnitTest.Fixture;
using Altinn.Platform.Storage.UnitTest.Mocks;
using Altinn.Platform.Storage.UnitTest.TestingRepositories;
using Altinn.Platform.Storage.UnitTest.Utils;
using AltinnCore.Authentication.Constants;
using Azure.Storage;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Newtonsoft.Json;
using Xunit;
using static Altinn.Platform.Storage.UnitTest.TestingControllers.InstanceMutationRequests;

namespace Altinn.Platform.Storage.UnitTest.TestingControllers;

/// <summary>
/// Tests of the sign in an aggregate instance mutation, against PostgreSQL and Azurite.
/// </summary>
[Collection("StoragePostgreSQL")]
public class InstanceMutationsControllerSignTests
    : IClassFixture<DataElementFixture>,
        IClassFixture<BlobRepositoryAzuriteFixture>
{
    private const string _org = BlobRepositoryAzuriteFixture.Org;
    private const string _appId = $"{BlobRepositoryAzuriteFixture.Org}/sign-in-mutation";
    private const string _partyId = "50001337";
    private const string _taskId = "Task_1";
    private const string _formDataType = "model";
    private const string _signatureDataType = "signatures";
    private const string _signeeUserId = "1337";

    private readonly DataElementFixture _dataElementFixture;
    private readonly BlobRepositoryAzuriteFixture _blobFixture;
    private readonly IInstanceEventRepository _instanceEventRepository = ServiceUtil
        .GetServices([typeof(IInstanceEventRepository)])
        .OfType<PgInstanceEventRepository>()
        .Single();

    private readonly Application _application = new()
    {
        Id = _appId,
        Org = _org,
        DataTypes =
        [
            new DataType { Id = _formDataType },
            new DataType { Id = _signatureDataType, TaskIds = [_taskId] },
        ],
    };

    public InstanceMutationsControllerSignTests(
        DataElementFixture dataElementFixture,
        BlobRepositoryAzuriteFixture blobFixture
    )
    {
        _dataElementFixture = dataElementFixture;
        _blobFixture = blobFixture;
    }

    public enum MalformedSign
    {
        CombinedWithProcessState,
        CombinedWithDeleteInstance,
        WithoutInstanceVersion,
        SigneeWithoutUserIdOrSystemUserId,
        SigneeUserIdNotANumber,
        WithoutSignedBy,
        SignedByNamingNoOne,
        SignedBySystemUserWithoutOwner,
        EmptySignatureDataType,
        DataElementIdNotAGuid,
        WithoutDataElementSignatures,
    }

    public enum UnsignableElement
    {
        Missing,
        DeletedByTheMutation,
        HardDeleted,
        TheSignDocumentTheSignReplaces,
    }

    [Fact]
    public async Task CommitMutation_SignsAnElementTheMutationUpdates_HashesTheContentTheMutationWrites()
    {
        // Arrange
        InstanceInternal instance = await CreateInstanceInTask();
        DataElement formData = await CreateFormData(instance, "draft");

        // Act
        InstanceMutationResponse response = await CommitOk(
            instance,
            UpdateAndSign(formData),
            ("form", "final")
        );

        // Assert
        DataElement committed = response.Instance.Data.Single(e => e.Id == formData.Id);
        Assert.Equal("final", await ReadBlob(committed.BlobStoragePath));
        SignDocument signDocument = await ReadSignDocument(response.Instance);
        SignDocument.DataElementSignature signature = Assert.Single(
            signDocument.DataElementSignatures
        );
        Assert.Equal(formData.Id, signature.DataElementId);
        Assert.True(signature.Signed);
        Assert.Equal(Sha256("final"), signature.Sha256Hash);
    }

    [Fact]
    public async Task CommitMutation_SignOnlyWhileProcessing_HashesTheStoredContentAndStoresTheSignDocumentAsTheSignEndpoint()
    {
        // Arrange
        InstanceInternal instance = await CreateInstanceInTask();
        DataElement formData = await CreateFormData(instance, "stored");
        DataElement attachment = await CreateFormData(instance, "attachment");

        // Act
        InstanceMutationResponse response = await CommitOk(
            instance,
            SignOnly(Sign(UserSignee(), formData.Id, attachment.Id))
        );

        // Assert
        Assert.Empty(response.CreatedDataElementIds);
        DataElement signDocumentElement = Assert.Single(SignDocuments(response.Instance));
        SignDocument signDocument = await ReadSignDocument(response.Instance);
        Assert.Equal(
            new[] { Sha256("stored"), Sha256("attachment") },
            signDocument.DataElementSignatures.Select(signature => signature.Sha256Hash)
        );
        Assert.Equal(signDocumentElement.Id, signDocument.Id);
        Assert.Equal(instance.Id.ToString(), signDocument.InstanceGuid);
        Assert.Equal(_signeeUserId, signDocument.SigneeInfo.UserId);
        Assert.Equal("application/json", signDocumentElement.ContentType);
        Assert.Equal($"{_signatureDataType}.json", signDocumentElement.Filename);
        Assert.True(signDocumentElement.Locked);
        Assert.True(signDocumentElement.IsRead);
        Assert.Equal(_signeeUserId, signDocumentElement.CreatedBy);
        Assert.Equal(
            PgInstanceMutationRepository.NormalizePayloadTimestamp(signDocument.SignedTime),
            signDocumentElement.Created
        );
        Reference generatedFrom = Assert.Single(signDocumentElement.References);
        Assert.Equal(RelationType.GeneratedFrom, generatedFrom.Relation);
        Assert.Equal(_taskId, generatedFrom.Value);
        Assert.Equal(ProcessStatus.Processing, response.Instance.Process.Status);
    }

    [Theory]
    [InlineData(_signeeUserId, null)]
    [InlineData(null, "8d7e6f1c-2b3a-4c5d-9e8f-7a6b5c4d3e2f")]
    public async Task CommitMutation_Sign_RecordsTheSignedEventAndTheSignDocumentAsTheSignee(
        string? userId,
        string? systemUserId
    )
    {
        // Arrange
        InstanceInternal instance = await CreateInstanceInTask();
        DataElement formData = await CreateFormData(instance, "stored");
        Signee signee = new()
        {
            UserId = userId,
            SystemUserId = systemUserId is null ? null : Guid.Parse(systemUserId),
        };

        // Act
        InstanceMutationResponse response = await CommitOk(
            instance,
            SignOnly(Sign(signee, formData.Id))
        );

        // Assert
        InstanceEvent signed = Assert.Single(await ReadEvents(instance, InstanceEventType.Signed));
        PlatformUser signedBy = SignedBy(signee);
        Assert.Equal(signedBy.UserId, signed.User.UserId);
        Assert.Equal(signedBy.SystemUserId, signed.User.SystemUserId);
        Assert.Equal(signedBy.SystemUserOwnerOrgNo, signed.User.SystemUserOwnerOrgNo);
        Assert.Equal(signedBy.AuthenticationLevel, signed.User.AuthenticationLevel);
        Assert.Null(signed.User.OrgId);
        Assert.Null(signed.DataId);
        DataElement signDocument = Assert.Single(SignDocuments(response.Instance));
        Assert.Equal(userId ?? systemUserId, signDocument.CreatedBy);
        Assert.DoesNotContain(await ReadEvents(instance, InstanceEventType.Created), created =>
            created.DataId == signDocument.Id
        );
    }

    [Fact]
    public async Task CommitMutation_SigneeSignedBefore_ReplacesOnlyThatSigneesSignDocument()
    {
        // Arrange
        InstanceInternal instance = await CreateInstanceInTask();
        DataElement formData = await CreateFormData(instance, "stored");
        InstanceMutationResponse first = await CommitOk(
            instance,
            SignOnly(Sign(UserSignee(), formData.Id))
        );
        DataElement earlierSignDocument = Assert.Single(SignDocuments(first.Instance));
        InstanceMutationResponse otherSignee = await CommitOk(
            instance,
            SignOnly(Sign(new Signee { UserId = "1338" }, formData.Id))
        );
        DataElement otherSigneesSignDocument = SignDocuments(otherSignee.Instance)
            .Single(e => e.Id != earlierSignDocument.Id);

        // Act
        InstanceMutationResponse response = await CommitOk(
            instance,
            SignOnly(Sign(UserSignee(), formData.Id))
        );

        // Assert
        List<DataElement> signDocuments = SignDocuments(response.Instance);
        Assert.Equal(2, signDocuments.Count);
        Assert.DoesNotContain(signDocuments, e => e.Id == earlierSignDocument.Id);
        Assert.Contains(signDocuments, e => e.Id == otherSigneesSignDocument.Id);
        Assert.Null(
            await _dataElementFixture.DataRepo.Read(instance.Id, Guid.Parse(earlierSignDocument.Id))
        );
        // As with the mutation's other deletes, orphan cleanup removes the detached blob later.
        Assert.Equal(1, await CountDetachedBlobVersions(Guid.Parse(earlierSignDocument.Id)));
        Assert.True(await _blobFixture.Exists(otherSigneesSignDocument.BlobStoragePath));
        InstanceEvent deleted = Assert.Single(
            await ReadEvents(instance, InstanceEventType.Deleted)
        );
        Assert.Equal(earlierSignDocument.Id, deleted.DataId);
    }

    [Fact]
    public async Task CommitMutation_SignFromAnEndUser_ReturnsForbiddenAndCommitsNothing()
    {
        await AssertSignFromCallerIsForbidden(PrincipalUtil.GetPrincipal(1337, 50001337, 3));
    }

    [Fact]
    public async Task CommitMutation_SignFromAnotherOrg_ReturnsForbiddenAndCommitsNothing()
    {
        await AssertSignFromCallerIsForbidden(OrgPrincipal("nav"));
    }

    [Theory]
    [InlineData(MalformedSign.CombinedWithProcessState)]
    [InlineData(MalformedSign.CombinedWithDeleteInstance)]
    [InlineData(MalformedSign.WithoutInstanceVersion)]
    [InlineData(MalformedSign.SigneeWithoutUserIdOrSystemUserId)]
    [InlineData(MalformedSign.SigneeUserIdNotANumber)]
    [InlineData(MalformedSign.WithoutSignedBy)]
    [InlineData(MalformedSign.SignedByNamingNoOne)]
    [InlineData(MalformedSign.SignedBySystemUserWithoutOwner)]
    [InlineData(MalformedSign.EmptySignatureDataType)]
    [InlineData(MalformedSign.DataElementIdNotAGuid)]
    [InlineData(MalformedSign.WithoutDataElementSignatures)]
    public async Task CommitMutation_MalformedSign_ReturnsBadRequestAndCommitsNothing(
        MalformedSign malformed
    )
    {
        // Arrange
        InstanceInternal instance = await CreateInstanceInTask();
        DataElement formData = await CreateFormData(instance, "stored");
        StoredState before = await ReadState(instance);
        InstanceMutationSignRequest sign = Sign(UserSignee(), formData.Id);
        InstanceMutationRequest request = SignOnly(sign);
        MutationHeaders? headers = null;
        switch (malformed)
        {
            case MalformedSign.CombinedWithProcessState:
                request.ProcessState = new ProcessStateUpdate
                {
                    State = new ProcessState
                    {
                        Started = DateTime.UtcNow,
                        CurrentTask = new ProcessElementInfo { ElementId = "Task_2" },
                    },
                };
                break;
            case MalformedSign.CombinedWithDeleteInstance:
                request.ExpectedProcessStatus = null;
                request.DeleteInstance = new InstanceMutationDeleteInstance { Hard = true };
                break;
            case MalformedSign.WithoutInstanceVersion:
                headers = new MutationHeaders();
                break;
            case MalformedSign.SigneeWithoutUserIdOrSystemUserId:
                sign.Signee = new Signee { PersonNumber = "01017012345" };
                break;
            case MalformedSign.SigneeUserIdNotANumber:
                sign.Signee = new Signee { UserId = "x" };
                break;
            case MalformedSign.WithoutSignedBy:
                sign.SignedBy = null;
                break;
            case MalformedSign.SignedByNamingNoOne:
                sign.SignedBy = new PlatformUser { AuthenticationLevel = 2 };
                break;
            case MalformedSign.SignedBySystemUserWithoutOwner:
                sign.SignedBy = new PlatformUser { SystemUserId = Guid.NewGuid() };
                break;
            case MalformedSign.EmptySignatureDataType:
                sign.SignatureDocumentDataType = " ";
                break;
            case MalformedSign.DataElementIdNotAGuid:
                sign.DataElementSignatures[0].DataElementId = "not-a-guid";
                break;
            case MalformedSign.WithoutDataElementSignatures:
                sign.DataElementSignatures = null;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(malformed), malformed, null);
        }

        // Act
        ActionResult<InstanceMutationResponse> result = await Commit(
            instance,
            request,
            App(),
            headers
        );

        // Assert
        ProblemDetails problem = await ProblemAsserts.AssertProblemAsync(
            result.Result,
            StatusCodes.Status400BadRequest
        );
        Assert.Equal("invalid_mutation_request", problem.Type);
        await AssertUnchanged(instance, before);
    }

    [Theory]
    [InlineData(UnsignableElement.Missing)]
    [InlineData(UnsignableElement.DeletedByTheMutation)]
    [InlineData(UnsignableElement.HardDeleted)]
    [InlineData(UnsignableElement.TheSignDocumentTheSignReplaces)]
    public async Task CommitMutation_SignsAnElementTheInstanceDoesNotHaveOnceTheMutationIsApplied_ReturnsBadRequestAndCommitsNothing(
        UnsignableElement element
    )
    {
        // Arrange
        InstanceInternal instance = await CreateInstanceInTask();
        DataElement formData = await CreateFormData(instance, "stored");
        DataElement attachment = await CreateFormData(instance, "attachment");
        InstanceMutationRequest request = UpdateAndSign(formData);
        string signedId = attachment.Id;
        switch (element)
        {
            case UnsignableElement.Missing:
                signedId = Guid.NewGuid().ToString();
                break;
            case UnsignableElement.DeletedByTheMutation:
                request.DeleteDataElements =
                [
                    new InstanceMutationDeleteDataElement
                    {
                        DataElementId = Guid.Parse(attachment.Id),
                    },
                ];
                break;
            case UnsignableElement.HardDeleted:
                await HardDelete(attachment);
                break;
            case UnsignableElement.TheSignDocumentTheSignReplaces:
                InstanceMutationResponse earlierSign = await CommitOk(
                    instance,
                    SignOnly(Sign(UserSignee(), formData.Id))
                );
                signedId = Assert.Single(SignDocuments(earlierSign.Instance)).Id;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(element), element, null);
        }

        request.Sign = Sign(UserSignee(), formData.Id, signedId);
        StoredState before = await ReadState(instance);

        // Act
        ActionResult<InstanceMutationResponse> result = await Commit(
            instance,
            request,
            App(),
            contentParts: ("form", "final")
        );

        // Assert
        ProblemDetails problem = await ProblemAsserts.AssertProblemAsync(
            result.Result,
            StatusCodes.Status400BadRequest
        );
        Assert.Equal("invalid_mutation_request", problem.Type);
        Assert.Contains($"Data element {signedId} cannot be signed", problem.Detail);
        await AssertUnchanged(instance, before);
    }

    [Fact]
    public async Task CommitMutation_SignatureDataTypeBoundToAnotherTask_ReturnsTaskBindingConflictAndCommitsNothing()
    {
        // Arrange
        InstanceInternal instance = await CreateInstanceInTask("Task_2");
        DataElement formData = await CreateFormData(instance, "stored");
        StoredState before = await ReadState(instance);

        // Act
        ActionResult<InstanceMutationResponse> result = await Commit(
            instance,
            UpdateAndSign(formData),
            App(),
            contentParts: ("form", "final")
        );

        // Assert
        ProblemDetails problem = await ProblemAsserts.AssertProblemAsync(
            result.Result,
            StatusCodes.Status409Conflict
        );
        Assert.Equal("task_binding_conflict", problem.Type);
        await AssertUnchanged(instance, before);
    }

    [Fact]
    public async Task CommitMutation_SignatureDataTypeNotDeclared_ReturnsBadRequestAndCommitsNothing()
    {
        // Arrange
        InstanceInternal instance = await CreateInstanceInTask();
        DataElement formData = await CreateFormData(instance, "stored");
        StoredState before = await ReadState(instance);
        InstanceMutationRequest request = UpdateAndSign(formData);
        request.Sign.SignatureDocumentDataType = "undeclared";

        // Act
        ActionResult<InstanceMutationResponse> result = await Commit(
            instance,
            request,
            App(),
            contentParts: ("form", "final")
        );

        // Assert
        ProblemDetails problem = await ProblemAsserts.AssertProblemAsync(
            result.Result,
            StatusCodes.Status400BadRequest
        );
        Assert.Equal("data_type_not_declared", problem.Type);
        await AssertUnchanged(instance, before);
    }

    [Fact]
    public async Task CommitMutation_SignWithCreates_ListsOnlyTheRequestedCreatesAsCreated()
    {
        // Arrange
        InstanceInternal instance = await CreateInstanceInTask();
        DataElement formData = await CreateFormData(instance, "stored");
        int instanceVersion = await ReadInstanceVersion(instance);
        Guid idempotencyKey = Guid.NewGuid();

        // Act
        InstanceMutationResponse response = await CommitOk(
            instance,
            new InstanceMutationRequest
            {
                ExpectedProcessStatus = ProcessStatus.Processing,
                CreateDataElements =
                [
                    new InstanceMutationCreateDataElement
                    {
                        DataType = _formDataType,
                        ContentPartName = "first",
                    },
                    new InstanceMutationCreateDataElement
                    {
                        DataType = _formDataType,
                        ContentPartName = "second",
                    },
                ],
                Sign = Sign(UserSignee(), formData.Id),
            },
            new MutationHeaders(instanceVersion, idempotencyKey),
            ("first", "first"),
            ("second", "second")
        );
        ActionResult<InstanceMutationResponse> lookup = await Commit(
            instance,
            new InstanceMutationRequest(),
            App(),
            new MutationHeaders(instanceVersion, idempotencyKey)
        );

        // Assert
        Assert.Equal(2, response.CreatedDataElementIds.Count);
        string[] createdContent = new string[response.CreatedDataElementIds.Count];
        for (int i = 0; i < createdContent.Length; i++)
        {
            createdContent[i] = await ReadBlob(
                response
                    .Instance.Data.Single(e => e.Id == response.CreatedDataElementIds[i])
                    .BlobStoragePath
            );
        }

        Assert.Equal(new[] { "first", "second" }, createdContent);
        DataElement signDocument = Assert.Single(SignDocuments(response.Instance));
        Assert.DoesNotContain(signDocument.Id, response.CreatedDataElementIds);
        InstanceMutationResponse replay = Assert.IsType<InstanceMutationResponse>(
            Assert.IsType<OkObjectResult>(lookup.Result).Value
        );
        Assert.True(replay.Replayed);
        Assert.Equal(response.CreatedDataElementIds, replay.CreatedDataElementIds);
    }

    [Fact]
    public async Task CommitMutation_ReplayOfASign_ReturnsTheCommittedResultWithoutSigningAgain()
    {
        // Arrange
        InstanceInternal instance = await CreateInstanceInTask();
        DataElement formData = await CreateFormData(instance, "draft");
        MutationHeaders headers = new(await ReadInstanceVersion(instance), Guid.NewGuid());
        InstanceMutationRequest request = new()
        {
            ExpectedProcessStatus = ProcessStatus.Processing,
            CreateDataElements =
            [
                new InstanceMutationCreateDataElement
                {
                    DataType = _formDataType,
                    ContentPartName = "created",
                },
            ],
            UpdateDataElements =
            [
                new InstanceMutationUpdateDataElement
                {
                    DataElementId = Guid.Parse(formData.Id),
                    ContentPartName = "form",
                },
            ],
            Sign = Sign(UserSignee(), formData.Id),
        };
        InstanceMutationResponse first = await CommitOk(
            instance,
            request,
            headers,
            ("created", "content"),
            ("form", "final")
        );
        StoredState afterFirst = await ReadState(instance);

        // Act
        InstanceMutationResponse replay = await CommitOk(
            instance,
            request,
            headers,
            ("created", "content"),
            ("form", "final")
        );

        // Assert
        Assert.False(first.Replayed);
        Assert.True(replay.Replayed);
        Assert.Equal(first.CreatedDataElementIds, replay.CreatedDataElementIds);
        Assert.Equal(
            Assert.Single(SignDocuments(first.Instance)).Id,
            Assert.Single(SignDocuments(replay.Instance)).Id
        );
        Assert.Single(await ReadEvents(instance, InstanceEventType.Signed));
        await AssertUnchanged(instance, afterFirst);
    }

    [Fact]
    public async Task CommitMutation_SignReplayedWhenApplied_CleansUpTheStagedSignDocument()
    {
        // Arrange
        InstanceInternal instance = await CreateInstanceInTask();
        DataElement formData = await CreateFormData(instance, "draft");
        StoredState before = await ReadState(instance);
        InstanceInternal snapshot = await _dataElementFixture.InstanceRepo.GetOne(
            instance.Id,
            true,
            CancellationToken.None
        );
        InterceptingMutationRepository mutationRepository = new(
            _dataElementFixture.InstanceMutationRepo,
            replayWith: new InstanceMutationApplyResult(true, [], snapshot)
        );

        // Act
        ActionResult<InstanceMutationResponse> result = await Commit(
            instance,
            UpdateAndSign(formData),
            App(),
            new MutationHeaders(snapshot.Versions.InstanceVersion, Guid.NewGuid()),
            mutationRepository,
            ("form", "final")
        );

        // Assert
        InstanceMutationResponse response = Assert.IsType<InstanceMutationResponse>(
            Assert.IsType<OkObjectResult>(result.Result).Value
        );
        Assert.True(response.Replayed);
        Assert.False(await _blobFixture.Exists(StagedSignDocumentPath(mutationRepository)));
        await AssertUnchanged(instance, before);
    }

    [Fact]
    public async Task CommitMutation_InstanceVersionChangesBeforeTheSignIsApplied_ReturnsPreconditionFailedAndLeavesNoSignDocument()
    {
        // Arrange
        InstanceInternal instance = await CreateInstanceInTask();
        DataElement formData = await CreateFormData(instance, "draft");
        int instanceVersion = await ReadInstanceVersion(instance);
        InterceptingMutationRepository mutationRepository = new(
            _dataElementFixture.InstanceMutationRepo,
            beforeApply: () =>
                PostgresUtil.RunSql(
                    $"update storage.instances set instance_version = instance_version + 1 where alternateid = '{instance.Id}'"
                )
        );
        StoredState before = await ReadState(instance);

        // Act
        ActionResult<InstanceMutationResponse> result = await Commit(
            instance,
            UpdateAndSign(formData),
            App(),
            new MutationHeaders(instanceVersion),
            mutationRepository,
            ("form", "final")
        );

        // Assert
        await ProblemAsserts.AssertProblemAsync(
            result.Result,
            StatusCodes.Status412PreconditionFailed
        );
        Assert.False(await _blobFixture.Exists(StagedSignDocumentPath(mutationRepository)));
        await AssertUnchanged(instance, before with { InstanceVersion = instanceVersion + 1 });
    }

    [Fact]
    public async Task CommitMutation_SignThatAlsoDeletesTheSigneesEarlierSignDocument_DeletesItOnce()
    {
        // Arrange
        InstanceInternal instance = await CreateInstanceInTask();
        DataElement formData = await CreateFormData(instance, "stored");
        InstanceMutationResponse first = await CommitOk(
            instance,
            SignOnly(Sign(UserSignee(), formData.Id))
        );
        DataElement earlier = Assert.Single(SignDocuments(first.Instance));
        InstanceMutationRequest request = SignOnly(Sign(UserSignee(), formData.Id));
        request.DeleteDataElements =
        [
            new InstanceMutationDeleteDataElement { DataElementId = Guid.Parse(earlier.Id) },
        ];

        // Act
        InstanceMutationResponse response = await CommitOk(instance, request);

        // Assert
        DataElement signDocument = Assert.Single(SignDocuments(response.Instance));
        Assert.NotEqual(earlier.Id, signDocument.Id);
        Assert.Single(await ReadEvents(instance, InstanceEventType.Deleted), deleted =>
            deleted.DataId == earlier.Id
        );
        Assert.Equal(2, (await ReadEvents(instance, InstanceEventType.Signed)).Count);
    }

    [Fact]
    public async Task CommitMutation_SystemUserSignee_RecordsTheSignedByUserAsAPerformer()
    {
        // Arrange
        InstanceInternal instance = await CreateInstanceInTask();
        DataElement formData = await CreateFormData(instance, "stored");
        Signee signee = new()
        {
            SystemUserId = Guid.Parse("8d7e6f1c-2b3a-4c5d-9e8f-7a6b5c4d3e2f"),
            OrganisationNumber = "910000001",
        };

        // Act
        await CommitOk(instance, SignOnly(Sign(signee, formData.Id)));

        // Assert
        // The Dialogporten adapter turns a Signed event into an activity performed by the event's user, and
        // throws for a user with no user id, end user system id, system user owner or org: the sign endpoint,
        // called with the system user's token, records the system user's owner.
        PlatformUser user = Assert
            .Single(await ReadEvents(instance, InstanceEventType.Signed))
            .User;
        Assert.Equal("910000001", user.SystemUserOwnerOrgNo);
        Assert.True(
            user.UserId is not null
                || user.EndUserSystemId is not null
                || !string.IsNullOrWhiteSpace(user.SystemUserOwnerOrgNo)
                || !string.IsNullOrWhiteSpace(user.OrgId),
            $"The Signed event names no performer: {JsonConvert.SerializeObject(user)}"
        );
    }

    [Fact]
    public async Task CommitMutation_ContentChangesBeforeTheSignIsApplied_ReturnsPreconditionFailedAndSignsNothing()
    {
        // Arrange
        InstanceInternal instance = await CreateInstanceInTask();
        DataElement formData = await CreateFormData(instance, "stored");
        InterceptingMutationRepository mutationRepository = new(
            _dataElementFixture.InstanceMutationRepo,
            beforeApply: async () =>
                await CommitOk(
                    instance,
                    new InstanceMutationRequest
                    {
                        ExpectedProcessStatus = ProcessStatus.Processing,
                        UpdateDataElements =
                        [
                            new InstanceMutationUpdateDataElement
                            {
                                DataElementId = Guid.Parse(formData.Id),
                                ContentPartName = "form",
                            },
                        ],
                    },
                    ("form", "concurrent")
                )
        );

        // Act
        ActionResult<InstanceMutationResponse> result = await Commit(
            instance,
            SignOnly(Sign(UserSignee(), formData.Id)),
            App(),
            mutationRepository: mutationRepository
        );

        // Assert
        await ProblemAsserts.AssertProblemAsync(
            result.Result,
            StatusCodes.Status412PreconditionFailed
        );
        InstanceInternal stored = await _dataElementFixture.InstanceRepo.GetOne(
            instance.Id,
            true,
            CancellationToken.None
        );
        Assert.Equal(
            "concurrent",
            await ReadBlob(stored.Data.Single(e => e.Id == Guid.Parse(formData.Id)).BlobStoragePath)
        );
        Assert.DoesNotContain(stored.Data, e => e.DataType == _signatureDataType);
        Assert.Empty(await ReadEvents(instance, InstanceEventType.Signed));
        Assert.False(await _blobFixture.Exists(StagedSignDocumentPath(mutationRepository)));
    }

    [Fact]
    public async Task CommitMutation_Sign_StoresTheSignDocumentAsChangedWhenCreated()
    {
        // Arrange
        InstanceInternal instance = await CreateInstanceInTask();
        DataElement formData = await CreateFormData(instance, "draft");

        // Act
        InstanceMutationResponse response = await CommitOk(
            instance,
            UpdateAndSign(formData),
            ("form", "final")
        );

        // Assert
        // The sign endpoint stores a sign document as last changed when it was created.
        DataElement signDocument = Assert.Single(SignDocuments(response.Instance));
        Assert.NotNull(signDocument.Created);
        Assert.Equal(signDocument.Created, signDocument.LastChanged);
    }

    private async Task AssertSignFromCallerIsForbidden(ClaimsPrincipal caller)
    {
        // Arrange
        InstanceInternal instance = await CreateInstanceInTask();
        DataElement formData = await CreateFormData(instance, "stored");
        StoredState before = await ReadState(instance);

        // Act
        ActionResult<InstanceMutationResponse> result = await Commit(
            instance,
            UpdateAndSign(formData),
            caller,
            contentParts: ("form", "final")
        );

        // Assert
        await ProblemAsserts.AssertProblemAsync(result.Result, StatusCodes.Status403Forbidden);
        await AssertUnchanged(instance, before);
    }

    private static InstanceMutationRequest UpdateAndSign(DataElement formData) =>
        new()
        {
            ExpectedProcessStatus = ProcessStatus.Processing,
            UpdateDataElements =
            [
                new InstanceMutationUpdateDataElement
                {
                    DataElementId = Guid.Parse(formData.Id),
                    ContentPartName = "form",
                },
            ],
            Sign = Sign(UserSignee(), formData.Id),
        };

    private static InstanceMutationRequest SignOnly(InstanceMutationSignRequest sign) =>
        new() { ExpectedProcessStatus = ProcessStatus.Processing, Sign = sign };

    private static Signee UserSignee() => new() { UserId = _signeeUserId };

    private static InstanceMutationSignRequest Sign(
        Signee signee,
        params string[] dataElementIds
    ) =>
        new()
        {
            Signee = signee,
            SignedBy = SignedBy(signee),
            SignatureDocumentDataType = _signatureDataType,
            GeneratedFromTask = _taskId,
            DataElementSignatures =
            [
                .. dataElementIds.Select(id => new SignRequest.DataElementSignature
                {
                    DataElementId = id,
                    Signed = true,
                }),
            ],
        };

    // The user the app's workflow actor is, as the app records it on its process events.
    private static PlatformUser SignedBy(Signee signee) =>
        signee.UserId is { } userId
            ? new PlatformUser
            {
                UserId = int.Parse(userId, CultureInfo.InvariantCulture),
                AuthenticationLevel = 2,
            }
            : new PlatformUser
            {
                SystemUserId = signee.SystemUserId,
                SystemUserOwnerOrgNo = signee.OrganisationNumber ?? "910000001",
                AuthenticationLevel = 3,
            };

    private static List<DataElement> SignDocuments(Instance instance) =>
        [.. instance.Data.Where(e => e.DataType == _signatureDataType)];

    private static string Sha256(string content) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content)));

    private static ClaimsPrincipal App() => OrgPrincipal(_org);

    private static ClaimsPrincipal OrgPrincipal(string org) =>
        new(
            new ClaimsIdentity(
                [
                    new Claim(AltinnCoreClaimTypes.Org, org),
                    new Claim(AltinnCoreClaimTypes.OrgNumber, "991825827"),
                    new Claim(AltinnCoreClaimTypes.AuthenticationLevel, "3"),
                ],
                "mock-org"
            )
        );

    private static string StagedSignDocumentPath(InterceptingMutationRepository repository)
    {
        Assert.NotNull(repository.Commit?.UnlistedCreateDataElements);
        return Assert.Single(repository.Commit.UnlistedCreateDataElements).BlobStoragePath;
    }

    private async Task<SignDocument> ReadSignDocument(Instance instance)
    {
        SignDocument? signDocument = JsonConvert.DeserializeObject<SignDocument>(
            await ReadBlob(Assert.Single(SignDocuments(instance)).BlobStoragePath)
        );
        Assert.NotNull(signDocument);
        return signDocument;
    }

    private async Task<string> ReadBlob(string blobStoragePath)
    {
        await using Stream stream = await _blobFixture.Repository.ReadBlob(
            _org,
            blobStoragePath,
            null,
            CancellationToken.None
        );
        using StreamReader reader = new(stream, Encoding.UTF8);
        return await reader.ReadToEndAsync();
    }

    private Task<List<InstanceEvent>> ReadEvents(
        InstanceInternal instance,
        InstanceEventType eventType
    ) =>
        _instanceEventRepository.ListInstanceEvents(
            instance.Id,
            [eventType.ToString()],
            null,
            null
        );

    private static Task<int> CountDetachedBlobVersions(Guid dataElementId) =>
        PostgresUtil.RunCountQuery(
            $"select count(*) from storage.dataelementblobversions where dataelementid = '{dataElementId}' and detachedat is not null"
        );

    private async Task<int> ReadInstanceVersion(InstanceInternal instance) =>
        (await _dataElementFixture.InstanceRepo.GetOne(instance.Id, false, CancellationToken.None))
            .Versions
            .InstanceVersion;

    private static Task<int> HardDelete(DataElement dataElement) =>
        PostgresUtil.RunSql(
            $"update storage.dataelements set element = element || '{{\"DeleteStatus\":{{\"IsHardDeleted\":true,\"HardDeleted\":\"2026-01-01T00:00:00Z\"}}}}'::jsonb where alternateid = '{dataElement.Id}'"
        );

    private async Task<StoredState> ReadState(InstanceInternal instance)
    {
        InstanceInternal stored = await _dataElementFixture.InstanceRepo.GetOne(
            instance.Id,
            true,
            CancellationToken.None
        );
        Dictionary<Guid, string> blobs = [];
        foreach (DataElementInternal dataElement in stored.Data)
        {
            blobs[dataElement.Id] = await ReadBlob(dataElement.BlobStoragePath);
        }

        List<string> blobNames = [];
        await foreach (
            BlobItem blob in GetContainer()
                .GetBlobsAsync(new GetBlobsOptions { Prefix = $"{_appId}/{instance.Id}/" })
        )
        {
            blobNames.Add(blob.Name);
        }

        blobNames.Sort(StringComparer.Ordinal);
        return new StoredState(
            stored.Versions.InstanceVersion,
            stored.Versions.ProcessStateVersion,
            string.Join(
                ";",
                blobs.OrderBy(blob => blob.Key).Select(blob => $"{blob.Key}={blob.Value}")
            ),
            (
                await _instanceEventRepository.ListInstanceEvents(instance.Id, null, null, null)
            ).Count,
            await PostgresUtil.RunCountQuery(
                $"select count(*) from storage.dataelementblobversions where instanceguid = '{instance.Id}'"
            ),
            string.Join(";", blobNames)
        );
    }

    private async Task AssertUnchanged(InstanceInternal instance, StoredState before)
    {
        Assert.Equal(before, await ReadState(instance));
    }

    private BlobContainerClient GetContainer() =>
        new BlobServiceClient(
            new Uri(TestContainers.AzuriteBlobEndpoint),
            new StorageSharedKeyCredential(
                TestContainers.AzuriteAccountName,
                TestContainers.AzuriteAccountKey
            ),
            TestContainers.AzuriteClientOptions
        ).GetBlobContainerClient(_blobFixture.ContainerName);

    private async Task<InstanceInternal> CreateInstanceInTask(string taskId = _taskId)
    {
        Instance instance = new()
        {
            Id = $"{_partyId}/{Guid.NewGuid()}",
            InstanceOwner = new InstanceOwner { PartyId = _partyId },
            Org = _org,
            AppId = _appId,
            Created = DateTime.UtcNow,
            Status = new InstanceStatus { ReadStatus = ReadStatus.Read },
            Process = new ProcessState
            {
                Started = DateTime.UtcNow,
                Status = ProcessStatus.Processing,
                CurrentTask = new ProcessElementInfo
                {
                    ElementId = taskId,
                    AltinnTaskType = "signing",
                    Flow = 2,
                },
            },
        };
        InstanceInternal created = await _dataElementFixture.InstanceRepo.Create(
            instance.FromApiModel(),
            CancellationToken.None
        );
        return await _dataElementFixture.InstanceRepo.GetOne(
            created.Id,
            false,
            CancellationToken.None
        );
    }

    private async Task<DataElement> CreateFormData(InstanceInternal instance, string content)
    {
        InstanceMutationResponse response = await CommitOk(
            instance,
            new InstanceMutationRequest
            {
                ExpectedProcessStatus = ProcessStatus.Processing,
                CreateDataElements =
                [
                    new InstanceMutationCreateDataElement
                    {
                        DataType = _formDataType,
                        ContentPartName = "created",
                    },
                ],
            },
            ("created", content)
        );
        string createdId = Assert.Single(response.CreatedDataElementIds);
        return response.Instance.Data.Single(dataElement => dataElement.Id == createdId);
    }

    private Task<InstanceMutationResponse> CommitOk(
        InstanceInternal instance,
        InstanceMutationRequest request,
        params (string PartName, string Content)[] contentParts
    ) => CommitOk(instance, request, null, contentParts);

    private async Task<InstanceMutationResponse> CommitOk(
        InstanceInternal instance,
        InstanceMutationRequest request,
        MutationHeaders? headers,
        params (string PartName, string Content)[] contentParts
    )
    {
        ActionResult<InstanceMutationResponse> result = await Commit(
            instance,
            request,
            App(),
            headers,
            contentParts: contentParts
        );
        return Assert.IsType<InstanceMutationResponse>(
            Assert.IsType<OkObjectResult>(result.Result).Value
        );
    }

    private async Task<ActionResult<InstanceMutationResponse>> Commit(
        InstanceInternal instance,
        InstanceMutationRequest request,
        ClaimsPrincipal caller,
        MutationHeaders? headers = null,
        IInstanceMutationRepository? mutationRepository = null,
        params (string PartName, string Content)[] contentParts
    )
    {
        // A sign needs the instance version, so requests send the current one unless a test says otherwise.
        headers ??= new MutationHeaders(await ReadInstanceVersion(instance));
        DefaultHttpContext httpContext = new() { User = caller };
        string mutationJson = JsonConvert.SerializeObject(request);
        if (contentParts.Length == 0)
        {
            SetJsonMutationRequest(httpContext, mutationJson);
        }
        else
        {
            SetMultipartMutationRequest(
                httpContext,
                mutationJson,
                [
                    .. contentParts.Select(part =>
                        CreateFormFile(part.PartName, "file.txt", part.Content)
                    ),
                ]
            );
        }

        return await CreateController(httpContext, mutationRepository)
            .CommitMutation(
                int.Parse(_partyId, CultureInfo.InvariantCulture),
                instance.Id,
                CancellationToken.None,
                ifInstanceVersionMatch: headers.InstanceVersion?.ToString(
                    CultureInfo.InvariantCulture
                ),
                idempotencyKeyHeader: headers.IdempotencyKey?.ToString()
            );
    }

    private InstanceMutationsController CreateController(
        HttpContext httpContext,
        IInstanceMutationRepository? mutationRepository
    )
    {
        mutationRepository ??= _dataElementFixture.InstanceMutationRepo;
        Mock<IApplicationRepository> applicationRepository = new();
        applicationRepository
            .Setup(repository => repository.FindOne(_appId, _org, It.IsAny<CancellationToken>()))
            .ReturnsAsync(_application);
        DataService dataService = new(
            Mock.Of<IFileScanQueueClient>(),
            _dataElementFixture.DataRepo,
            _blobFixture.Repository
        );
        InstanceEventService instanceEventService = new(
            Mock.Of<IInstanceEventRepository>(),
            new HttpContextAccessor { HttpContext = httpContext }
        );

        return new InstanceMutationsController(
            _dataElementFixture.DataRepo,
            _blobFixture.Repository,
            mutationRepository,
            applicationRepository.Object,
            dataService,
            instanceEventService,
            Options.Create(new GeneralSettings { Hostname = "https://altinn.no/" }),
            AuthorizationServiceFactory.Create(
                new Mock<IPDP>().SetupPermit(),
                _dataElementFixture.InstanceRepo,
                httpContext
            ),
            Mock.Of<IProcessAuthorizer>(),
            new SigningService(
                dataService,
                new ApplicationService(applicationRepository.Object),
                instanceEventService,
                mutationRepository,
                applicationRepository.Object,
                _blobFixture.Repository,
                NullLogger<SigningService>.Instance
            )
        )
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext },
        };
    }

    private sealed record MutationHeaders(int? InstanceVersion = null, Guid? IdempotencyKey = null);

    private sealed record StoredState(
        int InstanceVersion,
        int ProcessStateVersion,
        string BlobsByDataElementId,
        int EventCount,
        int BlobVersionCount,
        string BlobNames
    );

    /// <summary>
    /// Applies mutations through the database, after <c>beforeApply</c>, or answers with <c>replayWith</c>
    /// without applying them, as when another request has committed under the same idempotency key.
    /// </summary>
    private sealed class InterceptingMutationRepository(
        IInstanceMutationRepository inner,
        Func<Task>? beforeApply = null,
        InstanceMutationApplyResult? replayWith = null
    ) : IInstanceMutationRepository
    {
        public InstanceMutationCommit? Commit { get; private set; }

        public Task<InstanceMutationApplyResult> FindCommittedMutation(
            InstanceInternal snapshot,
            int expectedInstanceVersion,
            Guid idempotencyKey,
            CancellationToken cancellationToken = default
        ) =>
            inner.FindCommittedMutation(
                snapshot,
                expectedInstanceVersion,
                idempotencyKey,
                cancellationToken
            );

        public Task<int> DeleteIdempotencyRecordsCreatedBefore(
            DateTime createdBeforeUtc,
            int batchSize = 10_000,
            CancellationToken cancellationToken = default
        ) =>
            inner.DeleteIdempotencyRecordsCreatedBefore(
                createdBeforeUtc,
                batchSize,
                cancellationToken
            );

        public async Task<InstanceMutationApplyResult> Apply(
            Guid instanceGuid,
            long instanceInternalId,
            InstanceMutationCommit mutation,
            CancellationToken cancellationToken = default
        )
        {
            Commit = mutation;
            if (replayWith is not null)
            {
                return replayWith;
            }

            if (beforeApply is not null)
            {
                await beforeApply();
            }

            return await inner.Apply(instanceGuid, instanceInternalId, mutation, cancellationToken);
        }
    }
}
