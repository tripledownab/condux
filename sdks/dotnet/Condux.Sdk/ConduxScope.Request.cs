// The request layer of ConduxScope: one request's own enrichment, and how it lays over the process state.

using System.Diagnostics;
using System.Security.Cryptography;

namespace Condux.Sdk;

public static partial class ConduxScope
{
    // Every Dispose restores the previous scope, since that applies only to the flow calling it and the first
    // may have run on another flow; the request's end is recorded by the first.
    private sealed class RequestScope(RequestState state, RequestState? previous) : IDisposable
    {
        public void Dispose()
        {
            state.End();
            Current.Value = previous;
        }
    }

    // The context an event from an ended request scope carries. Work the request started (a timer, a thread,
    // a task nobody awaited) keeps the scope after the request, so its events keep the request's user, which
    // is right for the request's own follow up work and wrong for a shared loop that happened to start
    // there. The SDK cannot tell them apart; the server can, from how long after the end they arrive.
    internal const string ScopeContextName = "condux_scope";

    // One request's enrichment. Every task the request starts (Task.Run, Parallel.For, Task.WhenAll) flows
    // the same AsyncLocal and so shares this instance, which is why each read and write takes its lock, as
    // the process state takes Gate. Unlocked, parallel writers inside one request threw out of SetTag and
    // dropped events whose capture met a write mid-merge.
    // A null user (with userSet), tag or context here is an explicit clear, kept so that it hides the
    // process value for this request: otherwise a user set outside any request (middleware registered in
    // the wrong order) would ride every request that tried to clear it.
    private sealed class RequestState
    {
        private readonly object sync = new();
        private readonly Dictionary<string, string?> tags = [];
        private readonly Dictionary<string, IReadOnlyDictionary<string, object?>?> contexts = [];
        private readonly List<Breadcrumb> trail = [];
        private bool userSet;
        private ConduxUser? user;

        private readonly string scopeId = RandomNumberGenerator.GetHexString(16, lowercase: true);
        private long endedAt; // a Stopwatch timestamp; 0 while the request runs

        // Records when the request ended, once: a second call (a using and an explicit Dispose) keeps the
        // first. Nothing set in the scope changes.
        public void End() => Interlocked.CompareExchange(ref endedAt, Stopwatch.GetTimestamp(), 0);

        // The ScopeContextName context for an event captured now; null while the request runs.
        public IReadOnlyDictionary<string, object?>? ToEndedContext()
        {
            var ended = Interlocked.Read(ref endedAt);
            return ended == 0 ? null : new Dictionary<string, object?>
            {
                ["ended_ms_ago"] = (long)Stopwatch.GetElapsedTime(ended).TotalMilliseconds,
                ["scope_id"] = scopeId,
            };
        }

        public void SetUser(ConduxUser? value)
        {
            lock (sync)
            {
                user = value;
                userSet = true;
            }
        }

        public void SetTag(string key, string? value)
        {
            lock (sync)
            {
                tags[key] = value;
            }
        }

        public void SetContext(string name, IReadOnlyDictionary<string, object?>? value)
        {
            lock (sync)
            {
                contexts[name] = value;
            }
        }

        public void AddBreadcrumb(Breadcrumb crumb)
        {
            lock (sync)
            {
                trail.Add(crumb);
                if (trail.Count > MaxBreadcrumbs)
                {
                    trail.RemoveRange(0, trail.Count - MaxBreadcrumbs);
                }
            }
        }

        public void Clear()
        {
            lock (sync)
            {
                user = null;
                userSet = false;
                tags.Clear();
                contexts.Clear();
                trail.Clear();
            }
        }

        // Lays this request's values over a snapshot of the process state and returns the user, all under
        // the lock, so a parallel task's write cannot change a collection while it is enumerated here.
        public ConduxUser? LayOver(
            ConduxUser? processUser,
            Dictionary<string, string> mergedTags,
            Dictionary<string, IReadOnlyDictionary<string, object?>> mergedContexts,
            List<Breadcrumb> mergedTrail)
        {
            lock (sync)
            {
                foreach (var (key, value) in tags)
                {
                    if (value is null)
                    {
                        mergedTags.Remove(key);
                    }
                    else
                    {
                        mergedTags[key] = value;
                    }
                }
                foreach (var (name, value) in contexts)
                {
                    if (value is null)
                    {
                        mergedContexts.Remove(name);
                    }
                    else
                    {
                        mergedContexts[name] = value;
                    }
                }
                // Concatenated, not merged: the trail is a sequence. The process-level crumbs genuinely
                // happened before the ones recorded during the request.
                mergedTrail.AddRange(trail);
                return userSet ? user : processUser;
            }
        }
    }
}
