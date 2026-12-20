using System.Text;
using Condux.Storage.SourceMaps;
using Condux.Core.Events;
using Condux.Core.SourceMaps;
using Condux.IntegrationTests.Fixtures;
using Condux.Storage.Postgres;
using Npgsql;
using Xunit;

namespace Condux.IntegrationTests;

/// <summary>
/// End-to-end read-time symbolication (ADR-0028): with a source map recorded in Postgres + (faked) object
/// storage, FrameSymbolicator rewrites a minified in-app frame to its original file/line/column + function
/// + source line, resolving the map by debugId (a debug_meta image matching the frame's abs_path). Also
/// verifies an unmatched frame is left untouched.
/// </summary>
[Trait("Category", "Integration")]
public sealed class FrameSymbolicatorTest(PostgresFixture pg) : IClassFixture<PostgresFixture>
{
    // The hand-verified map from the decoder tests: generated (line 1, col 5) -> src/app.ts (line 2, col 3), "boom".
    private const string Map =
        """{"version":3,"sources":["src/app.ts"],"sourcesContent":["const a = 1;\nfunction boom() {\n  throw new Error();\n}\n"],"names":["boom"],"mappings":"AAAA,CAEA;KAAGA"}""";

    [Fact]
    public async Task Symbolicates_a_minified_frame_via_debug_id()
    {
        var projectId = await ProjectSeed.CreateProjectAsync(pg.ConnectionString);
        var artifacts = new SourceMapArtifactRepository(pg.ConnectionString);

        const string objectKey = "sourcemaps/by-debug-id/abc123";
        await artifacts.RecordAsync(
            projectId, "app@1.4.2", dist: null, debugId: "abc123", filename: "app.min.js",
            objectKey: objectKey, byteSize: Map.Length);
        var symbolicator = new FrameSymbolicator(artifacts, new InMemoryMapStore(Encoding.UTF8.GetBytes(Map), objectKey));

        var result = await symbolicator.SymbolicateAsync(projectId, MinifiedEvent(
            debugId: "abc123", codeFile: "https://app/js/app.min.js", absPath: "https://app/js/app.min.js"));

        var frame = Assert.Single(Assert.Single(result.Exceptions).Stacktrace!.Frames);
        Assert.Equal("src/app.ts", frame.Filename);
        Assert.Equal(3, frame.Lineno); // original line 2 (0-based) -> 1-based
        Assert.Equal(4, frame.Colno); // original column 3 (0-based) -> 1-based
        Assert.Equal("boom", frame.Function);
        Assert.Equal("  throw new Error();", frame.ContextLine);
    }

    [Fact]
    public async Task A_line_from_an_installed_package_is_not_the_apps_own_code()
    {
        // The minified chunk was in-app as a whole, but this line came from a dependency. Left in-app, the
        // Conductor would try to fix a file under node_modules, and the issue page would highlight library
        // code as the culprit.
        const string dependencyMap =
            """{"version":3,"sources":["turbopack:///[project]/node_modules/.pnpm/clsx@2.1.1/node_modules/clsx/dist/clsx.mjs"],"sourcesContent":["const a = 1;\nfunction boom() {\n  throw new Error();\n}\n"],"names":["boom"],"mappings":"AAAA,CAEA;KAAGA"}""";
        var projectId = await ProjectSeed.CreateProjectAsync(pg.ConnectionString);
        var artifacts = new SourceMapArtifactRepository(pg.ConnectionString);
        const string objectKey = "sourcemaps/by-debug-id/dep";
        await artifacts.RecordAsync(
            projectId, "app@1.4.2", dist: null, debugId: "dep", filename: "app.min.js",
            objectKey: objectKey, byteSize: dependencyMap.Length);
        var symbolicator = new FrameSymbolicator(
            artifacts, new InMemoryMapStore(Encoding.UTF8.GetBytes(dependencyMap), objectKey));

        var result = await symbolicator.SymbolicateAsync(projectId, MinifiedEvent(
            debugId: "dep", codeFile: "https://app/js/app.min.js", absPath: "https://app/js/app.min.js"));

        var frame = Assert.Single(Assert.Single(result.Exceptions).Stacktrace!.Frames);
        Assert.Equal("node_modules/.pnpm/clsx@2.1.1/node_modules/clsx/dist/clsx.mjs", frame.Filename);
        Assert.False(frame.InApp);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_line_the_map_lists_as_ignored_is_not_the_apps_own_code(bool listed)
    {
        // Turbopack lists its generated wrappers in ignoreList, and their paths look like the app's own: a
        // build of the dashboard named them <component>.tsx/__nextjs-internal-proxy.mjs followed by an encoded
        // suffix, in its server maps. Only the list says so.
        var map = $$"""{"version":3,"sources":["turbopack:///[project]/web/app/providers.tsx/__nextjs-internal-proxy.mjs"],{{(listed ? "\"ignoreList\":[0]," : "")}}"sourcesContent":["const a = 1;\nfunction boom() {\n  throw new Error();\n}\n"],"names":["boom"],"mappings":"AAAA,CAEA;KAAGA"}""";
        var projectId = await ProjectSeed.CreateProjectAsync(pg.ConnectionString);
        var artifacts = new SourceMapArtifactRepository(pg.ConnectionString);
        var objectKey = $"sourcemaps/by-debug-id/proxy-{listed}";
        await artifacts.RecordAsync(
            projectId, "app@1.4.2", dist: null, debugId: $"proxy-{listed}", filename: "app.min.js",
            objectKey: objectKey, byteSize: map.Length);
        var symbolicator = new FrameSymbolicator(
            artifacts, new InMemoryMapStore(Encoding.UTF8.GetBytes(map), objectKey));

        var result = await symbolicator.SymbolicateAsync(projectId, MinifiedEvent(
            debugId: $"proxy-{listed}", codeFile: "https://app/js/app.min.js", absPath: "https://app/js/app.min.js"));

        var frame = Assert.Single(Assert.Single(result.Exceptions).Stacktrace!.Frames);
        Assert.Equal("web/app/providers.tsx/__nextjs-internal-proxy.mjs", frame.Filename);
        Assert.Equal(!listed, frame.InApp);
    }

    // A page of events from one release names the same map in every event. It used to be fetched and
    // parsed once per event; the call now shares one cache across them.
    [Fact]
    public async Task A_page_of_events_sharing_a_map_reads_it_once()
    {
        var projectId = await ProjectSeed.CreateProjectAsync(pg.ConnectionString);
        var artifacts = new SourceMapArtifactRepository(pg.ConnectionString);
        const string objectKey = "sourcemaps/by-debug-id/shared";
        await artifacts.RecordAsync(
            projectId, "app@1.4.2", dist: null, debugId: "shared", filename: "app.min.js",
            objectKey: objectKey, byteSize: Map.Length);
        var store = new CountingMapStore(new InMemoryMapStore(Encoding.UTF8.GetBytes(Map), objectKey));
        using var recorder = new TestMetrics.SymbolicationRecorder();
        var symbolication = new EventSymbolication(
            new FrameSymbolicator(artifacts, store), native: null, dartTypes: null, proguard: null, recorder.Metrics,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<EventSymbolication>.Instance);
        var page = Enumerable.Range(0, 3).Select(i => new Condux.Storage.ClickHouse.StoredEvent(
            $"e{i}", "", "error", "", "TypeError", "", System.Text.Json.JsonSerializer.Serialize(MinifiedEvent(
                debugId: "shared", codeFile: "https://app/js/app.min.js", absPath: "https://app/js/app.min.js"))))
            .ToList();

        var result = await symbolication.SymbolicateAsync(projectId, page);

        Assert.Equal(1, store.Gets);
        Assert.All(result, stored => Assert.Contains("src/app.ts", stored.Payload, StringComparison.Ordinal));
        // One call is timed once, however many events it carries, and nothing failed.
        Assert.Equal("condux.symbolication.duration", Assert.Single(recorder.Measurements).Instrument);
    }

    private sealed class CountingMapStore(IObjectStore inner) : IObjectStore
    {
        public int Gets { get; private set; }

        public Task PutAsync(string key, ReadOnlyMemory<byte> content, string contentType, CancellationToken ct = default) =>
            inner.PutAsync(key, content, contentType, ct);

        public Task<byte[]?> GetAsync(string key, CancellationToken ct = default)
        {
            Gets++;
            return inner.GetAsync(key, ct);
        }
    }

    [Fact]
    public async Task A_map_that_cannot_be_read_leaves_the_fix_its_raw_frames()
    {
        // The fix paths call this before building a context. A broken store must cost the run its
        // symbolication, never the run itself.
        var projectId = await ProjectSeed.CreateProjectAsync(pg.ConnectionString);
        var artifacts = new SourceMapArtifactRepository(pg.ConnectionString);
        await artifacts.RecordAsync(
            projectId, "app@1.4.2", dist: null, debugId: "broken", filename: "app.min.js",
            objectKey: "sourcemaps/by-debug-id/broken", byteSize: 1);
        using var recorder = new TestMetrics.SymbolicationRecorder();
        var symbolication = new EventSymbolication(
            new FrameSymbolicator(artifacts, new UnreachableMapStore()), native: null, dartTypes: null, proguard: null, recorder.Metrics,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<EventSymbolication>.Instance);
        var raw = MinifiedEvent(
            debugId: "broken", codeFile: "https://app/js/app.min.js", absPath: "https://app/js/app.min.js");

        var result = await symbolication.SymbolicateAsync(projectId, raw);

        Assert.Same(raw, result);
        // Counted, so a broken store is alerted on rather than only logged.
        Assert.Equal(("condux.symbolication.failures", 1d, "source-map"),
            Assert.Single(recorder.Measurements, m => m.Instrument == "condux.symbolication.failures"));
        Assert.Single(recorder.Measurements, m => m.Instrument == "condux.symbolication.duration");
    }

    [Fact]
    public async Task A_map_that_never_arrives_leaves_the_fix_its_raw_frames()
    {
        // A store that stops answering must cost the fix its symbolication after a bounded wait, not hold the
        // caller until the store recovers. No budget is passed, so this is the default the manual fix path
        // and the readers get; the consumer's drain passes a shorter one (below).
        var (projectId, raw) = await SeedSlowMapAsync();
        using var recorder = new TestMetrics.SymbolicationRecorder();
        var symbolication = SlowSymbolication(new HangingMapStore(), recorder.Metrics);

        var result = await symbolication.SymbolicateAsync(projectId, raw).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Same(raw, result);
        // The wait is what the drain paid, so it is measured, and the budget running out counts as a failure.
        Assert.Contains(recorder.Measurements, m => m == ("condux.symbolication.failures", 1d, "source-map"));
        var waited = Assert.Single(recorder.Measurements, m => m.Instrument == "condux.symbolication.duration");
        Assert.True(waited.Value >= 5, $"recorded {waited.Value}s for a call that waited out its budget");
    }

    [Fact]
    public async Task A_caller_that_passes_a_shorter_budget_gets_the_raw_frames_within_it()
    {
        // The consumer's drain passes its own shorter wait; the read path above keeps the longer one.
        var (projectId, raw) = await SeedSlowMapAsync();
        using var recorder = new TestMetrics.SymbolicationRecorder();
        var symbolication = SlowSymbolication(new HangingMapStore(), recorder.Metrics);

        var budget = TimeSpan.FromSeconds(1);
        var result = await symbolication.SymbolicateAsync(projectId, raw, budget)
            .WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Same(raw, result);
        var waited = Assert.Single(recorder.Measurements, m => m.Instrument == "condux.symbolication.duration");
        Assert.InRange(waited.Value, TimerBounds.ToLowerBound(budget).TotalSeconds, 5);
    }

    [Fact]
    public async Task A_fix_request_the_caller_abandons_is_not_answered_with_raw_frames()
    {
        // Only the budget running out means "go ahead without maps". The caller's own cancellation is
        // passed on, so a request that is gone does not carry on building a fix.
        var (projectId, raw) = await SeedSlowMapAsync();
        var store = new HangingMapStore();
        using var caller = new CancellationTokenSource();
        using var recorder = new TestMetrics.SymbolicationRecorder();

        var call = SlowSymbolication(store, recorder.Metrics)
            .SymbolicateAsync(projectId, raw, cancellationToken: caller.Token);
        await store.Reached.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await caller.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call.WaitAsync(TimeSpan.FromSeconds(30)));
        // A caller that left is not the store failing, so nothing is counted against it.
        Assert.Empty(recorder.Measurements);
    }

    private async Task<(long ProjectId, Event Raw)> SeedSlowMapAsync()
    {
        var projectId = await ProjectSeed.CreateProjectAsync(pg.ConnectionString);
        await new SourceMapArtifactRepository(pg.ConnectionString).RecordAsync(
            projectId, "app@1.4.2", dist: null, debugId: "slow", filename: "app.min.js",
            objectKey: "sourcemaps/by-debug-id/slow", byteSize: 1);
        return (projectId, MinifiedEvent(
            debugId: "slow", codeFile: "https://app/js/app.min.js", absPath: "https://app/js/app.min.js"));
    }

    private EventSymbolication SlowSymbolication(IObjectStore store, SymbolicationMetrics metrics) => new(
        new FrameSymbolicator(new SourceMapArtifactRepository(pg.ConnectionString), store), native: null, dartTypes: null, proguard: null, metrics,
        Microsoft.Extensions.Logging.Abstractions.NullLogger<EventSymbolication>.Instance);

    [Fact]
    public async Task Leaves_a_frame_untouched_when_no_map_matches()
    {
        var projectId = await ProjectSeed.CreateProjectAsync(pg.ConnectionString);
        var symbolicator = new FrameSymbolicator(
            new SourceMapArtifactRepository(pg.ConnectionString), new InMemoryMapStore([]));

        var result = await symbolicator.SymbolicateAsync(projectId, MinifiedEvent(
            debugId: "missing", codeFile: "https://app/js/app.min.js", absPath: "https://app/js/app.min.js"));

        Assert.Equal("app.min.js", Assert.Single(Assert.Single(result.Exceptions).Stacktrace!.Frames).Filename);
    }

    [Fact]
    public async Task Symbolicates_via_release_and_filename_basename_when_no_debug_id()
    {
        var projectId = await ProjectSeed.CreateProjectAsync(pg.ConnectionString);
        var artifacts = new SourceMapArtifactRepository(pg.ConnectionString);

        const string objectKey = "sourcemaps/by-release/app.min.js";
        await artifacts.RecordAsync(
            projectId, "app@1.4.2", dist: null, debugId: null, filename: "app.min.js",
            objectKey: objectKey, byteSize: Map.Length);
        var symbolicator = new FrameSymbolicator(artifacts, new InMemoryMapStore(Encoding.UTF8.GetBytes(Map), objectKey));

        // No debug images; the frame's abs_path is the full deployed URL with a cache-buster query, so the
        // basename ("app.min.js") is what must line up with the uploaded map's filename.
        var stored = new Event
        {
            Release = "app@1.4.2",
            Exceptions =
            [
                new ExceptionValue
                {
                    Stacktrace = new Stacktrace
                    {
                        Frames =
                        [
                            new Frame
                            {
                                InApp = true, Filename = "app.min.js", Function = "n", Lineno = 2, Colno = 6,
                                AbsPath = "https://app.example.com/_next/static/chunks/app.min.js?v=abc123",
                            },
                        ],
                    },
                },
            ],
        };

        var result = await symbolicator.SymbolicateAsync(projectId, stored);

        var frame = Assert.Single(Assert.Single(result.Exceptions).Stacktrace!.Frames);
        Assert.Equal("src/app.ts", frame.Filename);
        Assert.Equal(3, frame.Lineno);
        Assert.Equal("boom", frame.Function);
    }

    // The frame list is written by whoever sent the event and is only as short as they choose, so what
    // matters is that reading one issue costs a number of round trips that does not come from them. It
    // used to be one query per frame, which turned a single dashboard read into as many database round
    // trips as the event had frames. Counted through the server's own committed-transaction counter,
    // because each repository call opens its own connection and runs one statement.
    [Fact]
    public async Task A_long_stack_costs_the_same_round_trips_as_a_short_one()
    {
        var projectId = await ProjectSeed.CreateProjectAsync(pg.ConnectionString);
        // One pooled connection, so the repository and the counter share a backend. Postgres aggregates
        // xact_commit per database but each backend flushes its own pending statistics on its own timer,
        // so a count read from a second backend reads the same whatever the first one did.
        var counted = $"{pg.ConnectionString};Maximum Pool Size=1";
        var artifacts = new SourceMapArtifactRepository(counted);
        var frames = FramesNamingDistinctFiles(500);
        var crashSite = frames[^1].Filename!;
        // One real artifact, so the walk over the other 499 frames actually happens: an event that can
        // reach no map at all returns before the frame loop, and a test written against that one cannot
        // see a query put back inside the loop.
        await artifacts.RecordAsync(
            projectId, "app@1.4.2", dist: null, debugId: null, filename: crashSite,
            objectKey: $"sourcemaps/{crashSite}", byteSize: Map.Length);
        var symbolicator = new FrameSymbolicator(
            artifacts, new InMemoryMapStore(Encoding.UTF8.GetBytes(Map), $"sourcemaps/{crashSite}"));

        await CommittedTransactionsAsync(counted); // settle the setup's own statistics before the baseline
        var before = await CommittedTransactionsAsync(counted);
        var result = await symbolicator.SymbolicateAsync(projectId, EventWithFrames(frames));
        var spent = await CommittedTransactionsAsync(counted) - before;

        Assert.Equal("src/app.ts", Assert.Single(result.Exceptions).Stacktrace!.Frames[^1].Filename);
        // One lookup for the event plus the counting read. The number to notice is that it is not 500:
        // measured at 433 with a single lookup put back inside the frame loop.
        Assert.True(spent < 20, $"symbolicating 500 frames committed {spent} transactions");
    }

    // When the cap bites it must drop the entry points, not the failure: frames arrive oldest-first, so
    // the crash site is the last one and is the frame a reader opened the issue to look at.
    [Fact]
    public async Task Symbolicates_the_crash_site_when_a_stack_names_more_files_than_the_cap()
    {
        var projectId = await ProjectSeed.CreateProjectAsync(pg.ConnectionString);
        var artifacts = new SourceMapArtifactRepository(pg.ConnectionString);
        var frames = FramesNamingDistinctFiles(200);
        var oldest = frames[0].Filename!;
        var crashSite = frames[^1].Filename!;

        foreach (var filename in new[] { oldest, crashSite })
        {
            await artifacts.RecordAsync(
                projectId, "app@1.4.2", dist: null, debugId: null, filename: filename,
                objectKey: $"sourcemaps/{filename}", byteSize: Map.Length);
        }

        var symbolicator = new FrameSymbolicator(
            artifacts, new InMemoryMapStore(Encoding.UTF8.GetBytes(Map), $"sourcemaps/{oldest}", $"sourcemaps/{crashSite}"));
        var result = await symbolicator.SymbolicateAsync(projectId, EventWithFrames(frames));

        var got = Assert.Single(result.Exceptions).Stacktrace!.Frames;
        Assert.Equal("src/app.ts", got[^1].Filename); // the crash site was resolved
        Assert.Equal(oldest, got[0].Filename); // the far end of the stack was left alone
    }

    // The dashboard reads the LAST exception as the primary one, so when the cap bites it must not be
    // that one that loses its maps. Collecting forwards let a noisy earlier exception in the chain fill
    // the cap and leave the frames a reader opened the issue to see unresolved.
    [Fact]
    public async Task Symbolicates_the_primary_exception_when_an_earlier_one_fills_the_cap()
    {
        var projectId = await ProjectSeed.CreateProjectAsync(pg.ConnectionString);
        var artifacts = new SourceMapArtifactRepository(pg.ConnectionString);
        await artifacts.RecordAsync(
            projectId, "app@1.4.2", dist: null, debugId: null, filename: "primary.js",
            objectKey: "sourcemaps/primary.js", byteSize: Map.Length);

        var stored = new Event
        {
            Release = "app@1.4.2",
            Exceptions =
            [
                new ExceptionValue
                {
                    Stacktrace = new Stacktrace { Frames = FramesNamingDistinctFiles(200) },
                },
                new ExceptionValue
                {
                    Stacktrace = new Stacktrace
                    {
                        Frames =
                        [
                            new Frame
                            {
                                InApp = true, Filename = "primary.js", Function = "n", Lineno = 2, Colno = 6,
                                AbsPath = "https://app.example.com/_next/static/chunks/primary.js",
                            },
                        ],
                    },
                },
            ],
        };

        var symbolicator = new FrameSymbolicator(
            artifacts, new InMemoryMapStore(Encoding.UTF8.GetBytes(Map), "sourcemaps/primary.js"));
        var result = await symbolicator.SymbolicateAsync(projectId, stored);

        Assert.Equal("src/app.ts", result.Exceptions[^1].Stacktrace!.Frames[0].Filename);
    }

    // Re-uploading a chunk leaves the old artifact in place, so resolution has to take the newest row
    // for a key. The batched lookups say that with DISTINCT ON, which is only correct while the ORDER
    // BY leads with the same expression and then by created_at: reorder it and Postgres picks an
    // arbitrary row of the group and nothing anywhere fails. created_at is set explicitly here, because
    // two inserts a few microseconds apart is not a reliable way to ask which one is newer.
    [Fact]
    public async Task Resolves_the_newest_artifact_when_a_chunk_was_uploaded_twice()
    {
        var projectId = await ProjectSeed.CreateProjectAsync(pg.ConnectionString);
        var artifacts = new SourceMapArtifactRepository(pg.ConnectionString);
        await RecordAtAsync(projectId, "app.min.js", "sourcemaps/stale", DateTimeOffset.UtcNow.AddDays(-1));
        await RecordAtAsync(projectId, "app.min.js", "sourcemaps/fresh", DateTimeOffset.UtcNow);

        // The store knows only the newer object, so a frame is rewritten iff that is the one resolved.
        var symbolicator = new FrameSymbolicator(
            artifacts, new InMemoryMapStore(Encoding.UTF8.GetBytes(Map), "sourcemaps/fresh"));
        var result = await symbolicator.SymbolicateAsync(projectId, EventWithFrames(
        [
            new Frame
            {
                InApp = true, Filename = "app.min.js", Function = "n", Lineno = 2, Colno = 6,
                AbsPath = "https://app.example.com/_next/static/chunks/app.min.js",
            },
        ]));

        Assert.Equal("src/app.ts", Assert.Single(Assert.Single(result.Exceptions).Stacktrace!.Frames).Filename);
    }

    private async Task RecordAtAsync(long projectId, string filename, string objectKey, DateTimeOffset createdAt)
    {
        await using var conn = new NpgsqlConnection(pg.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            """
            INSERT INTO sourcemap_artifacts
                (id, project_id, release, dist, debug_id, filename, object_key, byte_size, created_at)
            VALUES (@id, @project, 'app@1.4.2', NULL, NULL, @filename, @key, 0, @created);
            """, conn);
        cmd.Parameters.AddWithValue("id", Guid.CreateVersion7());
        cmd.Parameters.AddWithValue("project", projectId);
        cmd.Parameters.AddWithValue("filename", filename);
        cmd.Parameters.AddWithValue("key", objectKey);
        cmd.Parameters.AddWithValue("created", createdAt);
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<long> CommittedTransactionsAsync(string connectionString)
    {
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync();
        // Forced, because a backend flushes its pending statistics on a timer of its own: without this
        // a burst of fast transactions is still pending when the counter is read, and the count reads
        // the same either way, which is a test that cannot fail.
        await using var cmd = new NpgsqlCommand(
            """
            SELECT pg_stat_force_next_flush(), xact_commit FROM pg_stat_database
            WHERE datname = current_database();
            """, conn);
        await using var reader = await cmd.ExecuteReaderAsync();
        await reader.ReadAsync();
        return reader.GetInt64(1);
    }

    private static Frame[] FramesNamingDistinctFiles(int count) =>
        [.. Enumerable.Range(0, count).Select(i => new Frame
        {
            InApp = true, Filename = $"chunk{i}.js", Function = "n", Lineno = 2, Colno = 6,
            AbsPath = $"https://app.example.com/_next/static/chunks/chunk{i}.js",
        })];

    private static Event EventWithFrames(IReadOnlyList<Frame> frames) => new()
    {
        Release = "app@1.4.2",
        Exceptions = [new ExceptionValue { Stacktrace = new Stacktrace { Frames = frames } }],
    };

    private static Event MinifiedEvent(string debugId, string codeFile, string absPath) => new()
    {
        Release = "app@1.4.2",
        DebugImages = [new DebugImage { Type = "sourcemap", CodeFile = codeFile, DebugId = debugId }],
        Exceptions =
        [
            new ExceptionValue
            {
                Type = "TypeError",
                Stacktrace = new Stacktrace
                {
                    Frames =
                    [
                        new Frame
                        {
                            InApp = true, Filename = "app.min.js", AbsPath = absPath,
                            Function = "n", Lineno = 2, Colno = 6,
                        },
                    ],
                },
            },
        ],
    };

    // Serves the same map under every key it is given. Which keys it holds decides what a test can
    // tell apart: a store that knows only one of two recorded artifacts cannot show whether the second
    // was looked up or merely failed to load.
}
