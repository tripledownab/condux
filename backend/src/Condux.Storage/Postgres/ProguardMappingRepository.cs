// R8 / ProGuard mappings in Postgres (ADR-0057): one row per mapping, and its classes one row each, so a
// crash fetches only the classes its frames name.
using System.Text;
using Condux.Core.Proguard;
using Npgsql;
using NpgsqlTypes;

namespace Condux.Storage.Postgres;

/// <summary>A stored mapping, named by its row and when its classes were last written: an upload of the same
/// build keeps the id and replaces the classes, so the pair names one set of classes.</summary>
public sealed record ProguardMappingRef(Guid Id, DateTimeOffset UploadedAt);

/// <summary>A class a lookup found: whether it fits the lookup's budget in the order the names were asked, and
/// its block when it fits and the caller does not already hold it. A name with no row is one the mapping lacks.
/// </summary>
public sealed record ProguardClassRow(string Obfuscated, string Original, bool Fits, ProguardClassBlock? Block);

/// <summary>
/// The mapping row says which build the mapping is (project, release, dist, and a ProGuard UUID when CI named
/// one) and what it costs the org's upload quota; its classes hang under it in <c>proguard_classes</c>, so
/// eviction, expiry and project deletion take them with it. Uploading the same build again replaces the
/// classes and refreshes the row's age.
/// </summary>
public sealed class ProguardMappingRepository(string connectionString)
{
    private const string RecordSql = """
        INSERT INTO proguard_mappings (id, project_id, release, dist, uuid, object_key, byte_size)
        VALUES (@id, @project, @release, @dist, @uuid, @key, @size)
        ON CONFLICT (project_id, release, dist) DO UPDATE
          SET uuid = EXCLUDED.uuid, object_key = EXCLUDED.object_key, byte_size = EXCLUDED.byte_size,
              created_at = now()
        RETURNING id;
        """;

    private const string ClearSql = "DELETE FROM proguard_classes WHERE mapping_id = @id;";

    // A UUID match first, since it names the exact build; then the release and dist the event carries.
    private const string FindSql = """
        SELECT id, created_at FROM proguard_mappings
        WHERE project_id = @project AND (uuid = ANY(@uuids) OR (release = @release AND dist = @dist))
        ORDER BY (uuid IS NOT NULL AND uuid = ANY(@uuids)) DESC, created_at DESC LIMIT 1;
        """;

    // The classes named, in the order asked, each fitting while the characters so far fit the budget: body_chars
    // is summed without touching a body, so which classes fit depends on the names alone, and a body is read from
    // disk only when it fits and the caller does not hold it already.
    private static string ToClassesSql(string column) => $"""
        WITH wanted AS (
            SELECT c.obfuscated, c.body_chars, w.pos
            FROM unnest(@names::text[]) WITH ORDINALITY AS w(name, pos)
            JOIN proguard_classes c ON c.mapping_id = @mapping AND c.{column} = w.name),
        ranked AS (
            SELECT obfuscated, sum(body_chars) OVER (ORDER BY pos, obfuscated) AS total FROM wanted)
        SELECT c.obfuscated, c.original, r.total <= @budget,
               CASE WHEN r.total <= @budget AND NOT c.obfuscated = ANY(@held::text[]) THEN c.body END
        FROM ranked r JOIN proguard_classes c ON c.mapping_id = @mapping AND c.obfuscated = r.obfuscated;
        """;

    private static readonly string ClassesByObfuscatedSql = ToClassesSql("obfuscated");
    private static readonly string ClassesByOriginalSql = ToClassesSql("original");

    // A mapping at the size cap writes over three times the rows of a large app's measured one, so it takes
    // the 120 seconds the Flutter map writes do rather than Npgsql's default of 30.
    private const int WriteTimeoutSeconds = 120;

    /// <summary>What the quota charges for one class row: a fixed cost per row and its two index entries,
    /// both names in the row and in an index, and the body's UTF-8 bytes. Counted before Postgres compresses
    /// the body, so a mapping costs no less than Postgres holds for it.</summary>
    public static long ToCost(ProguardClassBlock block) =>
        160 + 4L * Encoding.UTF8.GetByteCount(block.Obfuscated) + 4L * Encoding.UTF8.GetByteCount(block.Original)
        + Encoding.UTF8.GetByteCount(block.Text);

    /// <summary>Holds <paramref name="classes"/> as the mapping of this build, replacing any it held, and
    /// returns the row's id. Written under the object key's lock, as every row naming an object is.</summary>
    public async Task<Guid> RecordAsync(
        long projectId, string release, string dist, Guid? uuid, string objectKey, long objectBytes,
        IReadOnlyList<ProguardClassBlock> classes, CancellationToken cancellationToken = default)
    {
        await using var conn = new NpgsqlConnection(
            new NpgsqlConnectionStringBuilder(connectionString) { CommandTimeout = WriteTimeoutSeconds }.ConnectionString);
        await conn.OpenAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);
        await ObjectKeyLocks.LockAsync(conn, tx, objectKey, cancellationToken);
        Guid id;
        await using (var record = new NpgsqlCommand(RecordSql, conn, tx))
        {
            record.Parameters.AddWithValue("id", Guid.CreateVersion7());
            record.Parameters.AddWithValue("project", projectId);
            record.Parameters.AddWithValue("release", release);
            record.Parameters.AddWithValue("dist", dist);
            record.Parameters.AddWithValue("uuid", (object?)uuid ?? DBNull.Value);
            record.Parameters.AddWithValue("key", objectKey);
            record.Parameters.AddWithValue("size", objectBytes + classes.Sum(ToCost));
            id = (Guid)(await record.ExecuteScalarAsync(cancellationToken))!;
        }
        await using (var clear = new NpgsqlCommand(ClearSql, conn, tx))
        {
            clear.Parameters.AddWithValue("id", id);
            await clear.ExecuteNonQueryAsync(cancellationToken);
        }
        await using (var copy = await conn.BeginBinaryImportAsync(
            "COPY proguard_classes (mapping_id, obfuscated, original, body, body_chars) FROM STDIN (FORMAT BINARY)",
            cancellationToken))
        {
            foreach (var block in classes)
            {
                await copy.StartRowAsync(cancellationToken);
                await copy.WriteAsync(id, NpgsqlDbType.Uuid, cancellationToken);
                await copy.WriteAsync(block.Obfuscated, NpgsqlDbType.Text, cancellationToken);
                await copy.WriteAsync(block.Original, NpgsqlDbType.Text, cancellationToken);
                await copy.WriteAsync(block.Text, NpgsqlDbType.Text, cancellationToken);
                await copy.WriteAsync(block.Text.Length, NpgsqlDbType.Integer, cancellationToken);
            }
            await copy.CompleteAsync(cancellationToken);
        }
        await tx.CommitAsync(cancellationToken);
        return id;
    }

    /// <summary>The mapping a crash of this build reads: one of the event's ProGuard UUIDs if CI uploaded
    /// under it, else its release and dist; null when neither was uploaded.</summary>
    public async Task<ProguardMappingRef?> FindAsync(
        long projectId, string? release, string? dist, IReadOnlyCollection<Guid> uuids,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(release) && uuids.Count == 0)
        {
            return null;
        }
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync(cancellationToken);
        await using var cmd = new NpgsqlCommand(FindSql, conn);
        cmd.Parameters.AddWithValue("project", projectId);
        cmd.Parameters.AddWithValue("uuids", uuids.ToArray());
        cmd.Parameters.AddWithValue("release", release ?? "");
        cmd.Parameters.AddWithValue("dist", dist ?? "");
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new ProguardMappingRef(reader.GetGuid(0), reader.GetFieldValue<DateTimeOffset>(1))
            : null;
    }

    /// <summary>The classes of a mapping named by obfuscated name, or by original name when
    /// <paramref name="byOriginal"/>, in one query: which of them fit <paramref name="maxChars"/> in the order
    /// named, and the blocks of those that fit, except the obfuscated names in <paramref name="held"/>.</summary>
    public async Task<IReadOnlyList<ProguardClassRow>> ClassesAsync(
        Guid mappingId, IReadOnlyList<string> names, bool byOriginal, long maxChars, IReadOnlyCollection<string> held,
        CancellationToken cancellationToken = default)
    {
        var rows = new List<ProguardClassRow>();
        if (names.Count == 0)
        {
            return rows;
        }
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync(cancellationToken);
        await using var cmd = new NpgsqlCommand(byOriginal ? ClassesByOriginalSql : ClassesByObfuscatedSql, conn);
        cmd.Parameters.AddWithValue("mapping", mappingId);
        cmd.Parameters.AddWithValue("names", names.ToArray());
        cmd.Parameters.AddWithValue("budget", maxChars);
        cmd.Parameters.AddWithValue("held", held.ToArray());
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var (obfuscated, original) = (reader.GetString(0), reader.GetString(1));
            rows.Add(new ProguardClassRow(obfuscated, original, reader.GetBoolean(2),
                reader.IsDBNull(3) ? null : new ProguardClassBlock(original, obfuscated, reader.GetString(3))));
        }
        return rows;
    }
}
