using System.Collections.Generic;
using Altinn.Platform.Storage.Configuration;
using Azure.Monitor.OpenTelemetry.Exporter;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using OpenTelemetry;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace Altinn.Platform.Storage.Telemetry;

/// <summary>
/// Sets up logging, metrics and tracing with OpenTelemetry.
/// </summary>
internal static class TelemetryExtensions
{
    /// <summary>
    /// Adds OpenTelemetry logging, metrics and tracing, and the exporters that are configured: Azure Monitor
    /// when an Application Insights connection string is given, and OTLP when
    /// <c>OTEL_EXPORTER_OTLP_ENDPOINT</c> is set.
    /// </summary>
    internal static WebApplicationBuilder AddTelemetry(
        this WebApplicationBuilder builder,
        string applicationInsightsConnectionString
    )
    {
        builder.Logging.AddOpenTelemetry(logging =>
        {
            logging.IncludeFormattedMessage = true;
            logging.IncludeScopes = true;
        });

        IServiceCollection services = builder.Services;
        GeneralSettings generalSettings = builder.Configuration.GetGeneralSettings();

        var attributes = new List<KeyValuePair<string, object>>(2)
        {
            KeyValuePair.Create("service.name", (object)"platform-storage"),
        };

        services
            .AddOpenTelemetry()
            // The environment variable detector comes last so that OTEL_SERVICE_NAME and
            // OTEL_RESOURCE_ATTRIBUTES take precedence over the attributes above.
            .ConfigureResource(resourceBuilder =>
                resourceBuilder.AddAttributes(attributes).AddEnvironmentVariableDetector()
            )
            .WithMetrics(metrics =>
            {
                metrics.AddAspNetCoreInstrumentation();
                metrics.AddMeter(
                    "Microsoft.AspNetCore.Hosting",
                    "Microsoft.AspNetCore.Server.Kestrel",
                    "System.Net.Http",
                    Metrics.Meter.Name
                );
            })
            .WithTracing(tracing =>
            {
                if (builder.Environment.IsDevelopment())
                {
                    tracing.SetSampler(new AlwaysOnSampler());
                }

                tracing.AddAspNetCoreInstrumentation();

                tracing.AddHttpClientInstrumentation();

                tracing.AddNpgsql();

                tracing.AddProcessor(
                    new RequestFilterProcessor(generalSettings, new HttpContextAccessor())
                );
            });

        if (!string.IsNullOrEmpty(applicationInsightsConnectionString))
        {
            AddAzureMonitorExporters(services, applicationInsightsConnectionString);
        }

        if (!string.IsNullOrWhiteSpace(builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]))
        {
            services.AddOpenTelemetry().UseOtlpExporter();
        }

        return builder;
    }

    private static void AddAzureMonitorExporters(
        IServiceCollection services,
        string applicationInsightsConnectionString
    )
    {
        services.Configure<OpenTelemetryLoggerOptions>(logging =>
            logging.AddAzureMonitorLogExporter(o =>
            {
                o.ConnectionString = applicationInsightsConnectionString;
                o.EnableTraceBasedLogsSampler = false;
            })
        );
        services.ConfigureOpenTelemetryMeterProvider(metrics =>
            metrics.AddAzureMonitorMetricExporter(o =>
            {
                o.ConnectionString = applicationInsightsConnectionString;
            })
        );
        services.ConfigureOpenTelemetryTracerProvider(tracing =>
            tracing.AddAzureMonitorTraceExporter(o =>
            {
                o.ConnectionString = applicationInsightsConnectionString;
                o.SamplingRatio = 1.0f;
                o.TracesPerSecond = null;
            })
        );
    }
}
