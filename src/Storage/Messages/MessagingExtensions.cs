using System;
using Altinn.Platform.Storage.Configuration;
using Altinn.Platform.Storage.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wolverine;
using Wolverine.AzureServiceBus;

namespace Altinn.Platform.Storage.Messages;

/// <summary>
/// Sets up messaging with Wolverine.
/// </summary>
internal static class MessagingExtensions
{
    /// <summary>
    /// Adds the outbox service and Wolverine. Outside Development, messages are sent to Azure Service
    /// Bus. In Development, they are handled in local queues.
    /// </summary>
    internal static WebApplicationBuilder AddMessaging(this WebApplicationBuilder builder)
    {
        IServiceCollection services = builder.Services;
        bool isDevelopment = builder.Environment.IsDevelopment();
        WolverineSettings? wolverineSettings = builder
            .Configuration.GetSection("WolverineSettings")
            .Get<WolverineSettings>();

        services.AddHostedService<OutboxService>();

        services.AddWolverine(opts =>
        {
            if (!isDevelopment)
            {
                // Send every message through the bus instead of handling it in this process.
                opts.Policies.DisableConventionalLocalRouting();

                opts.UseAzureServiceBus(
                        wolverineSettings?.ServiceBusConnectionString
                            ?? throw new InvalidOperationException(
                                "WolverineSettings:ServiceBusConnectionString is missing."
                            )
                    )
                    .ConfigureSenders(s =>
                    {
                        // A new message id for every send, so that Service Bus duplicate detection
                        // never drops a command that the outbox sends again.
                        s.CustomizeOutgoingMessagesOfType<SyncInstanceToDialogportenCommand>(
                            (envelope, cmd) =>
                            {
                                envelope.Id = Guid.NewGuid();
                            }
                        );
                    })
                    // Let Wolverine create missing queues the first time they are used.
                    .AutoProvision();

                opts.PublishMessage<SyncInstanceToDialogportenCommand>()
                    .ToAzureServiceBusQueue("altinn.dialogportenadapter.webapi");
            }
            else
            {
                // One local queue per message namespace, handling one message at a time.
                opts.Policies.ConfigureConventionalLocalRouting()
                    .Named(type => type.Namespace!)
                    .CustomizeQueues(
                        (type, listener) =>
                        {
                            listener.Sequential();
                        }
                    );
            }
        });

        return builder;
    }
}
