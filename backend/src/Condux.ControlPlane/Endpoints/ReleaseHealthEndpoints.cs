using System.Globalization;
using Condux.ControlPlane.Auth;
using Condux.ControlPlane.Contracts;
using Condux.Core.Auth;
using Condux.Core.Sessions;
using Condux.Storage.ClickHouse;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Condux.ControlPlane.Endpoints;

/// <summary>Release health (ADR-0056): each release's sessions, crashes and crash-free rates over a window,
/// read from the release_sessions rollup the consumer builds from Sentry session items.</summary>
internal static class ReleaseHealthEndpoints
{
    /// <summary>The window a caller may ask for, in days. Sessions older than the project's retention are
    /// gone whatever is asked.</summary>
    public const int DefaultDays = 14;
    public const int MaxDays = 90;

    public static void MapReleaseHealthEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/projects/{projectId:long}/release-health",
                async Task<Results<Ok<ReleaseHealthResponse>, BadRequest<ErrorResponse>>> (
                    long projectId, int? days, string? release, ClickHouseReleaseHealthReader reader,
                    CancellationToken ct) =>
                {
                    var window = days ?? DefaultDays;
                    if (window is < 1 or > MaxDays)
                    {
                        return TypedResults.BadRequest(new ErrorResponse("invalid_window"));
                    }
                    var (releases, complete) = await reader.ReadAsync(
                        projectId.ToString(CultureInfo.InvariantCulture), window, release?.Trim(), ct);
                    return TypedResults.Ok(new ReleaseHealthResponse([.. releases.Select(ToRow)], window, !complete));
                })
            .WithName("listReleaseHealth").WithTags("Releases")
            .RequireAuthorization().AddEndpointFilter(OrgAuthorization.RequireProjectRole(OrgRole.Member));
    }

    internal static ReleaseHealthRow ToRow(ReleaseHealth h) =>
        new(h.Release, h.Environment, h.Started, h.Crashed, h.Abnormal, h.Unhandled, h.ErroredOnly,
            h.Users, h.CrashedUsers, h.CrashFreeSessions, h.CrashFreeUsers, h.LastSeen);
}
