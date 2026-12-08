#nullable disable

using System.Diagnostics;
using System.Threading;
using Altinn.Platform.Storage.UnitTest.Utils;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry.Trace;

namespace Altinn.Platform.Storage.UnitTest.Fixture;

public sealed class TestApplicationFactory<TEntryPoint> : WebApplicationFactory<TEntryPoint>
    where TEntryPoint : class
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        ServiceUtil.EnsureDatabaseMigrated();

        IConfiguration configuration = new ConfigurationBuilder().AddTestSettings().Build();
        builder.ConfigureAppConfiguration(
            (hostingContext, config) =>
            {
                config.AddConfiguration(configuration);
            }
        );
        builder.ConfigureTestServices(
            (services) =>
            {
                // A handler with a finite lifetime is tracked by a process-wide timer that keeps the
                // host's service provider reachable after the host is disposed, so every host a test
                // run creates would stay in memory for the handler lifetime.
                services.ConfigureHttpClientDefaults(httpClient =>
                    httpClient.SetHandlerLifetime(Timeout.InfiniteTimeSpan)
                );

                services.AddSingleton<RequestTracker>();
                services.AddSingleton<IStartupFilter, TestTelemetry.RequestIdStartupFilter>();

                ConcurrentList<Activity> traces = [];
                services.AddSingleton(new TestTelemetry(traces));
                services
                    .AddOpenTelemetry()
                    .WithTracing(tracing => tracing.AddInMemoryExporter(traces));
            }
        );
    }
}
