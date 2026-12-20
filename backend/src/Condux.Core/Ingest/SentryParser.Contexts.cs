using System.Text.Json;
using Condux.Core.Events;

namespace Condux.Core.Ingest;

/// <summary>Reading Sentry's <c>contexts</c> object: the short facet strings the issue page and the
/// facets panel group by, every context as the SDK sent it, and the trace id.</summary>
public static partial class SentryParser
{
    // Each facet's label, the first of these members the context carries. The device's is its model,
    // never its name: sentry-dart names a Dart event's device after the host name (Platform.localHostname,
    // sent when sendDefaultPii is on), so a phone read as "localhost" and a desktop as someone's machine.
    private static readonly (string Context, string[] Labels)[] Facets =
    [
        ("browser", ["name"]),
        ("os", ["name"]),
        ("runtime", ["name"]),
        ("device", ["model", "family"]),
    ];

    // Flatten the well-known contexts to facet-friendly "name version" strings; trace is handled apart.
    private static IReadOnlyDictionary<string, string> ParseContexts(JsonElement root)
    {
        var dict = new Dictionary<string, string>();
        if (!root.TryGetMember("contexts", out var contexts) || contexts.ValueKind != JsonValueKind.Object)
        {
            return dict;
        }

        foreach (var (name, labels) in Facets)
        {
            if (contexts.TryGetMember(name, out var ctx) && ctx.ValueKind == JsonValueKind.Object)
            {
                var label = labels.Select(member => GetString(ctx, member)).FirstOrDefault(v => !string.IsNullOrEmpty(v));
                var version = GetString(ctx, "version");
                if (!string.IsNullOrEmpty(label))
                {
                    dict[name] = string.IsNullOrEmpty(version) ? label : $"{label} {version}";
                }
            }
        }

        return dict;
    }

    // How deep a context's nested objects are opened into dotted keys. Below it a member stays one JSON
    // text, as an array always does.
    private const int ContextMemberDepth = 4;

    // Opening repeats the parent's key in every child's, so the sender would size that copying: one long
    // name over many children. So a path is opened only while short, and only so many members per event
    // are opened at all; past either, the object stays one JSON text, which costs what was sent.
    private const int MaxOpenedKeyLength = 128;
    private const int MaxOpenedMembers = 1000;

    // Every context the SDK sent, Sentry's own (app, device, culture) and the app's (any name it chose),
    // each member as text: a string as itself, anything else as its JSON. A nested object is opened into
    // dotted keys ("headers.Authorization") rather than kept as one JSON text, because SDKs nest what the
    // scrub must find by its key (a response context's headers and cookies), and the scrub reads keys.
    private static IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> ParseContextDetails(JsonElement root)
    {
        var details = new Dictionary<string, IReadOnlyDictionary<string, string>>();
        if (!root.TryGetMember("contexts", out var contexts) || contexts.ValueKind != JsonValueKind.Object)
        {
            return details;
        }
        var opened = MaxOpenedMembers;
        foreach (var context in contexts.EnumerateObject())
        {
            if (context.Value.ValueKind != JsonValueKind.Object)
            {
                continue;
            }
            var members = new Dictionary<string, string>();
            AddContextMembers(context.Value, "", ContextMemberDepth, members, ref opened);
            if (members.Count > 0)
            {
                details[context.Name] = members;
            }
        }
        return details;
    }

    private static void AddContextMembers(
        JsonElement obj, string prefix, int depth, Dictionary<string, string> members, ref int opened)
    {
        foreach (var member in obj.EnumerateObject())
        {
            var key = prefix + member.Name;
            if (member.Value.ValueKind == JsonValueKind.Object && depth > 1
                && key.Length <= MaxOpenedKeyLength && member.Value.GetPropertyCount() <= opened)
            {
                opened -= member.Value.GetPropertyCount();
                AddContextMembers(member.Value, key + ".", depth - 1, members, ref opened);
            }
            else
            {
                members[key] = member.Value.ValueKind == JsonValueKind.String
                    ? member.Value.GetString() ?? ""
                    : member.Value.GetRawText();
            }
        }
    }

    private static string? ParseTraceId(JsonElement root) =>
        root.TryGetMember("contexts", out var contexts) && contexts.ValueKind == JsonValueKind.Object
        && contexts.TryGetMember("trace", out var trace) && trace.ValueKind == JsonValueKind.Object
            ? GetString(trace, "trace_id")
            : null;
}
