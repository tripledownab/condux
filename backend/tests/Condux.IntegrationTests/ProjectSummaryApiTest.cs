using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Condux.Core.Events;
using Condux.Core.Grouping;
using Condux.IntegrationTests.Fixtures;
using Condux.Storage.Postgres;
using Xunit;

namespace Condux.IntegrationTests;

/// <summary>
/// The projects overview's per-project figures: the count leaves out resolved and ignored issues, the
/// latest event is the newest last_seen of any issue, a project with no issues reads zero and no event,
/// and a non-member gets 404, as the org role filter answers.
/// </summary>
[Trait("Category", "Integration")]
public sealed class ProjectSummaryApiTest(PostgresFixture pg) : IClassFixture<PostgresFixture>
{
    [Fact]
    public async Task Counts_unresolved_issues_and_reads_the_latest_event_per_project()
    {
        var client = ControlPlaneApp.Create(pg.ConnectionString).CreateClient();
        await ApiAuth.SignUpAsync(client);
        var orgId = await CreateOrgAsync(client);
        var busy = await CreateProjectAsync(client, orgId, "Backend");
        var quiet = await CreateProjectAsync(client, orgId, "Web");

        var issues = new IssueRepository(pg.ConnectionString);
        var latest = new DateTimeOffset(2026, 11, 3, 10, 0, 0, TimeSpan.Zero);
        await issues.UpsertAsync(busy, new Grouping("fp-a", "A", "a.py:1"), Level.Error, latest.AddHours(-2));
        await issues.UpsertAsync(busy, new Grouping("fp-b", "B", "b.py:1"), Level.Error, latest.AddHours(-1));
        var resolved = await issues.UpsertAsync(busy, new Grouping("fp-c", "C", "c.py:1"), Level.Error, latest);
        var ignored = await issues.UpsertAsync(busy, new Grouping("fp-d", "D", "d.py:1"), Level.Error, latest.AddHours(-3));
        foreach (var (issue, status) in new[] { (resolved, 2), (ignored, 3) })
        {
            var patch = await client.PatchAsJsonAsync(
                $"/api/projects/{busy}/issues/{issue.PublicId}", new { status });
            Assert.Equal(HttpStatusCode.NoContent, patch.StatusCode);
        }

        var summaries = await client.GetFromJsonAsync<JsonElement>($"/api/orgs/{orgId}/projects/summaries");
        var byId = summaries.EnumerateArray().ToDictionary(s => s.GetProperty("projectId").GetInt64());

        Assert.Equal(2, byId.Count);
        Assert.Equal(2, byId[busy].GetProperty("unresolvedIssues").GetInt64());
        // The resolved issue's event is still the project's latest.
        Assert.Equal(latest, byId[busy].GetProperty("lastSeen").GetDateTimeOffset());
        Assert.Equal(0, byId[quiet].GetProperty("unresolvedIssues").GetInt64());
        Assert.Equal(JsonValueKind.Null, byId[quiet].GetProperty("lastSeen").ValueKind);
    }

    [Fact]
    public async Task A_non_member_gets_not_found()
    {
        var owner = ControlPlaneApp.Create(pg.ConnectionString).CreateClient();
        await ApiAuth.SignUpAsync(owner);
        var orgId = await CreateOrgAsync(owner);

        var outsider = ControlPlaneApp.Create(pg.ConnectionString).CreateClient();
        await ApiAuth.SignUpAsync(outsider);
        var resp = await outsider.GetAsync($"/api/orgs/{orgId}/projects/summaries");
        Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
    }

    private static async Task<long> CreateOrgAsync(HttpClient client)
    {
        var resp = await client.PostAsJsonAsync("/api/orgs", new { name = "Acme" });
        return (await resp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt64();
    }

    private static async Task<long> CreateProjectAsync(HttpClient client, long orgId, string name)
    {
        var resp = await client.PostAsJsonAsync($"/api/orgs/{orgId}/projects", new { name, platform = "python" });
        return (await resp.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("project").GetProperty("id").GetInt64();
    }
}
