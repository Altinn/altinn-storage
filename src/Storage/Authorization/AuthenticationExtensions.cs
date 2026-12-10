using System;
using Altinn.Platform.Storage.Configuration;
using AltinnCore.Authentication.JwtCookie;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.Tokens;

namespace Altinn.Platform.Storage.Authorization;

/// <summary>
/// Sets up authentication.
/// </summary>
internal static class AuthenticationExtensions
{
    /// <summary>
    /// Adds JwtCookie authentication as the default scheme.
    /// </summary>
    internal static WebApplicationBuilder AddJwtCookieAuthentication(
        this WebApplicationBuilder builder
    )
    {
        GeneralSettings generalSettings = builder.Configuration.GetGeneralSettings();
        bool isDevelopment = builder.Environment.IsDevelopment();

        builder
            .Services.AddAuthentication(JwtCookieDefaults.AuthenticationScheme)
            .AddJwtCookie(JwtCookieDefaults.AuthenticationScheme, options =>
            {
                options.JwtCookieName = generalSettings.RuntimeCookieName;
                options.MetadataAddress = generalSettings.OpenIdWellKnownEndpoint;
                options.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuerSigningKey = true,
                    ValidateIssuer = false,
                    ValidateAudience = false,
                    RequireExpirationTime = true,
                    ValidateLifetime = true,
                    ClockSkew = TimeSpan.Zero,
                };

                if (isDevelopment)
                {
                    options.RequireHttpsMetadata = false;
                }
            });

        return builder;
    }
}
