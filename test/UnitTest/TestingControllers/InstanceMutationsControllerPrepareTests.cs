using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Altinn.AccessManagement.Core.Models;
using Altinn.Common.PEP.Interfaces;
using Altinn.Platform.Storage.Authorization;
using Altinn.Platform.Storage.Clients;
using Altinn.Platform.Storage.Configuration;
using Altinn.Platform.Storage.Controllers;
using Altinn.Platform.Storage.Extensions;
using Altinn.Platform.Storage.Helpers;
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
using Newtonsoft.Json.Linq;
using Xunit;
using static Altinn.Platform.Storage.UnitTest.TestingControllers.InstanceMutationRequests;
using JsonSerializer = System.Text.Json.JsonSerializer;

namespace Altinn.Platform.Storage.UnitTest.TestingControllers;

/// <summary>
/// Tests of prepared instance mutations (prepare, discard, and commit with <c>commitPrepared</c>), against
/// PostgreSQL and Azurite.
/// </summary>
[Collection("StoragePostgreSQL")]
public class InstanceMutationsControllerPrepareTests
    : IClassFixture<DataElementFixture>,
        IClassFixture<BlobRepositoryAzuriteFixture>
{
    private const string _org = BlobRepositoryAzuriteFixture.Org;
    private const string _orgNumber = "991825827";
    private const string _appId = $"{BlobRepositoryAzuriteFixture.Org}/prepared-mutation";
    private const string _partyId = "50001337";
    private const string _taskId = "Task_1";
    private const string _formDataType = "model";
    private const string _signatureDataType = "signatures";
    private const int _signerUserId = 1337;
    private const string _signerUserIdText = "1337";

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

    private readonly Mock<IPDP> _pdp = new Mock<IPDP>().SetupPermit();

    public InstanceMutationsControllerPrepareTests(
        DataElementFixture dataElementFixture,
        BlobRepositoryAzuriteFixture blobFixture
    )
    {
        _dataElementFixture = dataElementFixture;
        _blobFixture = blobFixture;
    }

    public enum PrepareRefusal
    {
        WithoutInstanceVersion,
        AtAnOlderInstanceVersion,
        InstanceProcessing,
        WithNeitherWritesNorSign,
        SigneeWithoutUserIdOrSystemUserId,
        EmptySignatureDataType,
        WithoutDataElementSignatures,
        DataElementIdNotAGuid,
        WithProcessState,
        WithExpectedProcessStatus,
        WithCommitPrepared,
        WithUnknownMember,
    }

    public enum UnsignableElement
    {
        Missing,
        DeletedByThePrepare,
        HardDeleted,
        TheSignDocumentTheSignReplaces,
    }

    public enum ForbiddenPrepare
    {
        UserWithoutSign,
        UserWithoutWrite,
    }

    public enum SigneeNotCaller
    {
        AnotherUser,
        UserNamingASystemUser,
        SystemUserNamingAUser,
        AnotherSystemUser,
        ServiceOwner,
    }

    public enum CommitWithMore
    {
        ProcessState,
        UpdateDataElements,
        DataValues,
        DeleteInstance,
        CallerResult,
        Substatus,
        WithoutId,
    }

    [Fact]
    public async Task PrepareMutation_UpdateAndSign_AnswersTheInstanceAsTheCommitWouldLeaveItAndChangesNothing()
    {
        // Arrange
        InstanceInternal instance = await CreateInstanceInTask();
        DataElement formData = await CreateFormData(instance, "draft");
        DataElement attachment = await CreateFormData(instance, "attachment");
        VisibleState before = await ReadVisibleState(instance);
        DateTime prepareStarted = DateTime.UtcNow;

        // Act
        InstanceMutationPrepareResponse response = await PrepareOk(
            instance,
            UpdateAndSign(formData, attachment.Id),
            parts: ("form", "final")
        );

        // Assert
        Assert.InRange(
            response.Expires,
            prepareStarted.AddMinutes(2),
            DateTime.UtcNow.AddMinutes(2)
        );
        Assert.Empty(response.CreatedDataElementIds);
        SignDocument signDocument = Assert.IsType<SignDocument>(response.SignDocument);
        Assert.Equal(
            new[] { Sha256("final"), Sha256("attachment") },
            signDocument.DataElementSignatures.Select(signature => signature.Sha256Hash)
        );
        Assert.Equal(_signerUserIdText, signDocument.SigneeInfo.UserId);
        Assert.Equal(instance.Id.ToString(), signDocument.InstanceGuid);
        Instance preview = Assert.IsType<Instance>(response.Instance);
        DataElement previewFormData = preview.Data.Single(e => e.Id == formData.Id);
        Assert.NotEqual(formData.BlobVersionId, previewFormData.BlobVersionId);
        Assert.Equal(_signerUserIdText, previewFormData.LastChangedBy);
        Assert.Equal("final", await ReadBlob(previewFormData.BlobStoragePath));
        DataElement previewSignDocument = Assert.Single(SignDocuments(preview));
        Assert.Equal(signDocument.Id, previewSignDocument.Id);
        Assert.Equal(_signerUserIdText, previewSignDocument.CreatedBy);
        Assert.True(previewSignDocument.Locked);
        Assert.Equal("application/json", previewSignDocument.ContentType);
        Assert.Equal($"{_signatureDataType}.json", previewSignDocument.Filename);
        Assert.Equal(_taskId, Assert.Single(previewSignDocument.References).Value);
        Assert.Null(preview.Process.Status);
        Assert.Equal(before, await ReadVisibleState(instance));
        Assert.Equal(1, await CountPreparedMutations(instance));
    }

    [Fact]
    public async Task CommitMutation_CommitPrepared_AppliesTheWritesTheSignAndTheClaimTogether()
    {
        // Arrange
        InstanceInternal instance = await CreateInstanceInTask();
        DataElement formData = await CreateFormData(instance, "draft");
        InstanceMutationPrepareRequest request = UpdateAndSign(formData);
        request.CreateDataElements =
        [
            new InstanceMutationCreateDataElement
            {
                DataType = _formDataType,
                ContentPartName = "created",
            },
        ];
        StorageVersions baseVersions = await ReadVersions(instance);
        InstanceMutationPrepareResponse prepared = await PrepareOk(
            instance,
            request,
            parts: [("form", "final"), ("created", "created")]
        );
        await Task.Delay(20);

        // Act
        InstanceMutationResponse committed = await CommitPreparedOk(instance, prepared.Id);

        // Assert
        Instance result = committed.Instance;
        Assert.False(committed.Replayed);
        Assert.Equal(ProcessStatus.Processing, result.Process.Status);
        Assert.Equal(_taskId, result.Process.CurrentTask.ElementId);
        Assert.Equal(
            new StorageVersions(
                baseVersions.InstanceVersion + 1,
                baseVersions.ProcessStateVersion + 1
            ),
            await ReadVersions(instance)
        );
        Assert.Equal(prepared.CreatedDataElementIds, committed.CreatedDataElementIds);
        string createdId = Assert.Single(committed.CreatedDataElementIds);
        Assert.Equal(
            "created",
            await ReadBlob(result.Data.Single(e => e.Id == createdId).BlobStoragePath)
        );
        Assert.Equal(
            "final",
            await ReadBlob(result.Data.Single(e => e.Id == formData.Id).BlobStoragePath)
        );
        DataElement signDocumentElement = Assert.Single(SignDocuments(result));
        Assert.Equal(prepared.SignDocument?.Id, signDocumentElement.Id);
        Assert.Equal(_signerUserIdText, signDocumentElement.CreatedBy);
        SignDocument signDocument = await ReadSignDocument(result);
        Assert.Equal(Sha256("final"), Assert.Single(signDocument.DataElementSignatures).Sha256Hash);
        Assert.Equal(_signerUserIdText, result.Data.Single(e => e.Id == formData.Id).LastChangedBy);
        Assert.Equal(0, await CountPreparedMutations(instance));

        InstanceEvent signed = Assert.Single(await ReadEvents(instance, InstanceEventType.Signed));
        Assert.Equal(_signerUserId, signed.User.UserId);
        Assert.Equal(2, signed.User.AuthenticationLevel);
        Assert.Null(signed.User.OrgId);
        Assert.True(signed.Created < result.LastChanged);
        InstanceEvent saved = Assert.Single(
            await ReadEvents(instance, InstanceEventType.Saved),
            e => e.DataId == formData.Id
        );
        Assert.Equal(_signerUserId, saved.User.UserId);
        Assert.DoesNotContain(await ReadEvents(instance, InstanceEventType.Created), e =>
            e.DataId == signDocumentElement.Id
        );
    }

    [Fact]
    public async Task CommitMutation_CommitPreparedDataWritesWithoutASign_AppliesTheWritesWithTheClaimAndSignsNothing()
    {
        // Arrange
        InstanceInternal instance = await CreateInstanceInTask();
        DataElement formData = await CreateFormData(instance, "draft");
        _pdp.SetupPermitAction(AuthorizationActions.Sign, permitted: false);
        InstanceMutationPrepareRequest request = UpdateAndSign(formData);
        request.Sign = null;
        request.DataValues = new Dictionary<string, string?> { ["amount"] = "42" };
        VisibleState before = await ReadVisibleState(instance);

        // Act
        InstanceMutationPrepareResponse prepared = await PrepareOk(
            instance,
            request,
            parts: ("form", "final")
        );
        VisibleState afterPrepare = await ReadVisibleState(instance);
        InstanceMutationResponse committed = await CommitPreparedOk(instance, prepared.Id);

        // Assert
        Assert.Null(prepared.SignDocument);
        Instance preview = Assert.IsType<Instance>(prepared.Instance);
        Assert.Empty(SignDocuments(preview));
        Assert.Equal("42", preview.DataValues["amount"]);
        Assert.Equal(
            "final",
            await ReadBlob(preview.Data.Single(e => e.Id == formData.Id).BlobStoragePath)
        );
        Assert.Equal(before, afterPrepare);

        Instance result = committed.Instance;
        Assert.Equal(ProcessStatus.Processing, result.Process.Status);
        Assert.Equal("42", result.DataValues["amount"]);
        Assert.Equal(
            "final",
            await ReadBlob(result.Data.Single(e => e.Id == formData.Id).BlobStoragePath)
        );
        Assert.Empty(SignDocuments(result));
        Assert.Empty(await ReadEvents(instance, InstanceEventType.Signed));
        Assert.Equal(
            _signerUserId,
            Assert
                .Single(await ReadEvents(instance, InstanceEventType.Saved), e =>
                    e.DataId == formData.Id
                )
                .User.UserId
        );
        _pdp.VerifyAsked(AuthorizationActions.Sign, Times.Never());
    }

    [Fact]
    public async Task CommitMutation_CommitPreparedBySystemUser_AttributesTheSignToTheSystemUser()
    {
        // Arrange
        InstanceInternal instance = await CreateInstanceInTask();
        DataElement formData = await CreateFormData(instance, "stored");
        Guid systemUserId = Guid.Parse("8d7e6f1c-2b3a-4c5d-9e8f-7a6b5c4d3e2f");
        InstanceMutationPrepareResponse prepared = await PrepareOk(
            instance,
            SignOnly(Sign(new Signee { SystemUserId = systemUserId }, formData.Id)),
            SystemUser(systemUserId, "910000001")
        );

        // Act
        InstanceMutationResponse committed = await CommitPreparedOk(instance, prepared.Id);

        // Assert
        PlatformUser user = Assert
            .Single(await ReadEvents(instance, InstanceEventType.Signed))
            .User;
        Assert.Equal(systemUserId, user.SystemUserId);
        Assert.Equal("910000001", user.SystemUserOwnerOrgNo);
        Assert.Equal(3, user.AuthenticationLevel);
        Assert.Null(user.UserId);
        Assert.Equal("910000001", Assert.Single(SignDocuments(committed.Instance)).CreatedBy);
    }

    [Fact]
    public async Task PrepareMutation_SignerSignedBefore_ReplacesOnlyThatSignersSignDocument()
    {
        // Arrange
        InstanceInternal instance = await CreateInstanceInTask();
        DataElement formData = await CreateFormData(instance, "stored");
        Instance afterFirst = await SignAndCommit(instance, formData, _signerUserId);
        DataElement earlier = Assert.Single(SignDocuments(afterFirst));
        await SetProcessStatus(instance, ProcessStatus.Idle);
        Instance afterOther = await SignAndCommit(instance, formData, 1338);
        DataElement others = SignDocuments(afterOther).Single(e => e.Id != earlier.Id);
        await SetProcessStatus(instance, ProcessStatus.Idle);

        // Act
        InstanceMutationPrepareResponse prepared = await PrepareOk(
            instance,
            SignOnly(Sign(UserSignee(), formData.Id))
        );
        InstanceMutationResponse committed = await CommitPreparedOk(instance, prepared.Id);

        // Assert
        foreach (Instance? after in new[] { prepared.Instance, committed.Instance })
        {
            List<DataElement> signDocuments = SignDocuments(Assert.IsType<Instance>(after));
            Assert.Equal(2, signDocuments.Count);
            Assert.DoesNotContain(signDocuments, e => e.Id == earlier.Id);
            Assert.Contains(signDocuments, e => e.Id == others.Id);
        }

        InstanceEvent deleted = Assert.Single(
            await ReadEvents(instance, InstanceEventType.Deleted),
            e => e.DataId == earlier.Id
        );
        Assert.Equal(_signerUserId, deleted.User.UserId);
    }

    [Theory]
    [InlineData(ForbiddenPrepare.UserWithoutSign)]
    [InlineData(ForbiddenPrepare.UserWithoutWrite)]
    public async Task PrepareMutation_CallerWithoutTheRights_ReturnsForbiddenAndStagesNothing(
        ForbiddenPrepare forbidden
    )
    {
        // Arrange
        InstanceInternal instance = await CreateInstanceInTask();
        DataElement formData = await CreateFormData(instance, "stored");
        StagedState before = await ReadStagedState(instance);
        string deniedAction = forbidden == ForbiddenPrepare.UserWithoutWrite ? "write" : "sign";
        _pdp.SetupPermitAction(deniedAction, permitted: false);

        // Act
        ActionResult<InstanceMutationPrepareResponse> result = await Prepare(
            instance,
            UpdateAndSign(formData),
            EndUser(),
            parts: ("form", "final")
        );

        // Assert
        ProblemDetails problem = await ProblemAsserts.AssertProblemAsync(
            result.Result,
            StatusCodes.Status403Forbidden
        );
        Assert.Equal("instance_forbidden", problem.Type);
        Assert.Equal(before, await ReadStagedState(instance));
    }

    [Theory]
    [InlineData(SigneeNotCaller.AnotherUser)]
    [InlineData(SigneeNotCaller.UserNamingASystemUser)]
    [InlineData(SigneeNotCaller.SystemUserNamingAUser)]
    [InlineData(SigneeNotCaller.AnotherSystemUser)]
    [InlineData(SigneeNotCaller.ServiceOwner)]
    public async Task PrepareMutation_SigneeIsNotTheCaller_ReturnsForbiddenAndStagesNothing(
        SigneeNotCaller signeeNotCaller
    )
    {
        // Arrange
        InstanceInternal instance = await CreateInstanceInTask();
        DataElement formData = await CreateFormData(instance, "stored");
        StagedState before = await ReadStagedState(instance);
        Guid systemUserId = Guid.Parse("8d7e6f1c-2b3a-4c5d-9e8f-7a6b5c4d3e2f");
        (ClaimsPrincipal caller, Signee signee) = signeeNotCaller switch
        {
            SigneeNotCaller.AnotherUser => (EndUser(), new Signee { UserId = "1338" }),
            SigneeNotCaller.UserNamingASystemUser => (
                EndUser(),
                new Signee { UserId = _signerUserIdText, SystemUserId = systemUserId }
            ),
            SigneeNotCaller.SystemUserNamingAUser => (
                SystemUser(systemUserId, "910000001"),
                UserSignee()
            ),
            SigneeNotCaller.AnotherSystemUser => (
                SystemUser(systemUserId, "910000001"),
                new Signee { SystemUserId = Guid.NewGuid() }
            ),
            SigneeNotCaller.ServiceOwner => (App(), UserSignee()),
            _ => throw new ArgumentOutOfRangeException(nameof(signeeNotCaller)),
        };
        InstanceMutationPrepareRequest request = UpdateAndSign(formData);
        request.Sign = Sign(signee, formData.Id);

        // Act
        ActionResult<InstanceMutationPrepareResponse> result = await Prepare(
            instance,
            request,
            caller,
            parts: ("form", "final")
        );

        // Assert
        ProblemDetails problem = await ProblemAsserts.AssertProblemAsync(
            result.Result,
            StatusCodes.Status403Forbidden
        );
        Assert.Equal("signee_not_caller", problem.Type);
        Assert.Equal(before, await ReadStagedState(instance));
        _pdp.VerifyAsked(AuthorizationActions.Sign, Times.Never());
    }

    [Fact]
    public async Task PrepareMutation_AsksForSignOnTheCurrentTask()
    {
        // Arrange
        InstanceInternal instance = await CreateInstanceInTask();
        DataElement formData = await CreateFormData(instance, "stored");

        // Act
        await PrepareOk(instance, SignOnly(Sign(UserSignee(), formData.Id)));

        // Assert
        _pdp.VerifyAsked(
            question =>
                question.Action == AuthorizationActions.Sign
                && question.Task == _taskId
                && question.InstanceGuid == instance.Id,
            Times.Once()
        );
    }

    [Theory]
    [InlineData(PrepareRefusal.WithoutInstanceVersion, 400, "invalid_mutation_request")]
    [InlineData(PrepareRefusal.AtAnOlderInstanceVersion, 412, "instance_version_mismatch")]
    [InlineData(PrepareRefusal.InstanceProcessing, 409, "process_status_conflict")]
    [InlineData(PrepareRefusal.WithNeitherWritesNorSign, 400, "invalid_mutation_request")]
    [InlineData(PrepareRefusal.SigneeWithoutUserIdOrSystemUserId, 400, "invalid_mutation_request")]
    [InlineData(PrepareRefusal.EmptySignatureDataType, 400, "invalid_mutation_request")]
    [InlineData(PrepareRefusal.WithoutDataElementSignatures, 400, "invalid_mutation_request")]
    [InlineData(PrepareRefusal.DataElementIdNotAGuid, 400, "invalid_mutation_request")]
    [InlineData(PrepareRefusal.WithProcessState, 400, "invalid_mutation_request")]
    [InlineData(PrepareRefusal.WithExpectedProcessStatus, 400, "invalid_mutation_request")]
    [InlineData(PrepareRefusal.WithCommitPrepared, 400, "invalid_mutation_request")]
    [InlineData(PrepareRefusal.WithUnknownMember, 400, "invalid_mutation_request")]
    public async Task PrepareMutation_Refused_StagesNothing(
        PrepareRefusal refusal,
        int status,
        string type
    )
    {
        // Arrange
        InstanceInternal instance = await CreateInstanceInTask();
        DataElement formData = await CreateFormData(instance, "stored");
        InstanceMutationPrepareRequest request = UpdateAndSign(formData);
        SignRequest sign = request.Sign ?? new SignRequest();
        int currentVersion = (await ReadVersions(instance)).InstanceVersion;
        MutationHeaders? headers = null;
        Action<JObject>? editJson = null;
        switch (refusal)
        {
            case PrepareRefusal.WithoutInstanceVersion:
                headers = new MutationHeaders();
                break;
            case PrepareRefusal.AtAnOlderInstanceVersion:
                headers = new MutationHeaders(currentVersion - 1);
                break;
            case PrepareRefusal.InstanceProcessing:
                await SetProcessStatus(instance, ProcessStatus.Processing);
                break;
            case PrepareRefusal.WithNeitherWritesNorSign:
                request = new InstanceMutationPrepareRequest();
                break;
            case PrepareRefusal.SigneeWithoutUserIdOrSystemUserId:
                sign.Signee = new Signee { PersonNumber = "01017012345" };
                break;
            case PrepareRefusal.EmptySignatureDataType:
                sign.SignatureDocumentDataType = " ";
                break;
            case PrepareRefusal.WithoutDataElementSignatures:
                sign.DataElementSignatures = null;
                break;
            case PrepareRefusal.DataElementIdNotAGuid:
                sign.DataElementSignatures[0].DataElementId = "not-a-guid";
                break;
            case PrepareRefusal.WithProcessState:
                editJson = json => json["processState"] = new JObject { ["events"] = new JArray() };
                break;
            case PrepareRefusal.WithExpectedProcessStatus:
                editJson = json => json["expectedProcessStatus"] = "idle";
                break;
            case PrepareRefusal.WithCommitPrepared:
                editJson = json =>
                    json["commitPrepared"] = new JObject { ["id"] = Guid.NewGuid().ToString() };
                break;
            case PrepareRefusal.WithUnknownMember:
                editJson = json => json["fromANewerApp"] = true;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(refusal), refusal, null);
        }

        StagedState before = await ReadStagedState(instance);

        // Act
        ActionResult<InstanceMutationPrepareResponse> result = await Prepare(
            instance,
            request,
            EndUser(),
            headers,
            editJson,
            ("form", "final")
        );

        // Assert
        ProblemDetails problem = await ProblemAsserts.AssertProblemAsync(result.Result, status);
        Assert.Equal(type, problem.Type);
        if (refusal == PrepareRefusal.WithNeitherWritesNorSign)
        {
            Assert.Equal("A prepare needs data writes, a sign, or both.", problem.Detail);
        }

        Assert.Equal(before, await ReadStagedState(instance));
    }

    [Fact]
    public async Task PrepareMutation_UnknownMembersInNestedModels_AreIgnoredAsTheAggregateMutationDoes()
    {
        // Arrange
        InstanceInternal instance = await CreateInstanceInTask();
        DataElement formData = await CreateFormData(instance, "draft");

        // Act
        ActionResult<InstanceMutationPrepareResponse> result = await Prepare(
            instance,
            UpdateAndSign(formData),
            EndUser(),
            editJson: json =>
            {
                Assert.IsType<JObject>(json.SelectToken("updateDataElements[0]"))["fromANewerApp"] =
                    new JObject { ["x"] = 1 };
                Assert.IsType<JObject>(json.SelectToken("sign"))["fromANewerApp"] = true;
                Assert.IsType<JObject>(json.SelectToken("sign.signee"))["fromANewerApp"] = "yes";
            },
            parts: ("form", "final")
        );

        // Assert
        CreatedResult created = Assert.IsType<CreatedResult>(result.Result);
        InstanceMutationPrepareResponse response = Assert.IsType<InstanceMutationPrepareResponse>(
            created.Value
        );
        Assert.Equal(
            Sha256("final"),
            Assert
                .Single(Assert.IsType<SignDocument>(response.SignDocument).DataElementSignatures)
                .Sha256Hash
        );
    }

    [Theory]
    [InlineData(UnsignableElement.Missing)]
    [InlineData(UnsignableElement.DeletedByThePrepare)]
    [InlineData(UnsignableElement.HardDeleted)]
    [InlineData(UnsignableElement.TheSignDocumentTheSignReplaces)]
    public async Task PrepareMutation_SignsAnElementTheInstanceWontHave_ReturnsBadRequestAndStagesNothing(
        UnsignableElement element
    )
    {
        // Arrange
        InstanceInternal instance = await CreateInstanceInTask();
        DataElement formData = await CreateFormData(instance, "stored");
        DataElement attachment = await CreateFormData(instance, "attachment");
        InstanceMutationPrepareRequest request = UpdateAndSign(formData);
        string signedId = attachment.Id;
        switch (element)
        {
            case UnsignableElement.Missing:
                signedId = Guid.NewGuid().ToString();
                break;
            case UnsignableElement.DeletedByThePrepare:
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
                Instance signed = await SignAndCommit(instance, formData, _signerUserId);
                signedId = Assert.Single(SignDocuments(signed)).Id;
                await SetProcessStatus(instance, ProcessStatus.Idle);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(element), element, null);
        }

        request.Sign = Sign(UserSignee(), formData.Id, signedId);
        StagedState before = await ReadStagedState(instance);

        // Act
        ActionResult<InstanceMutationPrepareResponse> result = await Prepare(
            instance,
            request,
            EndUser(),
            parts: ("form", "final")
        );

        // Assert
        ProblemDetails problem = await ProblemAsserts.AssertProblemAsync(
            result.Result,
            StatusCodes.Status400BadRequest
        );
        Assert.Equal("invalid_mutation_request", problem.Type);
        Assert.Contains($"Data element {signedId} cannot be signed", problem.Detail);
        Assert.Equal(before, await ReadStagedState(instance));
    }

    [Theory]
    [InlineData("Task_2", _signatureDataType, 409, "task_binding_conflict")]
    [InlineData(_taskId, "undeclared", 400, "data_type_not_declared")]
    public async Task PrepareMutation_SignatureDataTypeNotWritable_IsRefusedAsACreateAndStagesNothing(
        string currentTask,
        string signatureDataType,
        int status,
        string type
    )
    {
        // Arrange
        InstanceInternal instance = await CreateInstanceInTask(currentTask);
        DataElement formData = await CreateFormData(instance, "stored");
        InstanceMutationPrepareRequest request = UpdateAndSign(formData);
        (request.Sign ?? new SignRequest()).SignatureDocumentDataType = signatureDataType;
        StagedState before = await ReadStagedState(instance);

        // Act
        ActionResult<InstanceMutationPrepareResponse> result = await Prepare(
            instance,
            request,
            EndUser(),
            parts: ("form", "final")
        );

        // Assert
        ProblemDetails problem = await ProblemAsserts.AssertProblemAsync(result.Result, status);
        Assert.Equal(type, problem.Type);
        Assert.Equal(before, await ReadStagedState(instance));
    }

    [Fact]
    public async Task DiscardPreparedMutation_ByThePreparer_DiscardsItOnceAndForAll()
    {
        // Arrange
        InstanceInternal instance = await CreateInstanceInTask();
        DataElement formData = await CreateFormData(instance, "stored");
        VisibleState before = await ReadVisibleState(instance);
        InstanceMutationPrepareResponse prepared = await PrepareOk(
            instance,
            SignOnly(Sign(UserSignee(), formData.Id))
        );

        // Act
        ActionResult discarded = await Discard(instance, prepared.Id, EndUser());
        ActionResult discardedAgain = await Discard(instance, prepared.Id, EndUser());
        ActionResult<InstanceMutationResponse> commit = await CommitPrepared(instance, prepared.Id);

        // Assert
        Assert.IsType<NoContentResult>(discarded);
        Assert.IsType<NoContentResult>(discardedAgain);
        ProblemDetails problem = await ProblemAsserts.AssertProblemAsync(
            commit.Result,
            StatusCodes.Status404NotFound
        );
        Assert.Equal("prepared_mutation_not_found", problem.Type);
        Assert.Equal(0, await CountPreparedMutations(instance));
        Assert.Equal(before, await ReadVisibleState(instance));
    }

    [Fact]
    public async Task DiscardPreparedMutation_ByTheApp_DiscardsIt()
    {
        // Arrange
        InstanceInternal instance = await CreateInstanceInTask();
        DataElement formData = await CreateFormData(instance, "stored");
        InstanceMutationPrepareResponse prepared = await PrepareOk(
            instance,
            SignOnly(Sign(UserSignee(), formData.Id))
        );

        // Act
        ActionResult discarded = await Discard(instance, prepared.Id, App());

        // Assert
        Assert.IsType<NoContentResult>(discarded);
        Assert.Equal(0, await CountPreparedMutations(instance));
    }

    [Fact]
    public async Task DiscardPreparedMutation_BySomeoneElse_ReturnsForbiddenAndKeepsIt()
    {
        // Arrange
        InstanceInternal instance = await CreateInstanceInTask();
        DataElement formData = await CreateFormData(instance, "stored");
        InstanceMutationPrepareResponse prepared = await PrepareOk(
            instance,
            SignOnly(Sign(UserSignee(), formData.Id))
        );

        // Act
        ActionResult byAnotherUser = await Discard(instance, prepared.Id, EndUser(1338));
        ActionResult byAnotherOrg = await Discard(instance, prepared.Id, OrgPrincipal("nav"));

        // Assert
        await ProblemAsserts.AssertProblemAsync(byAnotherUser, StatusCodes.Status403Forbidden);
        await ProblemAsserts.AssertProblemAsync(byAnotherOrg, StatusCodes.Status403Forbidden);
        Assert.False((await CommitPreparedOk(instance, prepared.Id)).Replayed);
    }

    [Fact]
    public async Task DiscardPreparedMutation_Unknown_ReturnsNoContent()
    {
        // Arrange
        InstanceInternal instance = await CreateInstanceInTask();

        // Act
        ActionResult discarded = await Discard(instance, Guid.NewGuid(), EndUser());

        // Assert
        Assert.IsType<NoContentResult>(discarded);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CommitMutation_CommitPreparedByAnyoneButTheApp_ReturnsForbiddenAndChangesNothing(
        bool byThePreparer
    )
    {
        // Arrange
        InstanceInternal instance = await CreateInstanceInTask();
        DataElement formData = await CreateFormData(instance, "stored");
        InstanceMutationPrepareResponse prepared = await PrepareOk(
            instance,
            SignOnly(Sign(UserSignee(), formData.Id))
        );
        VisibleState before = await ReadVisibleState(instance);

        // Act
        ActionResult<InstanceMutationResponse> result = await CommitPrepared(
            instance,
            prepared.Id,
            caller: byThePreparer ? EndUser() : OrgPrincipal("nav")
        );

        // Assert
        await ProblemAsserts.AssertProblemAsync(result.Result, StatusCodes.Status403Forbidden);
        Assert.Equal(before, await ReadVisibleState(instance));
        Assert.Equal(1, await CountPreparedMutations(instance));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CommitMutation_InstanceChangedAfterThePrepare_ReturnsPreconditionFailedAndChangesNothing(
        bool withVersionHeaders
    )
    {
        // Arrange
        InstanceInternal instance = await CreateInstanceInTask();
        DataElement formData = await CreateFormData(instance, "stored");
        MutationHeaders prepareVersions = new(
            (await ReadVersions(instance)).InstanceVersion,
            IdempotencyKey: Guid.NewGuid()
        );
        InstanceMutationPrepareResponse prepared = await PrepareOk(
            instance,
            SignOnly(Sign(UserSignee(), formData.Id))
        );
        await CreateFormData(instance, "written after the prepare");
        VisibleState before = await ReadVisibleState(instance);

        // Act
        ActionResult<InstanceMutationResponse> result = await CommitPrepared(
            instance,
            prepared.Id,
            withVersionHeaders ? prepareVersions : new MutationHeaders()
        );

        // Assert
        ProblemDetails problem = await ProblemAsserts.AssertProblemAsync(
            result.Result,
            StatusCodes.Status412PreconditionFailed
        );
        Assert.Equal("instance_version_mismatch", problem.Type);
        Assert.Equal(before, await ReadVisibleState(instance));
    }

    [Fact]
    public async Task CommitMutation_CommitPreparedUnknown_ReturnsNotFound()
    {
        // Arrange
        InstanceInternal instance = await CreateInstanceInTask();
        VisibleState before = await ReadVisibleState(instance);

        // Act
        ActionResult<InstanceMutationResponse> result = await CommitPrepared(
            instance,
            Guid.NewGuid()
        );

        // Assert
        ProblemDetails problem = await ProblemAsserts.AssertProblemAsync(
            result.Result,
            StatusCodes.Status404NotFound
        );
        Assert.Equal("prepared_mutation_not_found", problem.Type);
        Assert.Equal(before, await ReadVisibleState(instance));
    }

    [Fact]
    public async Task CommitMutation_CommitPreparedExpired_ReturnsGoneAndChangesNothing()
    {
        // Arrange
        InstanceInternal instance = await CreateInstanceInTask();
        DataElement formData = await CreateFormData(instance, "stored");
        InstanceMutationPrepareResponse prepared = await PrepareOk(
            instance,
            SignOnly(Sign(UserSignee(), formData.Id))
        );
        await Expire(prepared.Id);
        VisibleState before = await ReadVisibleState(instance);

        // Act
        ActionResult<InstanceMutationResponse> result = await CommitPrepared(instance, prepared.Id);

        // Assert
        ProblemDetails problem = await ProblemAsserts.AssertProblemAsync(
            result.Result,
            StatusCodes.Status410Gone
        );
        Assert.Equal("prepared_mutation_expired", problem.Type);
        Assert.Equal(before, await ReadVisibleState(instance));
    }

    [Fact]
    public async Task CommitMutation_CommitPreparedStoredInAnotherPlanFormat_ReturnsNotFoundAndChangesNothing()
    {
        // Arrange
        InstanceInternal instance = await CreateInstanceInTask();
        DataElement formData = await CreateFormData(instance, "stored");
        InstanceMutationPrepareResponse prepared = await PrepareOk(
            instance,
            SignOnly(Sign(UserSignee(), formData.Id))
        );
        await PostgresUtil.RunSql(
            $"update storage.instance_mutation_prepared set plan_format = plan_format + 1 where id = '{prepared.Id}'"
        );
        VisibleState before = await ReadVisibleState(instance);

        // Act
        ActionResult<InstanceMutationResponse> result = await CommitPrepared(instance, prepared.Id);

        // Assert
        ProblemDetails problem = await ProblemAsserts.AssertProblemAsync(
            result.Result,
            StatusCodes.Status404NotFound
        );
        Assert.Equal("prepared_mutation_not_found", problem.Type);
        Assert.Equal(before, await ReadVisibleState(instance));
    }

    [Fact]
    public async Task CommitMutation_CommitPreparedDiscardedBeforeTheCommitApplies_ReturnsNotFoundAndChangesNothing()
    {
        // Arrange
        InstanceInternal instance = await CreateInstanceInTask();
        DataElement formData = await CreateFormData(instance, "stored");
        InstanceMutationPrepareResponse prepared = await PrepareOk(
            instance,
            SignOnly(Sign(UserSignee(), formData.Id))
        );
        VisibleState before = await ReadVisibleState(instance);
        InterceptingMutationRepository mutationRepository = new(
            _dataElementFixture.InstanceMutationRepo,
            beforeCommitPrepared: async () =>
                Assert.IsType<NoContentResult>(await Discard(instance, prepared.Id, EndUser()))
        );

        // Act
        ActionResult<InstanceMutationResponse> result = await CommitPrepared(
            instance,
            prepared.Id,
            mutationRepository: mutationRepository
        );

        // Assert
        ProblemDetails problem = await ProblemAsserts.AssertProblemAsync(
            result.Result,
            StatusCodes.Status404NotFound
        );
        Assert.Equal("prepared_mutation_not_found", problem.Type);
        Assert.Equal(before, await ReadVisibleState(instance));
    }

    [Fact]
    public async Task CommitMutation_CommitPreparedFailingWhenApplied_CommitsNothingAndKeepsThePreparedMutation()
    {
        // Arrange
        InstanceInternal instance = await CreateInstanceInTask();
        DataElement formData = await CreateFormData(instance, "draft");
        InstanceMutationPrepareResponse prepared = await PrepareOk(
            instance,
            UpdateAndSign(formData),
            parts: ("form", "final")
        );
        InterceptingMutationRepository mutationRepository = new(
            _dataElementFixture.InstanceMutationRepo,
            beforeCommitPrepared: () =>
                PostgresUtil.RunSql(
                    $"update storage.instances set instance_version = instance_version + 1 where alternateid = '{instance.Id}'"
                )
        );
        VisibleState before = await ReadVisibleState(instance);

        // Act
        ActionResult<InstanceMutationResponse> result = await CommitPrepared(
            instance,
            prepared.Id,
            mutationRepository: mutationRepository
        );

        // Assert
        await ProblemAsserts.AssertProblemAsync(
            result.Result,
            StatusCodes.Status412PreconditionFailed
        );
        Assert.Equal(
            before with
            {
                Versions = before.Versions with
                {
                    InstanceVersion = before.Versions.InstanceVersion + 1,
                },
            },
            await ReadVisibleState(instance)
        );
        Assert.Equal(1, await CountPreparedMutations(instance));
        Assert.Empty(await ReadEvents(instance, InstanceEventType.Signed));
    }

    [Fact]
    public async Task CommitMutation_CommitPreparedReplayed_ReturnsTheCommittedResultWithoutCommittingAgain()
    {
        // Arrange
        InstanceInternal instance = await CreateInstanceInTask();
        DataElement formData = await CreateFormData(instance, "draft");
        InstanceMutationPrepareResponse prepared = await PrepareOk(
            instance,
            UpdateAndSign(formData),
            parts: ("form", "final")
        );
        MutationHeaders headers = new(
            (await ReadVersions(instance)).InstanceVersion,
            Guid.NewGuid()
        );
        InstanceMutationResponse first = await CommitPreparedOk(instance, prepared.Id, headers);
        VisibleState afterFirst = await ReadVisibleState(instance);

        // Act
        InstanceMutationResponse replay = await CommitPreparedOk(instance, prepared.Id, headers);

        // Assert
        Assert.True(replay.Replayed);
        Assert.Equal(first.CreatedDataElementIds, replay.CreatedDataElementIds);
        Assert.Equal(
            Assert.Single(SignDocuments(first.Instance)).Id,
            Assert.Single(SignDocuments(replay.Instance)).Id
        );
        Assert.Single(await ReadEvents(instance, InstanceEventType.Signed));
        Assert.Equal(afterFirst, await ReadVisibleState(instance));
    }

    [Fact]
    public async Task CommitMutation_CommitPreparedRacingAnEqualCommit_ReturnsTheCommittedResult()
    {
        // Arrange
        InstanceInternal instance = await CreateInstanceInTask();
        DataElement formData = await CreateFormData(instance, "stored");
        InstanceMutationPrepareResponse prepared = await PrepareOk(
            instance,
            SignOnly(Sign(UserSignee(), formData.Id))
        );
        MutationHeaders headers = new(
            (await ReadVersions(instance)).InstanceVersion,
            Guid.NewGuid()
        );
        InstanceMutationResponse? winner = null;
        InterceptingMutationRepository mutationRepository = new(
            _dataElementFixture.InstanceMutationRepo,
            beforeReadPrepared: async () =>
                winner = await CommitPreparedOk(instance, prepared.Id, headers)
        );

        // Act
        ActionResult<InstanceMutationResponse> result = await CommitPrepared(
            instance,
            prepared.Id,
            headers,
            mutationRepository: mutationRepository
        );

        // Assert
        InstanceMutationResponse replay = Assert.IsType<InstanceMutationResponse>(
            Assert.IsType<OkObjectResult>(result.Result).Value
        );
        Assert.NotNull(winner);
        Assert.True(replay.Replayed);
        Assert.Single(await ReadEvents(instance, InstanceEventType.Signed));
    }

    [Theory]
    [InlineData(CommitWithMore.ProcessState)]
    [InlineData(CommitWithMore.UpdateDataElements)]
    [InlineData(CommitWithMore.DataValues)]
    [InlineData(CommitWithMore.DeleteInstance)]
    [InlineData(CommitWithMore.CallerResult)]
    [InlineData(CommitWithMore.Substatus)]
    [InlineData(CommitWithMore.WithoutId)]
    public async Task CommitMutation_CommitPreparedWithMoreThanTheClaim_ReturnsBadRequestAndChangesNothing(
        CommitWithMore more
    )
    {
        // Arrange
        InstanceInternal instance = await CreateInstanceInTask();
        DataElement formData = await CreateFormData(instance, "stored");
        InstanceMutationPrepareResponse prepared = await PrepareOk(
            instance,
            SignOnly(Sign(UserSignee(), formData.Id))
        );
        InstanceMutationRequest request = CommitRequest(prepared.Id);
        switch (more)
        {
            case CommitWithMore.ProcessState:
                InstanceInternal stored = await _dataElementFixture.InstanceRepo.GetOne(
                    instance.Id,
                    false,
                    CancellationToken.None
                );
                ProcessState claim = stored.Process;
                claim.Status = ProcessStatus.Processing;
                request.ProcessState = new ProcessStateUpdate { State = claim };
                break;
            case CommitWithMore.UpdateDataElements:
                request.UpdateDataElements =
                [
                    new InstanceMutationUpdateDataElement
                    {
                        DataElementId = Guid.Parse(formData.Id),
                        Tags = ["more"],
                    },
                ];
                break;
            case CommitWithMore.DataValues:
                request.DataValues = new Dictionary<string, string> { ["more"] = "yes" };
                break;
            case CommitWithMore.DeleteInstance:
                request.DeleteInstance = new InstanceMutationDeleteInstance { Hard = true };
                break;
            case CommitWithMore.CallerResult:
                request.CallerResult = "more";
                break;
            case CommitWithMore.Substatus:
                request.Substatus = new Substatus { Label = "more" };
                break;
            case CommitWithMore.WithoutId:
                request.CommitPrepared = new InstanceMutationCommitPrepared
                {
                    ProcessStatus = ProcessStatus.Processing,
                };
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(more), more, null);
        }

        VisibleState before = await ReadVisibleState(instance);

        // Act
        ActionResult<InstanceMutationResponse> result = await Commit(
            instance,
            request,
            App(),
            new MutationHeaders(before.Versions.InstanceVersion, Guid.NewGuid())
        );

        // Assert
        ProblemDetails problem = await ProblemAsserts.AssertProblemAsync(
            result.Result,
            StatusCodes.Status400BadRequest
        );
        Assert.Equal("invalid_mutation_request", problem.Type);
        Assert.Equal(before, await ReadVisibleState(instance));
        Assert.Equal(1, await CountPreparedMutations(instance));
    }

    [Fact]
    public async Task CommitMutation_CommitPreparedWithAnotherExpectedStatus_ReturnsConflictAndChangesNothing()
    {
        // Arrange
        InstanceInternal instance = await CreateInstanceInTask();
        DataElement formData = await CreateFormData(instance, "stored");
        InstanceMutationPrepareResponse prepared = await PrepareOk(
            instance,
            SignOnly(Sign(UserSignee(), formData.Id))
        );
        InstanceMutationRequest request = CommitRequest(prepared.Id);
        request.ExpectedProcessStatus = ProcessStatus.Processing;
        VisibleState before = await ReadVisibleState(instance);

        // Act
        ActionResult<InstanceMutationResponse> result = await Commit(instance, request, App());

        // Assert
        ProblemDetails problem = await ProblemAsserts.AssertProblemAsync(
            result.Result,
            StatusCodes.Status409Conflict
        );
        Assert.Equal("process_status_conflict", problem.Type);
        Assert.Equal(before, await ReadVisibleState(instance));
    }

    [Fact]
    public async Task CommitMutation_CommitPreparedWithoutAClaim_KeepsTheProcess()
    {
        // Arrange
        InstanceInternal instance = await CreateInstanceInTask();
        DataElement formData = await CreateFormData(instance, "stored");
        StorageVersions baseVersions = await ReadVersions(instance);
        InstanceMutationPrepareResponse prepared = await PrepareOk(
            instance,
            SignOnly(Sign(UserSignee(), formData.Id))
        );
        InstanceMutationRequest request = CommitRequest(prepared.Id);
        request.CommitPrepared = new InstanceMutationCommitPrepared { Id = prepared.Id };

        // Act
        ActionResult<InstanceMutationResponse> result = await Commit(instance, request, App());

        // Assert
        InstanceMutationResponse committed = Assert.IsType<InstanceMutationResponse>(
            Assert.IsType<OkObjectResult>(result.Result).Value
        );
        Assert.Null(committed.Instance.Process.Status);
        Assert.Single(SignDocuments(committed.Instance));
        Assert.Equal(
            baseVersions with
            {
                InstanceVersion = baseVersions.InstanceVersion + 1,
            },
            await ReadVersions(instance)
        );
    }

    private async Task<Instance> SignAndCommit(
        InstanceInternal instance,
        DataElement formData,
        int userId
    )
    {
        InstanceMutationPrepareResponse prepared = await PrepareOk(
            instance,
            SignOnly(
                Sign(
                    new Signee { UserId = userId.ToString(CultureInfo.InvariantCulture) },
                    formData.Id
                )
            ),
            EndUser(userId)
        );
        return (await CommitPreparedOk(instance, prepared.Id)).Instance;
    }

    private static InstanceMutationPrepareRequest UpdateAndSign(
        DataElement formData,
        params string[] alsoSigned
    ) =>
        new()
        {
            UpdateDataElements =
            [
                new InstanceMutationUpdateDataElement
                {
                    DataElementId = Guid.Parse(formData.Id),
                    ContentPartName = "form",
                },
            ],
            Sign = Sign(UserSignee(), [formData.Id, .. alsoSigned]),
        };

    private static InstanceMutationPrepareRequest SignOnly(SignRequest sign) =>
        new() { Sign = sign };

    private static InstanceMutationRequest CommitRequest(Guid preparedMutationId) =>
        new()
        {
            ExpectedProcessStatus = ProcessStatus.Idle,
            CommitPrepared = new InstanceMutationCommitPrepared
            {
                Id = preparedMutationId,
                ProcessStatus = ProcessStatus.Processing,
            },
        };

    private static Signee UserSignee() => new() { UserId = _signerUserIdText };

    private static SignRequest Sign(Signee signee, params string[] dataElementIds) =>
        new()
        {
            Signee = signee,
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

    private static List<DataElement> SignDocuments(Instance instance) =>
        [.. (instance.Data ?? []).Where(e => e.DataType == _signatureDataType)];

    private static string Sha256(string content) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content)));

    private static ClaimsPrincipal EndUser(int userId = _signerUserId) =>
        PrincipalUtil.GetPrincipal(userId, int.Parse(_partyId, CultureInfo.InvariantCulture), 2);

    private static ClaimsPrincipal App() => OrgPrincipal(_org);

    private static ClaimsPrincipal OrgPrincipal(string org) =>
        new(
            new ClaimsIdentity(
                [
                    new Claim(AltinnCoreClaimTypes.Org, org),
                    new Claim(AltinnCoreClaimTypes.OrgNumber, _orgNumber),
                    new Claim(AltinnCoreClaimTypes.AuthenticationLevel, "3"),
                ],
                "mock-org"
            )
        );

    private static ClaimsPrincipal SystemUser(Guid systemUserId, string ownerOrgNumber) =>
        new(
            new ClaimsIdentity(
                [
                    new Claim(
                        "authorization_details",
                        JsonSerializer.Serialize(
                            new SystemUserClaim
                            {
                                Systemuser_id = [systemUserId.ToString()],
                                Systemuser_org = new OrgClaim { ID = $"0192:{ownerOrgNumber}" },
                                System_id = "the_matrix",
                            }
                        )
                    ),
                    new Claim(AltinnCoreClaimTypes.AuthenticationLevel, "3"),
                ],
                "mock-system-user"
            )
        );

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

    private static Task<int> CountPreparedMutations(InstanceInternal instance) =>
        PostgresUtil.RunCountQuery(
            $"select count(*) from storage.instance_mutation_prepared where instance = '{instance.Id}'"
        );

    private static Task<int> Expire(Guid preparedMutationId) =>
        PostgresUtil.RunSql(
            $"update storage.instance_mutation_prepared set expires = now() - interval '1 second' where id = '{preparedMutationId}'"
        );

    private static Task<int> SetProcessStatus(InstanceInternal instance, ProcessStatus status) =>
        PostgresUtil.RunSql(
            $"update storage.instances set instance = jsonb_set(instance, '{{Process,Status}}', '\"{status.ToString().ToLowerInvariant()}\"'::jsonb) where alternateid = '{instance.Id}'"
        );

    private static Task<int> HardDelete(DataElement dataElement) =>
        PostgresUtil.RunSql(
            $"update storage.dataelements set element = element || '{{\"DeleteStatus\":{{\"IsHardDeleted\":true,\"HardDeleted\":\"2026-01-01T00:00:00Z\"}}}}'::jsonb where alternateid = '{dataElement.Id}'"
        );

    private async Task<StorageVersions> ReadVersions(InstanceInternal instance) =>
        (
            await _dataElementFixture.InstanceRepo.GetOne(
                instance.Id,
                false,
                CancellationToken.None
            )
        ).Versions;

    // What the instance shows: versions, process status, data elements with their content, and events.
    private async Task<VisibleState> ReadVisibleState(InstanceInternal instance)
    {
        InstanceInternal stored = await _dataElementFixture.InstanceRepo.GetOne(
            instance.Id,
            true,
            CancellationToken.None
        );
        List<string> blobs = [];
        foreach (DataElementInternal dataElement in stored.Data.OrderBy(e => e.Id))
        {
            blobs.Add($"{dataElement.Id}={await ReadBlob(dataElement.BlobStoragePath)}");
        }

        return new VisibleState(
            stored.Versions,
            stored.Process?.Status,
            string.Join(";", blobs),
            (await _instanceEventRepository.ListInstanceEvents(instance.Id, null, null, null)).Count
        );
    }

    // What a refused prepare must not leave behind: blob versions, blobs and prepared mutations.
    private async Task<StagedState> ReadStagedState(InstanceInternal instance)
    {
        List<string> blobNames = [];
        await foreach (
            BlobItem blob in GetContainer()
                .GetBlobsAsync(new GetBlobsOptions { Prefix = $"{_appId}/{instance.Id}/" })
        )
        {
            blobNames.Add(blob.Name);
        }

        blobNames.Sort(StringComparer.Ordinal);
        return new StagedState(
            await ReadVisibleState(instance),
            await PostgresUtil.RunCountQuery(
                $"select count(*) from storage.dataelementblobversions where instanceguid = '{instance.Id}'"
            ),
            string.Join(";", blobNames),
            await CountPreparedMutations(instance)
        );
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
        ActionResult<InstanceMutationResponse> result = await Commit(
            instance,
            new InstanceMutationRequest
            {
                CreateDataElements =
                [
                    new InstanceMutationCreateDataElement
                    {
                        DataType = _formDataType,
                        ContentPartName = "created",
                    },
                ],
            },
            App(),
            parts: ("created", content)
        );
        InstanceMutationResponse response = Assert.IsType<InstanceMutationResponse>(
            Assert.IsType<OkObjectResult>(result.Result).Value
        );
        string createdId = Assert.Single(response.CreatedDataElementIds);
        return response.Instance.Data.Single(dataElement => dataElement.Id == createdId);
    }

    private async Task<InstanceMutationPrepareResponse> PrepareOk(
        InstanceInternal instance,
        InstanceMutationPrepareRequest request,
        ClaimsPrincipal? caller = null,
        params (string PartName, string Content)[] parts
    )
    {
        ActionResult<InstanceMutationPrepareResponse> result = await Prepare(
            instance,
            request,
            caller ?? EndUser(),
            parts: parts
        );
        CreatedResult created = Assert.IsType<CreatedResult>(result.Result);
        Assert.EndsWith(
            $"/mutations/prepared/{Assert.IsType<InstanceMutationPrepareResponse>(created.Value).Id}",
            created.Location
        );
        return Assert.IsType<InstanceMutationPrepareResponse>(created.Value);
    }

    private async Task<ActionResult<InstanceMutationPrepareResponse>> Prepare(
        InstanceInternal instance,
        InstanceMutationPrepareRequest request,
        ClaimsPrincipal caller,
        MutationHeaders? headers = null,
        Action<JObject>? editJson = null,
        params (string PartName, string Content)[] parts
    )
    {
        // A prepare is made at the instance version the caller read, so it sends the current one unless a test
        // says otherwise.
        headers ??= new MutationHeaders(
            (await ReadVersions(instance)).InstanceVersion,
            ProcessStateVersion: null
        );
        JObject json = JObject.FromObject(request);
        editJson?.Invoke(json);

        DefaultHttpContext httpContext = SetBody(
            new() { User = caller },
            json.ToString(Formatting.None),
            parts
        );
        return await CreateController(httpContext, mutationRepository: null)
            .PrepareMutation(
                int.Parse(_partyId, CultureInfo.InvariantCulture),
                instance.Id,
                CancellationToken.None,
                headers.InstanceVersion?.ToString(CultureInfo.InvariantCulture),
                headers.ProcessStateVersion?.ToString(CultureInfo.InvariantCulture)
            );
    }

    private async Task<ActionResult> Discard(
        InstanceInternal instance,
        Guid preparedMutationId,
        ClaimsPrincipal caller
    ) =>
        await CreateController(new DefaultHttpContext { User = caller }, mutationRepository: null)
            .DiscardPreparedMutation(
                int.Parse(_partyId, CultureInfo.InvariantCulture),
                instance.Id,
                preparedMutationId,
                CancellationToken.None
            );

    private async Task<InstanceMutationResponse> CommitPreparedOk(
        InstanceInternal instance,
        Guid preparedMutationId,
        MutationHeaders? headers = null
    )
    {
        ActionResult<InstanceMutationResponse> result = await CommitPrepared(
            instance,
            preparedMutationId,
            headers
        );
        return Assert.IsType<InstanceMutationResponse>(
            Assert.IsType<OkObjectResult>(result.Result).Value
        );
    }

    // The app commits as its acquire does: the versions it read, the step's idempotency key and the claim.
    private async Task<ActionResult<InstanceMutationResponse>> CommitPrepared(
        InstanceInternal instance,
        Guid preparedMutationId,
        MutationHeaders? headers = null,
        ClaimsPrincipal? caller = null,
        IInstanceMutationRepository? mutationRepository = null
    )
    {
        StorageVersions versions = await ReadVersions(instance);
        return await Commit(
            instance,
            CommitRequest(preparedMutationId),
            caller ?? App(),
            headers
                ?? new MutationHeaders(
                    versions.InstanceVersion,
                    Guid.NewGuid(),
                    versions.ProcessStateVersion
                ),
            mutationRepository
        );
    }

    private async Task<ActionResult<InstanceMutationResponse>> Commit(
        InstanceInternal instance,
        InstanceMutationRequest request,
        ClaimsPrincipal caller,
        MutationHeaders? headers = null,
        IInstanceMutationRepository? mutationRepository = null,
        params (string PartName, string Content)[] parts
    )
    {
        headers ??= new MutationHeaders();
        DefaultHttpContext httpContext = SetBody(
            new() { User = caller },
            JsonConvert.SerializeObject(request),
            parts
        );
        return await CreateController(httpContext, mutationRepository)
            .CommitMutation(
                int.Parse(_partyId, CultureInfo.InvariantCulture),
                instance.Id,
                CancellationToken.None,
                headers.InstanceVersion?.ToString(CultureInfo.InvariantCulture),
                headers.ProcessStateVersion?.ToString(CultureInfo.InvariantCulture),
                headers.IdempotencyKey?.ToString()
            );
    }

    private static DefaultHttpContext SetBody(
        DefaultHttpContext httpContext,
        string json,
        (string PartName, string Content)[] parts
    )
    {
        if (parts.Length == 0)
        {
            SetJsonMutationRequest(httpContext, json);
        }
        else
        {
            SetMultipartMutationRequest(
                httpContext,
                json,
                [.. parts.Select(part => CreateFormFile(part.PartName, "file.txt", part.Content))]
            );
        }

        return httpContext;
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
            AuthorizationServiceFactory.Create(_pdp, _dataElementFixture.InstanceRepo, httpContext),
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

    private sealed record MutationHeaders(
        int? InstanceVersion = null,
        Guid? IdempotencyKey = null,
        int? ProcessStateVersion = null
    );

    private sealed record VisibleState(
        StorageVersions Versions,
        ProcessStatus? ProcessStatus,
        string BlobsByDataElementId,
        int EventCount
    );

    private sealed record StagedState(
        VisibleState Visible,
        int BlobVersionCount,
        string BlobNames,
        int PreparedMutationCount
    );

    /// <summary>
    /// Delegates to the database, after running a step before reading or committing a prepared mutation, as when
    /// another request acts on it in between.
    /// </summary>
    private sealed class InterceptingMutationRepository(
        IInstanceMutationRepository inner,
        Func<Task>? beforeReadPrepared = null,
        Func<Task>? beforeCommitPrepared = null
    ) : IInstanceMutationRepository
    {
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

        public Task<int> DeleteExpiredMutationRecords(
            DateTime createdBeforeUtc,
            int batchSize = 10_000,
            CancellationToken cancellationToken = default
        ) => inner.DeleteExpiredMutationRecords(createdBeforeUtc, batchSize, cancellationToken);

        public Task<InstanceMutationApplyResult> Apply(
            Guid instanceGuid,
            long instanceInternalId,
            InstanceMutationCommit mutation,
            CancellationToken cancellationToken = default
        ) => inner.Apply(instanceGuid, instanceInternalId, mutation, cancellationToken);

        public Task<InstanceMutationApplyResult> Prepare(
            Guid instanceGuid,
            long instanceInternalId,
            Guid preparedMutationId,
            string preparedBy,
            DateTime expires,
            InstanceMutationCommit mutation,
            IReadOnlyList<PreparedFileScan> fileScans,
            CancellationToken cancellationToken = default
        ) =>
            inner.Prepare(
                instanceGuid,
                instanceInternalId,
                preparedMutationId,
                preparedBy,
                expires,
                mutation,
                fileScans,
                cancellationToken
            );

        public async Task<PreparedInstanceMutation> ReadPrepared(
            Guid instanceGuid,
            Guid preparedMutationId,
            CancellationToken cancellationToken = default
        )
        {
            if (beforeReadPrepared is not null)
            {
                await beforeReadPrepared();
            }

            return await inner.ReadPrepared(instanceGuid, preparedMutationId, cancellationToken);
        }

        public Task DeletePrepared(
            Guid instanceGuid,
            Guid preparedMutationId,
            CancellationToken cancellationToken = default
        ) => inner.DeletePrepared(instanceGuid, preparedMutationId, cancellationToken);

        public async Task<InstanceMutationApplyResult> CommitPrepared(
            InstanceInternal instance,
            PreparedInstanceMutation prepared,
            ProcessState claimedProcess,
            Guid? idempotencyKey,
            CancellationToken cancellationToken = default
        )
        {
            if (beforeCommitPrepared is not null)
            {
                await beforeCommitPrepared();
            }

            return await inner.CommitPrepared(
                instance,
                prepared,
                claimedProcess,
                idempotencyKey,
                cancellationToken
            );
        }
    }
}
