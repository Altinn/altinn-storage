using Microsoft.AspNetCore.Mvc;

namespace Altinn.Platform.Storage.Extensions;

/// <summary>
/// Extensions on <see cref="ControllerBase"/>.
/// </summary>
internal static class ControllerBaseExtensions
{
    /// <summary>
    /// Answers with <paramref name="problem"/> the way <see cref="ControllerBase.Problem(string, string, int?, string, string, System.Collections.Generic.IDictionary{string, object})"/>
    /// does, so the <see cref="Microsoft.AspNetCore.Mvc.Infrastructure.ProblemDetailsFactory"/> adds the
    /// <c>traceId</c> and fills in defaults, as for every other problem the controllers return.
    /// </summary>
    internal static ObjectResult Problem(this ControllerBase controller, ProblemDetails problem) =>
        controller.Problem(
            problem.Detail,
            problem.Instance,
            problem.Status,
            problem.Title,
            problem.Type,
            problem.Extensions
        );
}
