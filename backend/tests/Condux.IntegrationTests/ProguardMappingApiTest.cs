extern alias consumer;

using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Condux.Core.Events;
using Condux.Core.Grouping;
using Condux.Core.Proguard;
using Condux.IntegrationTests.Fixtures;
using Condux.Storage.Postgres;
using Condux.Storage.Proguard;
using Condux.Storage.SourceMaps;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using static Condux.IntegrationTests.Fixtures.ReleaseTokenUploads;
using EventGrouping = consumer::Condux.Consumer.EventGrouping;

namespace Condux.IntegrationTests;

/// <summary>
/// An R8 mapping over HTTP and back out on read (ADR-0057): CI uploads an Android build's mapping.txt, plain or
/// gzipped, naming the build's release and dist, and a Java crash from that build then reads with its original
/// classes, methods, lines and files, inline frames expanded and synthesized ones dropped. The retrace rules
/// themselves are held to R8's own output in ProguardRetraceTests; this holds the upload, the storage, the
/// quota and the read path that carry them.
/// </summary>
[Trait("Category", "Integration")]
public sealed class ProguardMappingApiTest(PostgresFixture pg) : IClassFixture<PostgresFixture>
{
    private const string Mapping = """
        # compiler: R8
        # {"id":"com.android.tools.r8.mapping","version":"2.2"}
        com.example.App -> a.a:
        # {"id":"sourceFile","fileName":"App.kt"}
            java.lang.String name -> a
            4:6:void run(int):20:22 -> a
            7:7:void com.example.Helper.help():30:30 -> b
            7:7:void process():40 -> b
            16:16:void lambda$x$0():70 -> g
            16:16:void access$run(com.example.App):1 -> g
            # {"id":"com.android.tools.r8.synthesized"}
        com.example.Helper -> a.b:
        # {"id":"sourceFile","fileName":"Helpers.kt"}
            1:1:void help():30:30 -> a
        com.example.CheckoutException -> a.g:
            1:1:void <init>():1:1 -> <init>
        """;

    [Fact]
    public async Task A_crash_from_the_build_reads_with_its_original_frames()
    {
        var (app, ci, project) = await ConnectAsync();

        var upload = await ci.PostAsync("/api/proguard-mappings?release=shop%401.6.1%2B369&dist=369", Gzip(Mapping));

        Assert.Equal(HttpStatusCode.Created, upload.StatusCode);
        Assert.Equal(3, (await upload.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("classes").GetInt32());
        var ex = Assert.Single((await SymbolicateAsync(app, project, Crash("shop@1.6.1+369", "369"))).Exceptions);
        Assert.Equal(("com.example", "CheckoutException"), (ex.Module, ex.Type));
        // Oldest first as stored: the synthesized access$run is gone, help is inlined into process, and the
        // frame the mapping does not know is kept as sent.
        Assert.Equal(
            [
                "android.os.Handler.handleCallback(Handler.java:942) ",
                "com.example.App.lambda$x$0(App.kt:70) ",
                "com.example.App.process(App.kt:40) ",
                "com.example.Helper.help(Helpers.kt:30) inlined",
                "com.example.App.run(App.kt:21) ",
            ],
            Describe(ex));
    }

    [Fact]
    public async Task A_plain_upload_works_and_the_quota_counts_the_object_and_the_index()
    {
        var (_, ci, project) = await ConnectAsync();
        var body = Encoding.UTF8.GetBytes(Mapping);

        Assert.Equal(HttpStatusCode.Created,
            (await ci.PostAsync("/api/proguard-mappings?release=shop%401.0", new ByteArrayContent(body))).StatusCode);

        var (classes, _) = ProguardMappingFile.ToClassBlocks(body);
        Assert.Equal(body.Length + classes!.Sum(ProguardMappingRepository.ToCost), await CostAsync(project));
    }

    [Fact]
    public async Task An_upload_again_replaces_the_classes_of_that_build()
    {
        var (app, ci, project) = await ConnectAsync();
        await ci.PostAsync("/api/proguard-mappings?release=shop%401.0&dist=1", Gzip(Mapping));
        // Read once, so the classes of the first upload are kept in the process's cache.
        await SymbolicateAsync(app, project, Crash("shop@1.0", "1"));

        await ci.PostAsync("/api/proguard-mappings?release=shop%401.0&dist=1",
            Gzip("com.example.Other -> a.a:\n    4:6:void other():9:11 -> a\n"));

        Assert.Equal(1L, await ScalarAsync(
            "SELECT count(*) FROM proguard_classes c JOIN proguard_mappings m ON m.id = c.mapping_id WHERE m.project_id = @p",
            project));
        var ex = Assert.Single((await SymbolicateAsync(app, project, Crash("shop@1.0", "1"))).Exceptions);
        Assert.Contains(ex.Stacktrace!.Frames, f => f is { Module: "com.example.Other", Function: "other", Lineno: 10 });
    }

    // A crash that repeats reads its classes from the process's cache, so the drain does not read them again.
    [Fact]
    public async Task A_crash_read_again_takes_its_classes_from_the_cache()
    {
        var (app, ci, project) = await ConnectAsync();
        await ci.PostAsync("/api/proguard-mappings?release=shop%401.0", Gzip(Mapping));
        var first = await SymbolicateAsync(app, project, Crash("shop@1.0", null));

        // The stored lengths still decide what fits, so only the bodies are spoiled: a read again must not use them.
        await ScalarAsync(
            "UPDATE proguard_classes c SET body = 'spoiled' FROM proguard_mappings m WHERE m.id = c.mapping_id AND m.project_id = @p",
            project);

        var again = await SymbolicateAsync(app, project, Crash("shop@1.0", null));
        Assert.Equal(Describe(first), Describe(again));
        Assert.Contains("com.example.Helper.help(Helpers.kt:30) inlined", Describe(again));
    }

    // An app on the Sentry Gradle plugin carries the mapping's UUID in a proguard debug image, which names the
    // build whatever its release says.
    [Fact]
    public async Task A_proguard_uuid_finds_the_mapping_it_was_uploaded_under()
    {
        var (app, ci, project) = await ConnectAsync();
        var uuid = Guid.NewGuid();
        await ci.PostAsync($"/api/proguard-mappings?release=shop%401.0&uuid={uuid}", Gzip(Mapping));
        // A newer mapping under the release the crash carries, which the UUID outranks.
        await ci.PostAsync("/api/proguard-mappings?release=shop%402.0",
            Gzip("com.example.Other -> a.g:\n    1:1:void other():1:1 -> a\n"));

        var crash = Crash("shop@2.0", null) with { DebugImages = [new DebugImage { Type = "proguard", DebugId = uuid.ToString() }] };

        var ex = Assert.Single((await SymbolicateAsync(app, project, crash)).Exceptions);
        Assert.Equal("CheckoutException", ex.Type);
    }

    [Fact]
    public async Task A_crash_of_a_build_with_no_mapping_or_not_java_is_left_as_it_is()
    {
        var (app, ci, project) = await ConnectAsync();
        await ci.PostAsync("/api/proguard-mappings?release=shop%401.0", Gzip(Mapping));

        var otherBuild = Crash("shop@2.0", null);
        var notJava = Crash("shop@1.0", null) with { Platform = "javascript" };

        Assert.Same(otherBuild, await SymbolicateAsync(app, project, otherBuild));
        Assert.Same(notJava, await SymbolicateAsync(app, project, notJava));
    }

    [Fact]
    public async Task Expiry_removes_the_mapping_its_classes_and_queues_its_object()
    {
        var (_, ci, project) = await ConnectAsync();
        await ci.PostAsync("/api/proguard-mappings?release=shop%401.0", Gzip(Mapping));

        await new UploadStorage(pg.ConnectionString).ExpireAsync(DateTimeOffset.UtcNow.AddYears(5));

        Assert.Equal(0L, await ScalarAsync("SELECT count(*) FROM proguard_mappings WHERE project_id = @p", project));
        Assert.Equal(1L, await ScalarAsync(
            "SELECT count(*) FROM object_deletions WHERE object_key LIKE 'proguard-mappings/' || @p || '/%'", project));
    }

    // The next build's R8 renames every class and method, and the same crash still lands on the same issue,
    // titled with its own names; without a mapping the two builds group apart.
    [Fact]
    public async Task The_consumer_groups_a_crash_on_its_original_names_across_builds()
    {
        var (app, ci, project) = await ConnectAsync();
        var renamed = Mapping.Replace("-> a.a:", "-> z.q:").Replace("-> a.g:", "-> z.r:")
            .Replace("-> g\n", "-> k\n").Replace("-> b\n", "-> m\n");
        await ci.PostAsync("/api/proguard-mappings?release=shop%401.0", Gzip(Mapping));
        await ci.PostAsync("/api/proguard-mappings?release=shop%402.0", Gzip(renamed));
        var grouper = new EventGrouping(NullLogger<EventGrouping>.Instance,
            app.Services.GetRequiredService<ProguardSymbolicator>());
        var first = Crash("shop@1.0", null);
        var second = Rename(Crash("shop@2.0", null));

        var one = await grouper.ToGroupingAsync(project, first, CancellationToken.None);
        var two = await grouper.ToGroupingAsync(project, second, CancellationToken.None);

        Assert.Equal(one.Fingerprint, two.Fingerprint);
        Assert.Equal("CheckoutException: boom", one.Title);
        Assert.NotEqual(Fingerprinter.Compute(first).Fingerprint, Fingerprinter.Compute(second).Fingerprint);
        var unmapped = Crash("shop@3.0", null);
        Assert.Equal(Fingerprinter.Compute(unmapped),
            await grouper.ToGroupingAsync(project, unmapped, CancellationToken.None));
    }

    // The sender chooses how many proguard images an event names, so the lookup reads only the first few.
    [Fact]
    public async Task Only_an_events_first_proguard_uuids_are_looked_up()
    {
        var (app, ci, project) = await ConnectAsync();
        var uuid = Guid.NewGuid();
        await ci.PostAsync($"/api/proguard-mappings?release=shop%401.0&uuid={uuid}", Gzip(Mapping));
        List<DebugImage> images = [.. Enumerable.Range(0, 8).Select(_ => new DebugImage { Type = "proguard", DebugId = Guid.NewGuid().ToString() })];
        var ninth = Crash("shop@2.0", null) with { DebugImages = [.. images, new DebugImage { Type = "proguard", DebugId = uuid.ToString() }] };
        var eighth = Crash("shop@2.0", null) with { DebugImages = [.. images[..7], new DebugImage { Type = "proguard", DebugId = uuid.ToString() }] };

        Assert.Same(ninth, await SymbolicateAsync(app, project, ninth));
        Assert.Equal("CheckoutException", (await SymbolicateAsync(app, project, eighth)).Exceptions[0].Type);
    }

    // A crash reads at most its budget of class text, nearest the crash site first: three classes that each take
    // most of half the budget, and the frame of the one that no longer fits stays as sent.
    [Fact]
    public async Task A_crash_reads_no_more_class_text_than_its_budget()
    {
        var (app, ci, project) = await ConnectAsync();
        var lines = (int)(ProguardClassReader.MaxCharsPerCrash / 2 * 9 / 10 / 30);
        string Big(string original, string obfuscated) => $"{original} -> {obfuscated}:\n"
            + string.Concat(Enumerable.Range(0, lines).Select(i => $"    {i + 1}:{i + 1}:void m{i:D6}():1 -> a\n"));
        await ci.PostAsync("/api/proguard-mappings?release=shop%401.0",
            Gzip(Big("com.example.First", "a.a") + Big("com.example.Second", "a.b") + Big("com.example.Third", "a.c")));
        var crash = Crash("shop@1.0", null) with
        {
            Exceptions = [new ExceptionValue { Type = "X", Stacktrace = new Stacktrace { Frames =
            [
                new Frame { Module = "a.c", Function = "a", Lineno = 3 },
                new Frame { Module = "a.b", Function = "a", Lineno = 2 },
                new Frame { Module = "a.a", Function = "a", Lineno = 1 },
            ] } }],
        };

        var frames = (await SymbolicateAsync(app, project, crash)).Exceptions[0].Stacktrace!.Frames;

        Assert.Equal(["a.c", "com.example.Second", "com.example.First"], frames.Select(f => f.Module));
    }

    // An event retraces at most its allowance of frames, from the crash site; the rest are kept as sent.
    [Fact]
    public async Task Only_an_events_innermost_frames_are_retraced()
    {
        var (app, ci, project) = await ConnectAsync();
        await ci.PostAsync("/api/proguard-mappings?release=shop%401.0", Gzip(Mapping));
        var crash = Crash("shop@1.0", null) with
        {
            Exceptions = [new ExceptionValue { Type = "X", Stacktrace = new Stacktrace { Frames =
                [.. Enumerable.Range(0, 600).Select(_ => new Frame { Module = "a.a", Function = "a", Lineno = 5 })] } }],
        };

        var frames = (await SymbolicateAsync(app, project, crash)).Exceptions[0].Stacktrace!.Frames;

        Assert.Equal(512, frames.Count(f => f.Module == "com.example.App"));
        Assert.Equal(88, frames.Take(88).Count(f => f.Module == "a.a"));
    }

    // Every Android stack names framework classes no app mapping holds; a repeat does not ask Postgres again.
    [Fact]
    public async Task A_class_the_mapping_lacks_is_remembered_as_missing()
    {
        var (app, ci, project) = await ConnectAsync();
        await ci.PostAsync("/api/proguard-mappings?release=shop%401.0", Gzip(Mapping));
        await SymbolicateAsync(app, project, Crash("shop@1.0", null));

        // Written behind the cache's back, which only a re-upload does for real, under a new upload time.
        await ScalarAsync("""
            INSERT INTO proguard_classes (mapping_id, obfuscated, original, body, body_chars)
            SELECT id, 'android.os.Handler', 'com.example.Planted', '1:1000:void x():1 -> handleCallback' || chr(10), 37
            FROM proguard_mappings WHERE project_id = @p
            """, project);

        var frames = (await SymbolicateAsync(app, project, Crash("shop@1.0", null))).Exceptions[0].Stacktrace!.Frames;
        Assert.Equal("android.os.Handler", frames[0].Module);
    }

    // What the SDK captured with a frame stays on the frame as sent, the outermost of its chain; the frames
    // inlined into it carry only their names, so expansion cannot copy a sender's payload.
    [Fact]
    public async Task An_inlined_frame_does_not_carry_the_payload_of_the_frame_it_was_inlined_into()
    {
        var (app, ci, project) = await ConnectAsync();
        await ci.PostAsync("/api/proguard-mappings?release=shop%401.0", Gzip(Mapping));
        var crash = Crash("shop@1.0", null) with
        {
            Exceptions = [new ExceptionValue { Type = "X", Stacktrace = new Stacktrace { Frames =
            [
                new Frame { Module = "a.a", Function = "b", Lineno = 7, Vars = new Dictionary<string, string> { ["cart"] = "3 items" } },
            ] } }],
        };

        var frames = (await SymbolicateAsync(app, project, crash)).Exceptions[0].Stacktrace!.Frames;

        Assert.Equal([("process", false, 1), ("help", true, 0)], frames.Select(f => (f.Function!, f.Inlined, f.Vars.Count)));
    }

    // What retracing writes is capped per event in characters of names, each frame's file counted at the longest
    // a source file may be, innermost first; past it, frames stay as sent.
    [Fact]
    public async Task Inline_expansion_writes_no_more_than_its_cap_of_names()
    {
        var (app, ci, project) = await ConnectAsync();
        var deep = "com.example.Deep -> a.z:\n"
            + string.Concat(Enumerable.Range(0, 4).Select(i => $"    1:1:void com.example.In{i}.m():{i + 1}:{i + 1} -> a\n"))
            + "    1:1:void run():9:9 -> a\n";
        await ci.PostAsync("/api/proguard-mappings?release=shop%401.0", Gzip(deep));
        var crash = Crash("shop@1.0", null) with
        {
            Exceptions = [new ExceptionValue { Type = "X", Stacktrace = new Stacktrace { Frames =
                [.. Enumerable.Range(0, 300).Select(_ => new Frame { Module = "a.z", Function = "a", Lineno = 1 })] } }],
        };

        var frames = (await SymbolicateAsync(app, project, crash)).Exceptions[0].Stacktrace!.Frames;

        // Each frame expands into four inlined frames and run(): their names plus a file each.
        // Each class is counted twice (module and file name) and each file at the longest a source file may be.
        var perFrame = 4 * (2 * "com.example.In0".Length + 1 + ProguardClass.MaxNameChars + 5)
            + 2 * "com.example.Deep".Length + "run".Length + ProguardClass.MaxNameChars + 5;
        var expanded = 256 * 1024 / perFrame;
        Assert.Equal(300 + 4 * expanded, frames.Count);
        Assert.Equal(300 - expanded, frames.Take(300 - expanded).Count(f => f.Module == "a.z"));
    }

    // Which classes fit the consumer's smaller budget is decided from the crash alone, so a crash groups the same
    // whether or not a read of the issue page has already kept its classes.
    [Fact]
    public async Task A_crash_groups_the_same_whatever_the_process_has_kept()
    {
        var lines = (int)(ProguardClassReader.MaxCharsForGrouping * 6 / 10 / 30);
        string Big(string original, string obfuscated) => $"{original} -> {obfuscated}:\n"
            + string.Concat(Enumerable.Range(0, lines).Select(i => $"    {i + 1}:{i + 1}:void m{i:D6}():1 -> a\n"));
        var crash = Crash("shop@1.0", null) with
        {
            Exceptions = [new ExceptionValue { Type = "X", Stacktrace = new Stacktrace { Frames =
            [
                new Frame { Module = "a.b", Function = "a", Lineno = 2 },
                new Frame { Module = "a.a", Function = "a", Lineno = 1 },
            ] } }],
        };
        async Task<Grouping> GroupAsync(bool warm)
        {
            var (app, ci, project) = await ConnectAsync();
            await ci.PostAsync("/api/proguard-mappings?release=shop%401.0",
                Gzip(Big("com.example.First", "a.a") + Big("com.example.Second", "a.b")));
            if (warm)
            {
                // Another crash keeps only the class farther from this one's crash site.
                await SymbolicateAsync(app, project, crash with
                {
                    Exceptions = [crash.Exceptions[0] with { Stacktrace = new Stacktrace { Frames = [crash.Exceptions[0].Stacktrace!.Frames[0]] } }],
                });
            }
            return await new EventGrouping(NullLogger<EventGrouping>.Instance, app.Services.GetRequiredService<ProguardSymbolicator>())
                .ToGroupingAsync(project, crash, CancellationToken.None);
        }

        var cold = await GroupAsync(warm: false);
        var warm = await GroupAsync(warm: true);

        Assert.Equal(cold.Fingerprint, warm.Fingerprint);
        Assert.Equal(cold.Culprit, warm.Culprit);
        // The consumer's budget holds only the class at the crash site, so the farther frame groups as sent,
        // where the read pass, with the larger budget, reads both.
        var (app, ci, project) = await ConnectAsync();
        await ci.PostAsync("/api/proguard-mappings?release=shop%401.0",
            Gzip(Big("com.example.First", "a.a") + Big("com.example.Second", "a.b")));
        Assert.NotEqual(Fingerprinter.Compute(await SymbolicateAsync(app, project, crash)).Fingerprint, cold.Fingerprint);
    }

    // An exception's renamed type counts against the same cap as its frames' names, since an event may carry as
    // many exceptions as its sender likes; the last exceptions, which the dashboard shows, are renamed first.
    [Fact]
    public async Task Exception_renames_count_against_the_cap_on_names_written()
    {
        var (app, ci, project) = await ConnectAsync();
        var name = "com.example." + new string('x', 990) + ".Boom";
        await ci.PostAsync("/api/proguard-mappings?release=shop%401.0", Gzip($"{name} -> a.e:\n    1:1:void m():1 -> a\n"));
        var crash = Crash("shop@1.0", null) with
        {
            Exceptions = [.. Enumerable.Range(0, 400).Select(_ => new ExceptionValue { Module = "a", Type = "e" })],
        };

        var exceptions = (await SymbolicateAsync(app, project, crash)).Exceptions;

        var renamed = 256 * 1024 / name.Length;
        Assert.Equal(renamed, exceptions.Count(ex => ex.Type == "Boom"));
        Assert.All(exceptions.TakeLast(renamed), ex => Assert.Equal("Boom", ex.Type));
    }

    // A lookup that fails costs the crash its original names, never the drain.
    [Fact]
    public async Task The_consumer_groups_a_crash_as_sent_when_its_mapping_cannot_be_read()
    {
        var unreachable = new ProguardMappingRepository("Host=127.0.0.1;Port=1;Username=x;Password=x;Timeout=1");
        using var cache = new ProguardClassCache();
        var grouper = new EventGrouping(NullLogger<EventGrouping>.Instance,
            new ProguardSymbolicator(unreachable, new ProguardClassReader(unreachable, cache)));
        var crash = Crash("shop@1.0", null);

        Assert.Equal(Fingerprinter.Compute(crash), await grouper.ToGroupingAsync(1, crash, CancellationToken.None));
    }

    private static string[] Describe(Event e) => Describe(e.Exceptions[0]);

    private static string[] Describe(ExceptionValue ex) =>
        [.. ex.Stacktrace!.Frames.Select(f => $"{f.Module}.{f.Function}({f.Filename}:{f.Lineno}) {(f.Inlined ? "inlined" : "")}")];

    // The same crash as the next build's R8 names it.
    private static Event Rename(Event e)
    {
        var ex = e.Exceptions[0];
        var frames = ex.Stacktrace!.Frames.Select(f => f.Module != "a.a" ? f : f with
        {
            Module = "z.q",
            Function = f.Function switch { "g" => "k", "b" => "m", _ => f.Function },
        });
        return e with { Exceptions = [ex with { Module = "z", Type = "r", Stacktrace = ex.Stacktrace with { Frames = [.. frames] } }] };
    }

    [Theory]
    [InlineData("release=shop%401.0", "hello world", "neither a class")]
    [InlineData("release=%20", "a.A -> a:\n", "release is not one")]
    [InlineData("release=shop%401.0&uuid=nope", "a.A -> a:\n", "uuid is not a UUID")]
    public async Task A_bad_upload_is_refused_with_the_reason(string query, string body, string reason)
    {
        var (_, ci, _) = await ConnectAsync();

        var resp = await ci.PostAsync($"/api/proguard-mappings?{query}", new StringContent(body));

        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        Assert.Contains(reason, await resp.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task With_no_object_storage_the_route_is_off()
    {
        var app = ControlPlaneApp.Create(pg.ConnectionString);
        var (admin, project) = await ProvisionAsync(app, pg.ConnectionString);
        var ci = Bearer(app, await MintTokenAsync(admin, project));

        Assert.Equal(HttpStatusCode.NotFound,
            (await ci.PostAsync("/api/proguard-mappings?release=shop%401.0", Gzip(Mapping))).StatusCode);
    }

    private async Task<(WebApplicationFactory<Program> App, HttpClient Ci, long Project)> ConnectAsync()
    {
        var app = AppWithStore(pg.ConnectionString, new RecordingObjectStore());
        var (admin, project) = await ProvisionAsync(app, pg.ConnectionString);
        return (app, Bearer(app, await MintTokenAsync(admin, project)), project);
    }

    private static Task<Event> SymbolicateAsync(WebApplicationFactory<Program> app, long project, Event crash) =>
        app.Services.GetRequiredService<EventSymbolication>().SymbolicateAsync(project, crash);

    // As sentry-android sends it: the class as the module, the simple name as the type, frames oldest first.
    private static Event Crash(string release, string? dist) => new()
    {
        Platform = "java",
        Release = release,
        Dist = dist,
        Exceptions =
        [
            new ExceptionValue
            {
                Module = "a", Type = "g", Value = "boom",
                Stacktrace = new Stacktrace
                {
                    Frames =
                    [
                        new Frame { Module = "android.os.Handler", Function = "handleCallback", Filename = "Handler.java", Lineno = 942 },
                        new Frame { Module = "a.a", Function = "g", Filename = "SourceFile", Lineno = 16 },
                        new Frame { Module = "a.a", Function = "b", Filename = "SourceFile", Lineno = 7 },
                        new Frame { Module = "a.a", Function = "a", Filename = "SourceFile", Lineno = 5 },
                    ],
                },
            },
        ],
    };

    private static ByteArrayContent Gzip(string text)
    {
        using var buffer = new MemoryStream();
        using (var gzip = new GZipStream(buffer, CompressionLevel.Fastest))
        {
            gzip.Write(Encoding.UTF8.GetBytes(text));
        }
        return new ByteArrayContent(buffer.ToArray());
    }

    private async Task<long> CostAsync(long project) =>
        (long)(await ScalarAsync("SELECT byte_size FROM proguard_mappings WHERE project_id = @p", project))!;

    private async Task<object?> ScalarAsync(string sql, long project)
    {
        await using var conn = new Npgsql.NpgsqlConnection(pg.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new Npgsql.NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("p", project);
        return await cmd.ExecuteScalarAsync();
    }
}
