// The CI upload of an Android build's R8 mapping (ADR-0057): read, split into classes and stored.
using System.Security.Cryptography;
using System.Text;
using Condux.ControlPlane.Auth;
using Condux.ControlPlane.Uploads;
using Condux.Core.Proguard;
using Condux.Core.Sessions;
using Condux.Core.SourceMaps;
using Condux.Storage.ObjectStore;
using Condux.Storage.Postgres;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Condux.ControlPlane.Endpoints;

/// <summary>
/// R8 / ProGuard mapping upload (ADR-0057): CI sends an Android build's <c>mapping.txt</c>, plain or gzipped,
/// naming the build's release and dist (versionName+versionCode and versionCode for sentry-android), and a
/// ProGuard UUID when the Sentry Gradle plugin gave the build one. Authenticated by the scoped release token
/// like the other CI uploads, and off with them when no object storage is configured. The raw file goes to
/// object storage and its classes to Postgres, where a crash's obfuscated Java frames are read back.
/// </summary>
internal static class ProguardMappingEndpoints
{
    // Sentry's own limit on a dist.
    private const int MaxDistLength = 64;

    public static void MapProguardMappingEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/proguard-mappings",
                async Task<Results<Created<ProguardMappingResponse>, UnauthorizedHttpResult, BadRequest<string>,
                    NotFound, StatusCodeHttpResult>> (
                    HttpContext http, string release, string? dist, string? uuid, ObjectStoreConfig store,
                    ReleaseTokenRepository tokens, ProguardMappingRepository mappings) =>
                {
                    if (!store.Enabled)
                    {
                        return TypedResults.NotFound();
                    }
                    if (await ReleaseTokenAuth.ResolveProjectAsync(http, tokens) is not { } projectId)
                    {
                        return TypedResults.Unauthorized();
                    }
                    if (!SessionNames.IsRelease(release))
                    {
                        return TypedResults.BadRequest("release is not one an event can carry; use the build's release");
                    }
                    dist ??= "";
                    if (dist.Length > MaxDistLength)
                    {
                        return TypedResults.BadRequest($"dist is longer than {MaxDistLength} characters");
                    }
                    Guid? proguardUuid = null;
                    if (!string.IsNullOrEmpty(uuid))
                    {
                        if (!Guid.TryParse(uuid, out var parsed))
                        {
                            return TypedResults.BadRequest("uuid is not a UUID");
                        }
                        proguardUuid = parsed;
                    }

                    var read = await UploadBodies.ReadAsync(http, ProguardMappingFile.MaxBodyBytes);
                    if (read.IsRefused)
                    {
                        return read.Refusal;
                    }
                    using var body = read.Body;

                    // Entered with the body already read, so a place is held for the parse and the write and
                    // never for a sender's pace.
                    var gate = http.RequestServices.GetRequiredService<SymbolMapUploadGate>();
                    if (!gate.TryEnter())
                    {
                        http.Response.Headers.RetryAfter = "5";
                        return TypedResults.StatusCode(StatusCodes.Status429TooManyRequests);
                    }
                    try
                    {
                        var (classes, rejection) = ProguardMappingFile.ToClassBlocks(body.Content);
                        if (classes is null)
                        {
                            return TypedResults.BadRequest(rejection!);
                        }
                        var key = ToObjectKey(projectId, release, dist);
                        // The row first, so the quota counts and expiry reaches what is stored.
                        var id = await mappings.RecordAsync(projectId, release, dist, proguardUuid, key,
                            body.Content.Length, classes, http.RequestAborted);
                        await http.RequestServices.GetRequiredService<IObjectStore>().PutAsync(
                            key, body.Content, "application/octet-stream", http.RequestAborted);
                        await UploadEviction.TryEvictAsync(http, projectId);
                        return TypedResults.Created($"/api/proguard-mappings/{id}",
                            new ProguardMappingResponse(id, release, dist, proguardUuid, classes.Count));
                    }
                    finally
                    {
                        gate.Leave();
                    }
                })
            .WithName("uploadProguardMapping").WithTags("DebugFiles");
    }

    // One key per build, so a re-upload of the same build replaces its object under the same lock. Hashed,
    // because a release may hold characters an object key should not.
    private static string ToObjectKey(long projectId, string release, string dist) =>
        ProjectObjectKeys.ToPrefix(ProjectObjectKeys.ProguardMappings, projectId)
        + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(release + "\0" + dist)));
}
