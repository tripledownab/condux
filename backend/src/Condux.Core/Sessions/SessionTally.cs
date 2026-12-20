namespace Condux.Core.Sessions;

/// <summary>
/// What one session update, or one bucket of a pre-aggregated <c>sessions</c> item, adds to a release's
/// health: the counters Sentry's relay derives from it, and the members of the two distinct sets. Nothing
/// about the session itself is kept, so a later update of the same session cannot replace an earlier one;
/// it adds to it, as in Sentry.
/// </summary>
/// <param name="Release">The release the session ran, validated as Sentry validates it.</param>
/// <param name="Environment">The environment, or empty when absent or not one Sentry accepts.</param>
/// <param name="StartedUnixMs">When the session started; every counter is filed under this time.</param>
/// <param name="Started">Sessions started: 1 on an update with <c>init</c>, the bucket's total for an aggregate.</param>
/// <param name="Crashed">Updates or bucket counts that ended crashed.</param>
/// <param name="Abnormal">Updates or bucket counts that ended abnormally (an ANR, a kill without a crash).</param>
/// <param name="Unhandled">Updates or bucket counts that ended with an unhandled error that did not crash.</param>
/// <param name="ErroredCount">An aggregate's errored sessions, already counted by the SDK.</param>
/// <param name="ErroredSessionId">A single session's id when it has errored, so its updates count once.</param>
/// <param name="UserKey">The session's distinct id, keyed with the project's salt, or empty.</param>
/// <param name="UserCrashed">Whether that user's session crashed, for crash-free users.</param>
/// <param name="UpdateId">An id for one session's update, equal for an exact repeat of it, so the consumer
/// counts a re-sent update once; null for an aggregate bucket or an update with no session id, and absent
/// from a message the relay of an earlier release published.</param>
public sealed record SessionTally(
    string Release,
    string Environment,
    long StartedUnixMs,
    int Started,
    int Crashed,
    int Abnormal,
    int Unhandled,
    int ErroredCount,
    string ErroredSessionId,
    string UserKey,
    bool UserCrashed,
    string? UpdateId = null);
