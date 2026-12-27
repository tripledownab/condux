using System.Collections.Concurrent;
using System.Text.Json;
using Xunit;

namespace Condux.Sdk.Tests;

/// <summary>
/// Parallel work inside one request. Every task a request starts flows the same request scope, so the
/// scope has to take concurrent writes and captures. Without its lock this workload threw out of
/// <see cref="ConduxScope.SetTag"/>, dropped captures that met a write mid-merge and lost tags, in nearly
/// every round. It can only show the race on a machine with more than one core.
/// </summary>
[Collection("scope")] // the process-level scope is shared state, so these must not interleave with others
public class ScopeConcurrencyTests : IDisposable
{
    private const int Rounds = 20;
    private const int Width = 400;

    public void Dispose() => ConduxScope.Clear();

    [Fact]
    public async Task Parallel_writers_inside_one_request_neither_throw_nor_lose_writes()
    {
        ConduxScope.Clear();
        var handler = new LastBodyHandler();
        var client = new ConduxClient(new ConduxOptions { Dsn = "http://pub123@relay.test/7", Transport = handler, MaxRetries = 0 });
        var thrown = new ConcurrentBag<string>();
        var dropped = new ConcurrentBag<string>();

        for (var round = 0; round < Rounds; round++)
        {
            using (ConduxScope.BeginRequest())
            {
                await Parallel.ForEachAsync(Enumerable.Range(0, Width), async (i, _) =>
                {
                    try
                    {
                        ConduxScope.SetTag($"t{i}", i.ToString());
                        ConduxScope.AddBreadcrumb($"step {i}");
                    }
                    catch (Exception e)
                    {
                        thrown.Add(e.Message);
                    }
                    if (i % 10 == 0 && await client.CaptureMessageAsync("tick") is { Ok: false } result)
                    {
                        dropped.Add(result.Error ?? "?");
                    }
                });

                await client.CaptureMessageAsync("final");
                Assert.Equal(Width, TagCount(handler.Last!));
            }
        }

        Assert.Empty(thrown);
        Assert.Empty(dropped);
    }

    private static int TagCount(string body) =>
        JsonDocument.Parse(body).RootElement.GetProperty("tags").EnumerateObject().Count();

    private sealed class LastBodyHandler : HttpMessageHandler
    {
        public string? Last { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Last = await request.Content!.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(System.Net.HttpStatusCode.Accepted);
        }
    }
}
