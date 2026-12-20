using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Condux.Core.Ingest;
using Condux.IntegrationTests.Fixtures;
using Condux.Storage.ClickHouse;
using Xunit;

namespace Condux.IntegrationTests;

/// <summary>
/// Release health (ADR-0056) read back through the control plane: the dashboard's endpoint and the MCP tool,
/// over the rollup a real ClickHouse builds from session updates written through the consumer's writer.
/// </summary>
[Trait("Category", "Integration")]
public sealed class ReleaseHealthApiTest(PostgresFixture pg, ClickHouseFixture ch)
    : IClassFixture<PostgresFixture>, IClassFixture<ClickHouseFixture>
{
    private const string Salt = "0123456789abcdef0123456789abcdef";

    private HttpClient CreateClient() => ControlPlaneApp.Create(pg.ConnectionString, ch).CreateClient();

    private async Task<(HttpClient Client, long ProjectId)> ProvisionAsync()
    {
        var client = CreateClient();
        await ApiAuth.SignUpAsync(client);
        var org = await (await client.PostAsJsonAsync("/api/orgs", new { name = "Acme" }))
            .Content.ReadFromJsonAsync<JsonElement>();
        var project = await (await client.PostAsJsonAsync(
                $"/api/orgs/{org.GetProperty("id").GetInt64()}/projects", new { name = "App", platform = "flutter" }))
            .Content.ReadFromJsonAsync<JsonElement>();
        return (client, project.GetProperty("project").GetProperty("id").GetInt64());
    }

    private static SessionItem Update(string sid, string did, bool init, string status, string release) =>
        new(SessionItem.Session, Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            sid,
            did,
            init,
            started = DateTimeOffset.UtcNow.AddHours(-1).ToString("O", CultureInfo.InvariantCulture),
            status,
            errors = status == "crashed" ? 1 : 0,
            attrs = new { release, environment = "production" },
        })));

    private async Task WriteAsync(long projectId, params SessionItem[] items)
    {
        using var http = new HttpClient();
        ClickHouseRegistration.Configure(http, ch.BaseUrl, ch.ChUser, ch.ChPassword);
        var rows = SentrySessions.ToTallies(items, Salt)
            .Select(t => ClickHouseSessionWriter.ToRow(
                projectId.ToString(CultureInfo.InvariantCulture), t, DateTimeOffset.FromUnixTimeMilliseconds(t.StartedUnixMs), 30))
            .ToList();
        await new ClickHouseSessionWriter(http).InsertAsync(rows);
    }

    private const string A = "0f4d3b2c-8c2a-4a77-a6f1-0d2d1c3b4a5e";
    private const string B = "1f4d3b2c-8c2a-4a77-a6f1-0d2d1c3b4a5e";
    private const string C = "2f4d3b2c-8c2a-4a77-a6f1-0d2d1c3b4a5e";
    private const string D = "3f4d3b2c-8c2a-4a77-a6f1-0d2d1c3b4a5e";

    private async Task SeedAsync(long projectId)
    {
        // Release 2.0: four launches on three devices, one crash, one errored session that did not crash.
        await WriteAsync(projectId,
            Update(A, "device-1", true, "ok", "shop@2.0"), Update(B, "device-2", true, "ok", "shop@2.0"),
            Update(C, "device-3", true, "ok", "shop@2.0"), Update(D, "device-3", true, "ok", "shop@2.0"),
            Update(A, "device-1", false, "crashed", "shop@2.0"), Update(B, "device-2", false, "errored", "shop@2.0"));
        // Release 1.9: one clean launch.
        await WriteAsync(projectId, Update("4f4d3b2c-8c2a-4a77-a6f1-0d2d1c3b4a5e", "device-1", true, "ok", "shop@1.9"));
    }

    private static void AssertRelease20(JsonElement row)
    {
        Assert.Equal("production", row.GetProperty("environment").GetString());
        Assert.Equal(4, row.GetProperty("sessions").GetInt64());
        Assert.Equal(1, row.GetProperty("crashed").GetInt64());
        Assert.Equal(1, row.GetProperty("erroredOnly").GetInt64());
        Assert.Equal(3, row.GetProperty("users").GetInt64());
        Assert.Equal(1, row.GetProperty("crashedUsers").GetInt64());
        Assert.Equal(0.75, row.GetProperty("crashFreeSessions").GetDouble(), 6);
        Assert.Equal(2.0 / 3, row.GetProperty("crashFreeUsers").GetDouble(), 6);
    }

    [Fact]
    public async Task A_member_reads_each_releases_health_with_sentrys_rates()
    {
        var (client, projectId) = await ProvisionAsync();
        await SeedAsync(projectId);

        var body = await client.GetFromJsonAsync<JsonElement>($"/api/projects/{projectId}/release-health");

        Assert.Equal(14, body.GetProperty("days").GetInt32());
        Assert.False(body.GetProperty("truncated").GetBoolean());
        var releases = body.GetProperty("releases").EnumerateArray().ToDictionary(r => r.GetProperty("release").GetString()!);
        Assert.Equal(["shop@1.9", "shop@2.0"], releases.Keys.Order());
        AssertRelease20(releases["shop@2.0"]);
        Assert.Equal(1.0, releases["shop@1.9"].GetProperty("crashFreeSessions").GetDouble());
    }

    [Fact]
    public async Task A_release_filter_and_the_window_are_honoured_and_a_bad_window_is_refused()
    {
        var (client, projectId) = await ProvisionAsync();
        await SeedAsync(projectId);

        var one = await client.GetFromJsonAsync<JsonElement>($"/api/projects/{projectId}/release-health?release=shop@2.0");
        AssertRelease20(Assert.Single(one.GetProperty("releases").EnumerateArray().ToList()));

        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync($"/api/projects/{projectId}/release-health?days=0")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync($"/api/projects/{projectId}/release-health?days=91")).StatusCode);
    }

    [Fact]
    public async Task Another_tenant_cannot_read_a_projects_health()
    {
        var (_, projectId) = await ProvisionAsync();
        var stranger = CreateClient();
        await ApiAuth.SignUpAsync(stranger);

        Assert.Equal(HttpStatusCode.NotFound, (await stranger.GetAsync($"/api/projects/{projectId}/release-health")).StatusCode);
    }

    [Fact]
    public async Task The_mcp_tool_returns_what_the_endpoint_returns()
    {
        var (client, projectId) = await ProvisionAsync();
        await SeedAsync(projectId);
        var token = (await (await client.PostAsJsonAsync($"/api/projects/{projectId}/mcp-tokens", new { name = "agent" }))
            .Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString()!;
        var agent = McpRpc.BearerClient(CreateClient(), token);

        var listed = await McpRpc.CallMethodAsync(agent, "tools/list");
        Assert.Contains(listed.GetProperty("result").GetProperty("tools").EnumerateArray(),
            tool => tool.GetProperty("name").GetString() == "list_release_health");

        var result = McpRpc.ToolJson(await McpRpc.CallMethodAsync(agent, "tools/call",
            new { name = "list_release_health", arguments = new { release = "shop@2.0" } }));
        AssertRelease20(Assert.Single(result.GetProperty("releases").EnumerateArray().ToList()));

        var refused = await McpRpc.CallMethodAsync(agent, "tools/call",
            new { name = "list_release_health", arguments = new { days = 0 } });
        Assert.True(refused.GetProperty("result").GetProperty("isError").GetBoolean());
    }

    // Rows written straight to the store, each one session started at the given time, so the window and the
    // order can be set exactly.
    private async Task WriteStartedAsync(long projectId, params (string Release, DateTimeOffset Started)[] sessions)
    {
        using var http = new HttpClient();
        ClickHouseRegistration.Configure(http, ch.BaseUrl, ch.ChUser, ch.ChPassword);
        var rows = sessions.Select(s => new SessionUpdateRow(
            projectId.ToString(CultureInfo.InvariantCulture), s.Release, "production", s.Started.ToUnixTimeSeconds(), 30,
            1, 0, 0, 0, 0, "", "", 0)).ToList();
        await new ClickHouseSessionWriter(http).InsertAsync(rows);
    }

    private static string[] ReleasesOf(JsonElement body) =>
        [.. body.GetProperty("releases").EnumerateArray().Select(r => r.GetProperty("release").GetString()!)];

    [Fact]
    public async Task Only_sessions_inside_the_window_count_newest_release_first()
    {
        var (client, projectId) = await ProvisionAsync();
        var now = DateTimeOffset.UtcNow;
        await WriteStartedAsync(projectId, ("shop@3.0", now.AddHours(-1)), ("shop@2.9", now.AddDays(-3)), ("shop@2.8", now.AddDays(-20)));

        var week = await client.GetFromJsonAsync<JsonElement>($"/api/projects/{projectId}/release-health?days=7");
        var month = await client.GetFromJsonAsync<JsonElement>($"/api/projects/{projectId}/release-health?days=30");

        Assert.Equal(["shop@3.0", "shop@2.9"], ReleasesOf(week));
        Assert.Equal(["shop@3.0", "shop@2.9", "shop@2.8"], ReleasesOf(month));
    }

    [Fact]
    public async Task More_releases_than_one_read_returns_are_cut_and_said_to_be()
    {
        var (client, projectId) = await ProvisionAsync();
        var now = DateTimeOffset.UtcNow.AddHours(-1);
        await WriteStartedAsync(projectId, [.. Enumerable.Range(0, ClickHouseReleaseHealthReader.MaxReleases + 1)
            .Select(i => ($"shop@1.{i}", now))]);

        var body = await client.GetFromJsonAsync<JsonElement>($"/api/projects/{projectId}/release-health");

        Assert.True(body.GetProperty("truncated").GetBoolean());
        Assert.Equal(ClickHouseReleaseHealthReader.MaxReleases, body.GetProperty("releases").GetArrayLength());
    }

    // ClickHouse reads a String parameter in its escaped format, so a filter ending in a backslash used to
    // make it refuse the query and the endpoint answer 500. No stored release holds one, so it matches nothing.
    [Theory]
    [InlineData("a\\")]
    [InlineData("shop@2.0\\t")]
    public async Task A_release_filter_holding_a_backslash_is_read_as_written(string release)
    {
        var (client, projectId) = await ProvisionAsync();
        await SeedAsync(projectId);

        var resp = await client.GetAsync($"/api/projects/{projectId}/release-health?release={Uri.EscapeDataString(release)}");

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Empty(ReleasesOf(await resp.Content.ReadFromJsonAsync<JsonElement>()));
    }

    [Fact]
    public async Task The_mcp_tool_refuses_arguments_of_the_wrong_kind()
    {
        var (client, projectId) = await ProvisionAsync();
        var token = (await (await client.PostAsJsonAsync($"/api/projects/{projectId}/mcp-tokens", new { name = "agent" }))
            .Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString()!;
        var agent = McpRpc.BearerClient(CreateClient(), token);

        Assert.True(McpRpc.IsError(await McpRpc.CallToolAsync(agent, "list_release_health", new { release = 123 })));
        Assert.True(McpRpc.IsError(await McpRpc.CallToolAsync(agent, "list_release_health", new { days = "7" })));
        Assert.True(McpRpc.IsError(await McpRpc.CallToolAsync(agent, "list_release_health", new { days = 2.5 })));
    }

    // With no ClickHouse to reach the agent gets a tool error it can act on, not a server fault.
    [Fact]
    public async Task An_unreachable_store_is_a_tool_error_for_the_agent()
    {
        var app = ControlPlaneApp.Create(pg.ConnectionString);
        var client = app.CreateClient();
        await ApiAuth.SignUpAsync(client);
        var org = await (await client.PostAsJsonAsync("/api/orgs", new { name = "Acme" })).Content.ReadFromJsonAsync<JsonElement>();
        var projectId = (await (await client.PostAsJsonAsync($"/api/orgs/{org.GetProperty("id").GetInt64()}/projects", new { name = "App" }))
            .Content.ReadFromJsonAsync<JsonElement>()).GetProperty("project").GetProperty("id").GetInt64();
        var token = (await (await client.PostAsJsonAsync($"/api/projects/{projectId}/mcp-tokens", new { name = "agent" }))
            .Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString()!;

        var result = await McpRpc.CallToolAsync(McpRpc.BearerClient(app.CreateClient(), token), "list_release_health", new { });

        Assert.True(McpRpc.IsError(result));
        Assert.Contains("unavailable", McpRpc.TextOf(result));
    }
}
