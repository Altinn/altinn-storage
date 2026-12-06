#nullable disable

using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;

namespace Altinn.Platform.Storage.Configuration;

/// <summary>
/// Configuration object used to hold general settings for the storage application.
/// </summary>
public class GeneralSettings
{
    /// <summary>
    /// Open Id Connect Well known endpoint. Related to JSON WEB token validation.
    /// </summary>
    public string OpenIdWellKnownEndpoint { get; set; }

    /// <summary>
    /// Hostname
    /// </summary>
    public string Hostname { get; set; }

    /// <summary>
    /// Name of the cookie for runtime
    /// </summary>
    public string RuntimeCookieName { get; set; }

    /// <summary>
    /// Gets or sets the URI for the SBL Bridge Authorization API.
    /// </summary>
    public Uri BridgeApiAuthorizationEndpoint { get; set; }

    /// <summary>
    /// Gets or sets the URI for the SBL Bridge Authorization API.
    /// </summary>
    public Uri BridgeApiCorrespondenceEndpoint { get; set; }

    /// <summary>
    /// Gets or sets the scopes for Instance Read.
    /// </summary>
    public List<string> InstanceReadScope { get; set; }

    /// <summary>
    /// Gets or sets the scope for storage sync adapters.
    /// </summary>
    public string InstanceSyncAdapterScope { get; set; }

    /// <summary>
    /// Gets or sets the cache lifetime for text resources.
    /// </summary>
    public int TextResourceCacheLifeTimeInSeconds { get; set; }

    /// <summary>
    /// Gets or sets the cache lifetime for application title dictionary.
    /// </summary>
    public int AppTitleCacheLifeTimeInSeconds { get; set; }

    /// <summary>
    /// Gets or sets the cache lifetime for application metadata document.
    /// </summary>
    public int AppMetadataCacheLifeTimeInSeconds { get; set; }

    /// <summary>
    /// Gets or sets a semicolon separated white list of IP addresses for the migration controller
    /// </summary>
    public string MigrationIpWhiteList { get; set; }

    /// <summary>
    /// Gets or sets the URI for the ondemand API
    /// </summary>
    public string OndemandEndpoint { get; set; }

    /// <summary>
    /// Gets or sets the URI for the pdf generator
    /// </summary>
    public string PdfGeneratorEndpoint { get; set; }

    /// <summary>
    /// Gets or sets whether to use Ttd as service owner for environements without "normal" service owners
    /// </summary>
    public bool A2UseTtdAsServiceOwner { get; set; }

    /// <summary>
    /// Gets or sets whether to disable telemetry for migration. Is true by default. Is intended to
    /// be set to false on demand by manipulating the aks yaml config in the target environment.
    /// </summary>
    public bool DisableTelemetryForMigration { get; set; } = true;

    /// <summary>
    /// Gets or sets whether to use write as an action when authorizing A2 search requests.
    /// </summary>
    public bool AuthorizeA2ListInstancesWrite { get; set; } = false;

    /// <summary>
    /// Gets or sets whether to use delete as an action when authorizing A2 search requests.
    /// </summary>
    public bool AuthorizeA2ListInstancesDelete { get; set; } = true;

    /// <summary>
    /// Gets or sets whether to use sign as an action when authorizing A2 search requests.
    /// </summary>
    public bool AuthorizeA2ListInstancesSign { get; set; } = true;

    /// <summary>
    /// Gets or sets whether to disable Altinn 2 endpoints.
    /// </summary>
    public bool DisableA2Endpoints { get; set; } = false;

    /// <summary>
    /// Gets or sets the url to organisations on CDN
    /// </summary>
    public string OrganisationsUrl { get; set; }

    /// <summary>
    /// Gets or sets the cache lifetime for the Altinn CDN organisation list.
    /// </summary>
    public int OrganisationsCacheLifeTimeInSeconds { get; set; } = 600;

    /// <summary>
    /// Gets or sets how long, in seconds, a blob read URL for the file scanner works. A download that started
    /// before the URL expires continues to the end. The value must be from 1 to 3600, which Storage checks at
    /// startup.
    /// </summary>
    [Range(1, 3600)]
    public int FileScanReadUrlLifetimeSeconds { get; set; } = 300;

    /// <summary>
    /// Gets or sets which API scope checks on instance endpoints refuse a request. A missing scope that is not
    /// refused is still recorded on the request's trace and the missing scope metric.
    /// </summary>
    public InstanceScopeEnforcement InstanceScopeEnforcement { get; set; }
}

/// <summary>
/// Which API scope checks on instance endpoints refuse a request. Each level enforces everything the one
/// before it does. A check that is not enforced is still recorded on the request's trace and the missing scope
/// metric. When the app's metadata can't be loaded, <see cref="RecordOnly"/> checks the built-in scopes
/// instead, and the other levels fail the request.
/// </summary>
public enum InstanceScopeEnforcement
{
    /// <summary>
    /// Nothing is refused. A missing scope is only recorded.
    /// </summary>
    RecordOnly,

    /// <summary>
    /// A token without a scope that the app defines in <c>apiScopes</c> is refused. A missing built-in scope is
    /// only recorded.
    /// </summary>
    AppScopes,

    /// <summary>
    /// Every check is enforced: the app's scopes and the built-in scopes (<c>altinn:instances.*</c> for users,
    /// <c>altinn:serviceowner/instances.*</c> for service owners).
    /// </summary>
    All,
}
