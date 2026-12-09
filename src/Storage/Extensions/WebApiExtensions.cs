using Altinn.Platform.Storage.Health;
using Altinn.Platform.Storage.OpenApi;
using Altinn.Platform.Storage.Telemetry;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Altinn.Platform.Storage.Extensions;

/// <summary>
/// Sets up the MVC controllers, health checks and the request pipeline.
/// </summary>
internal static class WebApiExtensions
{
    /// <summary>
    /// Adds the controllers, problem details and health checks.
    /// </summary>
    internal static WebApplicationBuilder AddWebApi(this WebApplicationBuilder builder)
    {
        IServiceCollection services = builder.Services;

        services.AddControllersWithViews().AddNewtonsoftJson();
        services.AddProblemDetails();
        services.AddHealthChecks().AddCheck<HealthCheck>("storage_health_check");

        // Registered after the controllers, because it adds an MVC filter and an action descriptor provider.
        services.AddAspNetCoreMetricsEnricher();

        return builder;
    }

    /// <summary>
    /// Adds the middleware and maps the controllers and the health check endpoint.
    /// </summary>
    internal static WebApplication UseRequestPipeline(this WebApplication app)
    {
        if (app.Environment.IsDevelopment() || app.Environment.IsStaging())
        {
            app.UseDeveloperExceptionPage();
        }
        else
        {
            app.UseExceptionHandler("/storage/api/v1/error");
        }

        if (app.Environment.IsDevelopment())
        {
            app.UseSwagger();
            app.UseSwaggerUI(SwaggerExtensions.ConfigureSwaggerUI);
        }

        app.UseRouting();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapControllers();
        app.MapHealthChecks("/health");

        return app;
    }
}
