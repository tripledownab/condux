using System.Text.Json;
using Xunit;

namespace Condux.Sdk.Tests;

// Drives sdks/conformance/scope-layers.tsv: how a request scope layers over the process scope, in every
// SDK that has one. Events go through the public capture path, so what is checked is what the relay
// would receive.
[Collection("scope")] // the process-level scope is shared state, so these must not interleave with others
public class ScopeConformanceTests : IDisposable
{
    private const string None = "<none>";

    public void Dispose() => ConduxScope.Clear();

    [Fact]
    public void The_fixture_loaded()
    {
        // A fixture that failed to load reads exactly like one every case passed, so a floor is asserted.
        Assert.True(ReadCases().Count >= 15, "scope-layers.tsv looks truncated");
    }

    [Fact]
    public async Task Every_case()
    {
        foreach (var row in ReadCases())
        {
            var (name, process, request) = (row[0], row[1], row[2]);
            var handler = new RecordingHandler();
            var client = new ConduxClient(new ConduxOptions { Dsn = "http://pub123@relay.test/7", Transport = handler });
            ConduxScope.Clear();
            Apply(process);
            using (ConduxScope.BeginRequest())
            {
                Apply(request);
                await client.CaptureMessageAsync("inside");
            }
            await client.CaptureMessageAsync("after");

            var inside = Describe(handler.Bodies[0]);
            var after = Describe(handler.Bodies[1]);
            Assert.True((row[3], row[4], row[5]) == inside, $"{name}: inside the request was {inside}");
            Assert.True((row[6], row[7], row[8]) == after, $"{name}: after was {after}");
        }
    }

    private static List<string[]> ReadCases() =>
        File.ReadAllLines(FixturePath())
            .Where(line => line.Trim().Length > 0 && !line.StartsWith('#'))
            .Select(line => line.Split('\t'))
            .ToList();

    private static void Apply(string steps)
    {
        if (steps == None)
        {
            return;
        }
        foreach (var step in steps.Split(','))
        {
            if (step == "clear")
            {
                ConduxScope.Clear();
                continue;
            }
            var target = step[..step.IndexOf('=')];
            var value = step[(step.IndexOf('=') + 1)..];
            var cleared = value.Length == 0;
            if (target == "user")
            {
                ConduxScope.SetUser(cleared ? null : new ConduxUser { Id = value });
            }
            else if (target.StartsWith("tag:", StringComparison.Ordinal))
            {
                ConduxScope.SetTag(target[4..], cleared ? null : value);
            }
            else if (target.StartsWith("ctx:", StringComparison.Ordinal))
            {
                ConduxScope.SetContext(target[4..], cleared ? null : new Dictionary<string, object?> { ["value"] = value });
            }
            else
            {
                throw new InvalidOperationException($"unknown step {step}");
            }
        }
    }

    private static (string User, string Tags, string Contexts) Describe(string body)
    {
        var root = JsonDocument.Parse(body).RootElement;
        var user = root.TryGetProperty("user", out var u) ? u.GetProperty("id").GetString()! : None;
        var tags = root.TryGetProperty("tags", out var t)
            ? string.Join(",", t.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal).Select(p => $"{p.Name}={p.Value.GetString()}"))
            : None;
        var contexts = root.TryGetProperty("contexts", out var c)
            ? string.Join(",", c.EnumerateObject().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal))
            : None;
        return (user, tags, contexts);
    }

    private static string FixturePath()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "sdks", "conformance", "scope-layers.tsv");
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }
        throw new FileNotFoundException("sdks/conformance/scope-layers.tsv not found above the test binary.");
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Bodies.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            return new HttpResponseMessage(System.Net.HttpStatusCode.Accepted);
        }
    }
}
