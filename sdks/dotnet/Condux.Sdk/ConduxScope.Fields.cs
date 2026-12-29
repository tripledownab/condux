// The read side of ConduxScope: the snapshot one event is built from, merging the request layer over the
// process state.

namespace Condux.Sdk;

public static partial class ConduxScope
{
    // The scope's contribution to an event, holding only the parts that are actually set: the payload
    // omits nulls, so an unenriched event keeps its exact wire shape. Snapshotted under the lock, because
    // another thread may enrich while this event serializes.
    // The request scope layers OVER the process state rather than replacing it, so a request keeps the
    // deployment-wide tags while overriding the ones it sets itself. A request's clear hides the process
    // value.
    internal static ScopeFields Fields()
    {
        var request = Current.Value;

        ConduxUser? user;
        Dictionary<string, string> tags;
        Dictionary<string, IReadOnlyDictionary<string, object?>> contexts;
        List<Breadcrumb> trail;
        lock (Gate)
        {
            user = currentUser;
            tags = new Dictionary<string, string>(Tags);
            contexts = new Dictionary<string, IReadOnlyDictionary<string, object?>>(Contexts);
            trail = [.. Trail];
        }

        if (request is not null)
        {
            user = request.LayOver(user, tags, contexts, trail);
            if (request.ToEndedContext() is { } ended)
            {
                contexts[ScopeContextName] = ended;
            }

            if (trail.Count > MaxBreadcrumbs)
            {
                trail.RemoveRange(0, trail.Count - MaxBreadcrumbs);
            }
        }

        return new ScopeFields(
            user,
            tags.Count > 0 ? tags : null,
            contexts.Count > 0 ? contexts : null,
            trail.Count > 0 ? new BreadcrumbEnvelope { Values = [.. trail] } : null);
    }
}

// The scope snapshot a single event is built from.
internal readonly record struct ScopeFields(
    ConduxUser? User,
    IReadOnlyDictionary<string, string>? Tags,
    IReadOnlyDictionary<string, IReadOnlyDictionary<string, object?>>? Contexts,
    BreadcrumbEnvelope? Breadcrumbs);
