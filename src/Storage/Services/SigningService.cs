#nullable disable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Altinn.Platform.Storage.Helpers;
using Altinn.Platform.Storage.Interface.Enums;
using Altinn.Platform.Storage.Interface.Models;
using Altinn.Platform.Storage.Models;
using Altinn.Platform.Storage.Repository;
using Microsoft.Extensions.Logging;

namespace Altinn.Platform.Storage.Services;

/// <summary>
/// Service class with business logic related to signing
/// </summary>
public class SigningService : ISigningService
{
    private readonly IApplicationRepository _applicationRepository;
    private readonly IBlobRepository _blobRepository;
    private readonly ILogger<SigningService> _logger;
    private readonly IDataService _dataService;
    private readonly IApplicationService _applicationService;
    private readonly IInstanceEventService _instanceEventService;
    private readonly IInstanceMutationRepository _instanceMutationRepository;
    private static readonly JsonSerializerOptions _jsonSerializerOptions = new(
        JsonSerializerOptions.Web
    )
    {
        WriteIndented = true,
    };

    /// <summary>
    /// Initializes a new instance of the <see cref="SigningService"/> class.
    /// </summary>
    public SigningService(
        IDataService dataService,
        IApplicationService applicationService,
        IInstanceEventService instanceEventService,
        IInstanceMutationRepository instanceMutationRepository,
        IApplicationRepository applicationRepository,
        IBlobRepository blobRepository,
        ILogger<SigningService> logger
    )
    {
        _dataService = dataService;
        _applicationService = applicationService;
        _instanceEventService = instanceEventService;
        _instanceMutationRepository = instanceMutationRepository;
        _applicationRepository = applicationRepository;
        _blobRepository = blobRepository;
        _logger = logger;
    }

    /// <summary>
    /// Validates a sign request as both the sign endpoint and an aggregate instance mutation's sign take it.
    /// </summary>
    /// <returns>Null when the request is valid, otherwise the error to answer with.</returns>
    public static ServiceError ValidateSignRequest(SignRequest signRequest)
    {
        if (
            string.IsNullOrEmpty(signRequest?.Signee?.UserId)
            && signRequest?.Signee?.SystemUserId is null
        )
        {
            return new ServiceError(
                400,
                "The 'UserId' or 'SystemUserId' parameter must be defined for signee."
            );
        }

        return null;
    }

    /// <inheritdoc/>
    public async Task<SignDocumentCreateResult> CreateSignDocument(
        InstanceInternal instance,
        SignRequest signRequest,
        string performedBy,
        int? expectedInstanceVersion,
        int? expectedProcessStateVersion,
        CancellationToken cancellationToken
    )
    {
        if (instance == null)
        {
            return SignDocumentCreateResult.Failure(new ServiceError(404, "Instance not found"));
        }

        Guid instanceGuid = instance.Id;
        StorageVersions currentVersions = instance.Versions;
        if (
            expectedInstanceVersion is not null
            && expectedInstanceVersion != currentVersions.InstanceVersion
        )
        {
            throw new InstanceVersionMismatchException(
                currentVersions.InstanceVersion,
                currentVersions.ProcessStateVersion
            );
        }

        if (
            expectedProcessStateVersion is not null
            && expectedProcessStateVersion != currentVersions.ProcessStateVersion
        )
        {
            throw new ProcessStateVersionMismatchException(
                currentVersions.InstanceVersion,
                currentVersions.ProcessStateVersion
            );
        }

        ProcessStatusHelper.EnsureExpectedStatus(instance);

        Application app = await _applicationRepository.FindOne(
            instance.AppId,
            instance.Org,
            cancellationToken
        );
        if (app is null)
        {
            return SignDocumentCreateResult.Failure(
                new ServiceError(404, $"Cannot find application {instance.AppId} in storage"),
                currentVersions
            );
        }

        (bool validDataType, ServiceError serviceError) =
            _applicationService.ValidateDataTypeForApp(
                app,
                signRequest.SignatureDocumentDataType,
                instance.Process.CurrentTask?.ElementId
            );
        if (!validDataType)
        {
            return SignDocumentCreateResult.Failure(serviceError, currentVersions);
        }

        (SignDocument signDocument, serviceError) = await CreateSignDocument(
            instanceGuid,
            signRequest,
            DateTime.UtcNow,
            dataElementId =>
                _dataService.GenerateSha256Hash(
                    instance.Org,
                    instanceGuid,
                    dataElementId,
                    app.StorageAccountNumber
                )
        );
        if (signDocument is null)
        {
            return SignDocumentCreateResult.Failure(serviceError, currentVersions);
        }

        IReadOnlyList<SignDocDownloadResult> existingSignDocuments =
            await FindExistingSignDocumentsForSignee(
                instance,
                app,
                signRequest.SignatureDocumentDataType,
                signDocument.SigneeInfo,
                cancellationToken
            );

        StagedDataElementBlob stagedDataElement = await StageSignDocument(
            instance,
            app,
            signRequest,
            signDocument,
            performedBy,
            cancellationToken
        );

        bool applyAttempted = false;
        InstanceMutationApplyResult applyResult;
        try
        {
            List<InstanceEvent> instanceEvents =
            [
                _instanceEventService.BuildInstanceEvent(InstanceEventType.Signed, instance),
            ];
            foreach (SignDocDownloadResult existingSignDocument in existingSignDocuments)
            {
                instanceEvents.Add(
                    _instanceEventService.BuildInstanceEvent(
                        InstanceEventType.Deleted,
                        instance,
                        existingSignDocument.DataElement
                    )
                );
            }

            InstanceMutationCommit mutation = new(
                [stagedDataElement.DataElement],
                [],
                [
                    .. existingSignDocuments.Select(
                        existingSignDocument => new InstanceMutationDataElementDelete(
                            existingSignDocument.DataElement,
                            IgnoreLock: true
                        )
                    ),
                ],
                instance,
                [],
                expectedInstanceVersion,
                currentVersions.ProcessStateVersion,
                instanceEvents,
                LastChanged: signDocument.SignedTime,
                LastChangedBy: performedBy
            );

            applyAttempted = true;
            applyResult = await _instanceMutationRepository.Apply(
                instanceGuid,
                instance.InternalId,
                mutation,
                cancellationToken
            );
        }
        catch (StorageVersionMismatchException)
        {
            await _dataService.DeleteStagedDataElementBlob(
                instance,
                stagedDataElement.DataElement,
                app.StorageAccountNumber
            );
            throw;
        }
        catch (Exception exception)
        {
            if (!applyAttempted || DataService.IndicatesDefiniteRollback(exception))
            {
                await _dataService.DeleteStagedDataElementBlob(
                    instance,
                    stagedDataElement.DataElement,
                    app.StorageAccountNumber
                );
            }

            throw;
        }

        InstanceInternal updatedInstance = applyResult.Instance;

        foreach (SignDocDownloadResult existingSignDocument in existingSignDocuments)
        {
            await _dataService.CleanupDeletedDataElementBlobs(
                updatedInstance,
                existingSignDocument.DataElement,
                app.StorageAccountNumber,
                CancellationToken.None
            );
        }

        return SignDocumentCreateResult.Success(updatedInstance.Versions);
    }

    /// <inheritdoc/>
    public async Task<(
        PreparedSignDocument SignDocument,
        ServiceError ServiceError
    )> PrepareSignDocument(
        InstanceInternal instance,
        Application application,
        SignRequest signRequest,
        IReadOnlyDictionary<Guid, string> signedBlobStoragePaths,
        DateTime signedTime,
        CancellationToken cancellationToken
    )
    {
        (SignDocument signDocument, ServiceError serviceError) = await CreateSignDocument(
            instance.Id,
            signRequest,
            signedTime,
            dataElementId =>
                _dataService.GenerateBlobSha256Hash(
                    instance.Org,
                    dataElementId,
                    signedBlobStoragePaths[dataElementId],
                    application.StorageAccountNumber
                )
        );
        if (signDocument is null)
        {
            return (null, serviceError);
        }

        IReadOnlyList<SignDocDownloadResult> existingSignDocuments =
            await FindExistingSignDocumentsForSignee(
                instance,
                application,
                signRequest.SignatureDocumentDataType,
                signDocument.SigneeInfo,
                cancellationToken
            );

        // The sign deletes the signee's earlier sign document, so that document cannot be among the signed elements.
        if (
            existingSignDocuments.FirstOrDefault(existingSignDocument =>
                signedBlobStoragePaths.ContainsKey(existingSignDocument.DataElement.Id)
            ) is
            { } signedSignDocument
        )
        {
            return (
                null,
                new ServiceError(
                    400,
                    $"Data element {signedSignDocument.DataElement.Id} cannot be signed: the sign replaces it."
                )
            );
        }

        Signee signee = signRequest.Signee;
        StagedDataElementBlob stagedDataElement = await StageSignDocument(
            instance,
            application,
            signRequest,
            signDocument,
            string.IsNullOrEmpty(signee.UserId) ? signee.SystemUserId?.ToString() : signee.UserId,
            cancellationToken
        );

        return (
            new PreparedSignDocument(
                stagedDataElement,
                [
                    .. existingSignDocuments.Select(existingSignDocument =>
                        existingSignDocument.DataElement
                    ),
                ]
            ),
            null
        );
    }

    private async Task<IReadOnlyList<SignDocDownloadResult>> FindExistingSignDocumentsForSignee(
        InstanceInternal instance,
        Application application,
        string signDocDataType,
        Signee signee,
        CancellationToken cancellationToken
    )
    {
        List<DataElementInternal> signingDocDataElements = instance
            .Data?.Where(x => x.DataType == signDocDataType)
            .ToList()
            ?? [];

        List<Task<SignDocDownloadResult>> downloadAndDeserializeSignDocumentTasks =
            signingDocDataElements
                .Select(async dataElement =>
                {
                    try
                    {
                        await using Stream stream = await _blobRepository.ReadBlob(
                            instance.Org,
                            dataElement.BlobStoragePath,
                            application.StorageAccountNumber,
                            cancellationToken
                        );
                        var signDocument = await JsonSerializer.DeserializeAsync<SignDocument>(
                            stream,
                            cancellationToken: cancellationToken
                        );
                        return new SignDocDownloadResult
                        {
                            DataElement = dataElement,
                            SignDocument = signDocument,
                        };
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(
                            ex,
                            "Error reading or deserializing blob for DataElement {DataElementId} while checking for existing signature.",
                            dataElement.Id
                        );
                        return null;
                    }
                })
                .ToList();

        SignDocDownloadResult[] results = await Task.WhenAll(
            downloadAndDeserializeSignDocumentTasks
        );

        List<SignDocDownloadResult> existingSignDocuments = [];
        foreach (SignDocDownloadResult result in results)
        {
            if (
                result?.SignDocument is null
                || !SigneesAreEqual(result.SignDocument.SigneeInfo, signee)
            )
            {
                continue;
            }

            _logger.LogInformation(
                "Sign document already exists for this signee and will be replaced. Data element id: {DataElementId}",
                result.DataElement.Id
            );

            existingSignDocuments.Add(result);
        }

        return existingSignDocuments;
    }

    private static async Task<(
        SignDocument SignDocument,
        ServiceError ServiceError
    )> CreateSignDocument(
        Guid instanceGuid,
        SignRequest signRequest,
        DateTime signedTime,
        Func<Guid, Task<(string FileHash, ServiceError ServiceError)>> generateSha256Hash
    )
    {
        var signDocument = new SignDocument
        {
            InstanceGuid = instanceGuid.ToString(),
            SignedTime = signedTime,
            SigneeInfo = new Signee
            {
                UserId = signRequest.Signee.UserId,
                PersonNumber = signRequest.Signee.PersonNumber,
                OrganisationNumber = signRequest.Signee.OrganisationNumber,
                SystemUserId = signRequest.Signee.SystemUserId,
            },
        };

        foreach (
            SignRequest.DataElementSignature dataElementSignature in signRequest.DataElementSignatures
        )
        {
            (string base64Sha256Hash, ServiceError serviceError) = await generateSha256Hash(
                Guid.Parse(dataElementSignature.DataElementId)
            );
            if (string.IsNullOrEmpty(base64Sha256Hash))
            {
                return (null, serviceError);
            }

            signDocument.DataElementSignatures.Add(
                new SignDocument.DataElementSignature
                {
                    DataElementId = dataElementSignature.DataElementId,
                    Sha256Hash = base64Sha256Hash,
                    Signed = dataElementSignature.Signed,
                }
            );
        }

        signDocument.Id = Guid.NewGuid().ToString();
        return (signDocument, null);
    }

    private async Task<StagedDataElementBlob> StageSignDocument(
        InstanceInternal instance,
        Application application,
        SignRequest signRequest,
        SignDocument signDocument,
        string createdBy,
        CancellationToken cancellationToken
    )
    {
        using var fileStream = new MemoryStream();
        await JsonSerializer.SerializeAsync(
            fileStream,
            signDocument,
            _jsonSerializerOptions,
            cancellationToken
        );

        fileStream.Position = 0;
        return await _dataService.StageDataElementBlob(
            instance,
            fileStream,
            new DataElementCreateOptions
            {
                DataElementId = Guid.Parse(signDocument.Id),
                DataType = signRequest.SignatureDocumentDataType,
                ContentType = "application/json",
                Filename = $"{signRequest.SignatureDocumentDataType}.json",
                Created = signDocument.SignedTime,
                CreatedBy = createdBy,
                GeneratedFromTask = signRequest.GeneratedFromTask,
                Locked = true,
            },
            application.StorageAccountNumber,
            cancellationToken
        );
    }

    private static bool SigneesAreEqual(Signee signee1, Signee signee2) =>
        signee1 is not null
        && signee2 is not null
        && signee1.UserId == signee2.UserId
        && signee1.SystemUserId == signee2.SystemUserId
        && signee1.PersonNumber == signee2.PersonNumber
        && signee1.OrganisationNumber == signee2.OrganisationNumber;

    private sealed record SignDocDownloadResult
    {
        public DataElementInternal DataElement { get; init; }

        public SignDocument SignDocument { get; init; }
    }
}
