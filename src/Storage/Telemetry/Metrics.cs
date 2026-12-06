#nullable disable

using System.Diagnostics.Metrics;

namespace Altinn.Platform.Storage.Telemetry;

/// <summary>
/// Metrics
/// </summary>
internal static class Metrics
{
    /// <summary>
    /// Metrics for this application
    /// </summary>
    public static readonly Meter Meter = new("Altinn.Platform.Storage");

    /// <summary>
    /// Counts the requests to instance endpoints whose token lacks the API scope the endpoint requires, by
    /// client (<c>client.id</c>) and outcome (<c>scope_check</c>: <c>missing_builtin</c> or
    /// <c>missing_app</c>), whether or not they are refused. The request's trace has the details.
    /// </summary>
    public static readonly Counter<long> MissingScopes = Meter.CreateCounter<long>(
        "storage.instance.missing_scopes",
        "{request}",
        "Requests to instance endpoints whose token lacks the required API scope."
    );
}
