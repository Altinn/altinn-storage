using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Xunit;

namespace Altinn.Platform.Storage.UnitTest.Fixture;

internal sealed class TestTelemetry
{
    /// <summary>
    /// The request header and trace tag that identify the requests of a test client, see
    /// <see cref="IdentifyRequests"/> and <see cref="RequestIdStartupFilter"/>.
    /// </summary>
    public const string RequestIdName = "X-Test-Request-Id";

    /// <summary>
    /// The traces of the requests to every test host in the process, as they end.
    /// </summary>
    public ConcurrentList<Activity> Traces { get; }

    public TestTelemetry(ConcurrentList<Activity> traces)
    {
        Traces = traces;
    }

    /// <summary>
    /// Gives <paramref name="client"/> an id of its own, sent with each of its requests, so
    /// <see cref="AssertScopeCheckAsync"/> can find their traces among those of other hosts in the process.
    /// </summary>
    public static void IdentifyRequests(HttpClient client) =>
        client.DefaultRequestHeaders.Add(RequestIdName, Guid.NewGuid().ToString("N"));

    /// <summary>
    /// Asserts that the client that sent the request of <paramref name="response"/>, passed to
    /// <see cref="IdentifyRequests"/>, has sent exactly one request, and that its trace has the scope check outcome
    /// <paramref name="expectedOutcome"/> and the scope level <paramref name="expectedAccess"/>.
    /// </summary>
    public async Task AssertScopeCheckAsync(
        HttpResponseMessage response,
        string expectedOutcome,
        string expectedAccess
    )
    {
        const int maxAttempts = 10;
        const int delayMs = 10;

        IEnumerable<string>? values = null;
        Assert.True(
            response.RequestMessage?.Headers.TryGetValues(RequestIdName, out values) == true,
            $"The request has no {RequestIdName} header."
        );
        string requestId = values!.Single();

        string[] outcomes = [];
        for (int attempt = 0; attempt < maxAttempts; attempt++)
        {
            outcomes = GetScopeChecks(requestId);
            if (outcomes.Length > 0)
            {
                break;
            }

            await Task.Delay(delayMs);
        }

        Assert.Equal([$"{expectedOutcome}/{expectedAccess}"], outcomes);
    }

    private string[] GetScopeChecks(string requestId) =>
        [
            .. Traces
                .Where(trace => trace.GetTagItem(RequestIdName) as string == requestId)
                .Select(trace =>
                    trace.GetTagItem("scope_check") is string outcome
                        ? $"{outcome}/{trace.GetTagItem("scope_access")}"
                        : "none"
                ),
        ];

    /// <summary>
    /// Copies the <see cref="RequestIdName"/> header of a request to a tag on the request's trace.
    /// </summary>
    internal sealed class RequestIdStartupFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) =>
            app =>
            {
                app.Use(
                    (context, nextMiddleware) =>
                    {
                        string? requestId = context.Request.Headers[RequestIdName];
                        if (!string.IsNullOrEmpty(requestId))
                        {
                            context
                                .Features.Get<IHttpActivityFeature>()
                                ?.Activity.SetTag(RequestIdName, requestId);
                        }

                        return nextMiddleware(context);
                    }
                );
                next(app);
            };
    }
}
