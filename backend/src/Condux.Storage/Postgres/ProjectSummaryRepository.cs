using Npgsql;

namespace Condux.Storage.Postgres;

/// <summary>What the projects overview shows beside each project: how many of its issues are unresolved
/// and the newest last_seen of any of its issues (null when it has none).</summary>
public sealed record ProjectSummary(long ProjectId, long UnresolvedIssues, DateTimeOffset? LastSeen);

/// <summary>Reads the per-project figures for an org's projects overview, in one statement.</summary>
public sealed class ProjectSummaryRepository(string connectionString)
{
    // Status 1 is unresolved, the value IssueRepository writes on a regression. The latest event reads
    // every issue whatever its status. last_seen is the newest time an event claimed, as on the issue
    // list, not when Condux received it.
    private const string ListSql = """
        SELECT p.id,
               (SELECT count(*) FROM issues i WHERE i.project_id = p.id AND i.status = 1),
               (SELECT max(i.last_seen) FROM issues i WHERE i.project_id = p.id)
        FROM projects p
        WHERE p.org_id = @org
        ORDER BY p.id;
        """;

    public async Task<IReadOnlyList<ProjectSummary>> ListByOrgAsync(long orgId, CancellationToken ct = default)
    {
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync(ct);
        await using var cmd = new NpgsqlCommand(ListSql, conn);
        cmd.Parameters.AddWithValue("org", orgId);

        var list = new List<ProjectSummary>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            list.Add(new ProjectSummary(
                reader.GetInt64(0),
                reader.GetInt64(1),
                reader.IsDBNull(2) ? null : reader.GetFieldValue<DateTimeOffset>(2)));
        }
        return list;
    }
}
