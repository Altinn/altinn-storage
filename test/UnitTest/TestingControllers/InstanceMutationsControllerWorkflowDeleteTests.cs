using System;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;
using Altinn.Common.AccessToken.Services;
using Altinn.Common.PEP.Interfaces;
using Altinn.Platform.Storage.Controllers;
using Altinn.Platform.Storage.Helpers;
using Altinn.Platform.Storage.Interface.Enums;
using Altinn.Platform.Storage.Interface.Models;
using Altinn.Platform.Storage.Models;
using Altinn.Platform.Storage.Repository;
using Altinn.Platform.Storage.Services;
using Altinn.Platform.Storage.UnitTest.Fixture;
using Altinn.Platform.Storage.UnitTest.Mocks;
using Altinn.Platform.Storage.UnitTest.Mocks.Authentication;
using Altinn.Platform.Storage.UnitTest.Mocks.Repository;
using Altinn.Platform.Storage.UnitTest.Utils;
using Altinn.Platform.Storage.Wrappers;
using AltinnCore.Authentication.JwtCookie;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Newtonsoft.Json;
using Wolverine;
using Xunit;

namespace Altinn.Platform.Storage.UnitTest.TestingControllers;

[Collection("StoragePostgreSQL")]
public class InstanceMutationsControllerWorkflowDeleteTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HardDeleteWhileProcessing_ReplaysUntilConfirmation_ThenReleasesTheInstance(
        bool deleteDataElement
    )
    {
        await using TestApplicationFactory<InstanceMutationsController> factory = new();
        await using var host = factory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<
                    IPostConfigureOptions<JwtCookieOptions>,
                    JwtCookiePostConfigureOptionsStub
                >();
                services.AddSingleton<IPublicSigningKeyProvider, PublicSigningKeyProviderMock>();
                services.AddSingleton(Mock.Of<IKeyVaultClientWrapper>());
                services.AddSingleton(Mock.Of<IMessageBus>());
                services.AddSingleton(new Mock<IPDP>().SetupPermit().Object);
                services.AddSingleton<IApplicationRepository, ApplicationRepositoryMock>();
                services.AddSingleton(Mock.Of<IDataService>());
            })
        );
        using HttpClient client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            PrincipalUtil.GetOrgToken("ttd")
        );
        using var scope = host.Services.CreateScope();
        var instances = scope.ServiceProvider.GetRequiredService<IInstanceRepository>();
        DateTime ended = new(2026, 6, 7, 8, 9, 10, DateTimeKind.Utc);
        InstanceInternal instance = await instances.Create(
            new InstanceInternal
            {
                InstanceOwner = new InstanceOwner { PartyId = "1337" },
                Org = "ttd",
                AppId = "ttd/sensitive-data",
                Status = new InstanceStatus { IsArchived = true, Archived = ended },
                Process = new ProcessState { Ended = ended },
                LastChanged = ended,
                LastChangedBy = "ttd",
            },
            CancellationToken.None
        );
        instance = await instances.GetOne(instance.Id, true, CancellationToken.None);
        Guid dataElementId = Guid.NewGuid();
        if (deleteDataElement)
        {
            await scope
                .ServiceProvider.GetRequiredService<IDataRepository>()
                .Create(
                    new DataElementInternal
                    {
                        Id = dataElementId,
                        InstanceGuid = instance.Id,
                        DataType = "model",
                        LastChanged = ended,
                        LastChangedBy = "ttd",
                    },
                    instance.InternalId
                );
        }

        instance.Process.Status = ProcessStatus.Processing;
        instance = await instances.Update(instance, [nameof(InstanceInternal.Process)]);
        string url = $"/storage/api/v1/instances/1337/{instance.Id}/mutations";
        async Task<HttpResponseMessage> Save(
            InstanceMutationRequest request,
            StorageVersions versions,
            Guid key
        )
        {
            using HttpRequestMessage message = new(HttpMethod.Post, url)
            {
                Content = JsonContent.Create(request),
            };
            message.Headers.Add(StorageHeaders.IdempotencyKey, key.ToString());
            message.Headers.Add(
                StorageHeaders.IfInstanceVersionMatch,
                versions.InstanceVersion.ToString(CultureInfo.InvariantCulture)
            );
            message.Headers.Add(
                StorageHeaders.IfProcessStateVersionMatch,
                versions.ProcessStateVersion.ToString(CultureInfo.InvariantCulture)
            );
            return await client.SendAsync(message);
        }

        Guid deleteKey = Guid.NewGuid();
        InstanceMutationRequest delete = new()
        {
            ExpectedProcessStatus = ProcessStatus.Processing,
            DeleteInstance = new() { Hard = true },
            DeleteDataElements = deleteDataElement
                ? [new() { DataElementId = dataElementId }]
                : null,
            CallerResult = "deleted",
        };
        var deleted = await ReadResponse(await Save(delete, instance.Versions, deleteKey));
        Assert.False(deleted.Replayed);
        Assert.True(deleted.Instance.Status.IsHardDeleted);
        Assert.Equal(ProcessStatus.Processing, deleted.Instance.Process.Status);
        Assert.Empty(deleted.Instance.Data);

        var replay = await ReadResponse(await Save(delete, instance.Versions, deleteKey));
        Assert.True(replay.Replayed);
        Assert.Equal(delete.CallerResult, replay.CallerResult);
        Assert.Equal(deleted.Instance.Status.HardDeleted, replay.Instance.Status.HardDeleted);

        var afterDelete = await instances.GetOne(instance.Id, true, CancellationToken.None);
        Assert.Equal(
            instance.Versions.ProcessStateVersion,
            afterDelete.Versions.ProcessStateVersion
        );
        var confirmed = await ReadResponse(
            await Save(
                new()
                {
                    ExpectedProcessStatus = ProcessStatus.Processing,
                    AddCompleteConfirmation = true,
                },
                afterDelete.Versions,
                Guid.NewGuid()
            )
        );
        Assert.Equal("ttd", Assert.Single(confirmed.Instance.CompleteConfirmations).StakeholderId);
        Assert.Equal(ProcessStatus.Processing, confirmed.Instance.Process.Status);
        using var stale = await Save(delete, instance.Versions, deleteKey);
        Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);

        var afterConfirmation = await instances.GetOne(instance.Id, true, CancellationToken.None);
        afterConfirmation.Process.Status = ProcessStatus.Idle;
        var released = await ReadResponse(
            await Save(
                new()
                {
                    ExpectedProcessStatus = ProcessStatus.Processing,
                    ProcessState = new() { State = afterConfirmation.Process },
                },
                afterConfirmation.Versions,
                Guid.NewGuid()
            )
        );
        Assert.Equal(ProcessStatus.Idle, released.Instance.Process.Status);
        Assert.True(released.Instance.Status.IsHardDeleted);
        Assert.Equal(ended, released.Instance.Process.Ended);
        Assert.Single(released.Instance.CompleteConfirmations);
    }

    private static async Task<InstanceMutationResponse> ReadResponse(HttpResponseMessage response)
    {
        using (response)
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return Assert.IsType<InstanceMutationResponse>(
                JsonConvert.DeserializeObject<InstanceMutationResponse>(
                    await response.Content.ReadAsStringAsync()
                )
            );
        }
    }
}
