using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Condux.Core.Events;
using Condux.Core.Http;
using Condux.Core.Scrub;
using Condux.Core.Sessions;

namespace Condux.Core.Ingest;

/// <summary>
/// Reads the release-health items of a Sentry envelope into <see cref="SessionTally"/> values: a
/// <c>session</c> item is one session's update (what mobile and browser SDKs send), a <c>sessions</c> item a
/// list of per-minute buckets a server SDK counted itself. The counting follows Sentry's relay
/// (<c>relay-server/src/metrics_extraction/sessions</c>), so the numbers read the same as Sentry's. An item
/// that cannot be read, or carries no release Sentry would accept, adds nothing; it never fails the envelope.
/// </summary>
public static class SentrySessions
{
    /// <summary>The most tallies one envelope may add, the same as the session items it may carry. A real
    /// envelope carries one or two; a sender that packs more is cut off here. Each tally repeats its release,
    /// so this is what bounds the message the relay publishes, whatever the body held: well under the
    /// broker's message limit even with every release at its longest and fully escaped.</summary>
    public const int MaxTalliesPerEnvelope = SentryEnvelopeReader.MaxSessionItems;

    /// <summary>The tallies in <paramref name="items"/>, each a <c>session</c> or <c>sessions</c> payload,
    /// with each distinct id keyed with <paramref name="userKeySalt"/> so the raw id is never kept.</summary>
    public static IReadOnlyList<SessionTally> ToTallies(IReadOnlyList<SessionItem> items, string userKeySalt)
    {
        var tallies = new List<SessionTally>();
        foreach (var item in items)
        {
            if (tallies.Count >= MaxTalliesPerEnvelope)
            {
                break;
            }
            try
            {
                using var doc = JsonDocument.Parse(item.Payload);
                if (doc.RootElement.ValueKind != JsonValueKind.Object || !JsonStrings.AreText(item.Payload))
                {
                    continue;
                }
                if (item.Type == SessionItem.Session)
                {
                    AddUpdate(doc.RootElement, userKeySalt, tallies);
                }
                else
                {
                    AddAggregates(doc.RootElement, userKeySalt, tallies);
                }
            }
            catch (JsonException)
            {
                // One unreadable item costs only itself, as Sentry drops it alone.
            }
        }
        return tallies;
    }

    // A field of the wrong kind refuses the whole update, as relay's typed parse does, rather than reading
    // as its default: a status of 5 is not "ok", and init of "true" is not a session that never started.
    private static void AddUpdate(JsonElement root, string salt, List<SessionTally> tallies)
    {
        if (!TryReadAttrs(root, out var release, out var environment)
            || ToUnixMs(GetString(root, "started")) is not { } started
            || !TryRead(root, "status", JsonValueKind.String, out var statusEl)
            || !TryRead(root, "errors", JsonValueKind.Number, out var errorsEl)
            || !TryRead(root, "sid", JsonValueKind.String, out var sidEl)
            || !TryReadBool(root, "init", out var init))
        {
            return;
        }
        long errors = 0;
        Guid id = Guid.Empty;
        if ((errorsEl is { } e && (!e.TryGetInt64(out errors) || errors < 0))
            || (sidEl is { } sidValue && !Guid.TryParse(sidValue.GetString(), out id)))
        {
            return;
        }
        var status = statusEl?.GetString() ?? "ok";
        // Every status but ok and exited is an error, an unknown one included, as relay's is_error says.
        var errored = errors > 0 || status is not ("ok" or "exited");
        var sid = (sidEl is null ? Guid.NewGuid() : id).ToString("N");

        tallies.Add(new SessionTally(
            release, environment, started,
            Started: init ? 1 : 0,
            Crashed: status == "crashed" ? 1 : 0,
            Abnormal: status == "abnormal" ? 1 : 0,
            Unhandled: status == "unhandled" ? 1 : 0,
            ErroredCount: 0,
            ErroredSessionId: errored ? sid : "",
            UserKey: ToUserKey(GetString(root, "did"), salt),
            UserCrashed: status == "crashed",
            UpdateId: sidEl is null ? null : ToUpdateId(root)));
    }

    // The fields that tell one update of a session from another, hashed into an id, so the consumer can skip
    // an update the SDK sent again: sentry-android re-sends a crash envelope from its cache on the next launch
    // when the first send's answer was lost to the dying process. Read as sent, so an exact repeat matches.
    private static readonly string[] UpdateFields = ["sid", "seq", "timestamp", "status", "init", "errors"];

    private static string ToUpdateId(JsonElement root)
    {
        var text = string.Join('\0', UpdateFields.Select(name => root.TryGetMember(name, out var v) ? v.GetRawText() : ""));
        return new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(text)).AsSpan(0, 16)).ToString("N");
    }

    private static void AddAggregates(JsonElement root, string salt, List<SessionTally> tallies)
    {
        if (!TryReadAttrs(root, out var release, out var environment)
            || !root.TryGetMember("aggregates", out var buckets) || buckets.ValueKind != JsonValueKind.Array)
        {
            return;
        }
        foreach (var bucket in buckets.EnumerateArray())
        {
            if (tallies.Count >= MaxTalliesPerEnvelope)
            {
                return;
            }
            if (bucket.ValueKind != JsonValueKind.Object || ToUnixMs(GetString(bucket, "started")) is not { } started
                || !TryCount(bucket, "exited", out var exited) || !TryCount(bucket, "errored", out var errored)
                || !TryCount(bucket, "abnormal", out var abnormal) || !TryCount(bucket, "unhandled", out var unhandled)
                || !TryCount(bucket, "crashed", out var crashed)
                // Summed as longs: five counts each at the u32 ceiling would wrap an int.
                || (long)exited + errored + abnormal + unhandled + crashed > int.MaxValue)
            {
                continue;
            }
            tallies.Add(new SessionTally(
                release, environment, started,
                Started: exited + errored + abnormal + unhandled + crashed,
                Crashed: crashed,
                Abnormal: abnormal,
                Unhandled: unhandled,
                ErroredCount: errored + abnormal + unhandled + crashed,
                ErroredSessionId: "",
                UserKey: ToUserKey(GetString(bucket, "did"), salt),
                UserCrashed: crashed > 0));
        }
    }

    private static bool TryReadAttrs(JsonElement root, out string release, out string environment)
    {
        var attrs = root.TryGetMember("attrs", out var a) && a.ValueKind == JsonValueKind.Object ? a : default;
        var sent = attrs.ValueKind == JsonValueKind.Object ? GetString(attrs, "release") : null;
        release = sent ?? "";
        environment = SessionNames.ToEnvironment(attrs.ValueKind == JsonValueKind.Object ? GetString(attrs, "environment") : null);
        return SessionNames.IsRelease(sent);
    }

    // Absent reads as the field's default; present but of another kind refuses the item.
    private static bool TryRead(JsonElement el, string name, JsonValueKind kind, out JsonElement? value)
    {
        value = el.TryGetMember(name, out var v) && v.ValueKind != JsonValueKind.Null ? v : null;
        return value is null || value.Value.ValueKind == kind;
    }

    private static bool TryReadBool(JsonElement el, string name, out bool value)
    {
        value = false;
        if (!el.TryGetMember(name, out var v) || v.ValueKind == JsonValueKind.Null)
        {
            return true;
        }
        value = v.ValueKind == JsonValueKind.True;
        return v.ValueKind is JsonValueKind.True or JsonValueKind.False;
    }

    // A bucket count is a u32 in relay: absent is 0, anything but a whole number in range refuses the bucket.
    private static bool TryCount(JsonElement bucket, string name, out int count)
    {
        count = 0;
        if (!bucket.TryGetMember(name, out var v) || v.ValueKind == JsonValueKind.Null)
        {
            return true;
        }
        return v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out count) && count >= 0;
    }

    // A nil UUID means "no distinct id", as relay's nil_to_none reads it.
    private static string ToUserKey(string? did, string salt) =>
        string.IsNullOrEmpty(did) || (Guid.TryParse(did, out var g) && g == Guid.Empty)
            ? ""
            : UserKeys.Derive(new EventUser { Id = did }, salt);

    // RFC 3339 only, as relay's serde reads it: a date and a time joined by T, so "2026" or "12/09/2026",
    // which a lenient parse would accept, are refused.
    private static long? ToUnixMs(string? iso) =>
        iso is { Length: >= 19 } && iso[10] is 'T' or 't'
        && DateTimeOffset.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)
            ? at.ToUnixTimeMilliseconds()
            : null;

    private static string? GetString(JsonElement el, string name) =>
        el.TryGetMember(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}

/// <summary>A release-health item of an envelope: its type (<see cref="Session"/> or
/// <see cref="Sessions"/>) and its payload bytes.</summary>
public sealed record SessionItem(string Type, byte[] Payload)
{
    public const string Session = "session";
    public const string Sessions = "sessions";
}
