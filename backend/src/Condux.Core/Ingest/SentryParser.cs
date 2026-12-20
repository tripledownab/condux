using System.Globalization;
using System.Text;
using System.Text.Json;
using Condux.Core.Events;
using Condux.Core.Http;

namespace Condux.Core.Ingest;

/// <summary>
/// Parses Sentry-SDK payloads into the internal <see cref="Event"/> model — both the
/// classic <c>/store/</c> single-event JSON and the newline-delimited <c>/envelope/</c>
/// format — so existing Sentry SDKs work by only swapping the DSN.
/// </summary>
/// <remarks>Both entry points report a <see cref="ParseOutcome"/> rather than a nullable event, so the
/// caller can tell "carried nothing to store" from "could not be parsed" and answer each correctly.
/// Collapsing the two loses malformed events silently.</remarks>
public static partial class SentryParser
{
    /// <summary>Parse a <c>/store/</c> payload: one JSON event object.</summary>
    public static ParseResult ParseStore(ReadOnlySpan<byte> json) => FromPayload(json.ToArray());

    /// <inheritdoc cref="ParseStore(ReadOnlySpan{byte})"/>
    public static ParseResult ParseStore(string json) => FromPayload(Encoding.UTF8.GetBytes(json));

    /// <summary>Parse an <c>/envelope/</c> payload, returning its first event item and the envelope
    /// header's <c>sent_at</c>.</summary>
    public static ParseResult ParseEnvelope(ReadOnlySpan<byte> body)
    {
        var outcome = SentryEnvelopeReader.TryFindEventPayload(body, out var payload, out var header, out var sessions);
        return outcome switch
        {
            ParseOutcome.Parsed => FromPayload(payload) with { SentAtUnixMs = ParseSentAt(header), Sessions = sessions },
            ParseOutcome.Malformed => ParseResult.Malformed,
            _ => ParseResult.NoEvent with { SentAtUnixMs = ParseSentAt(header), Sessions = sessions },
        };
    }

    /// <inheritdoc cref="ParseEnvelope(ReadOnlySpan{byte})"/>
    public static ParseResult ParseEnvelope(string body) => ParseEnvelope(Encoding.UTF8.GetBytes(body));

    private static ParseResult FromPayload(byte[] payload)
    {
        try
        {
            using var doc = JsonDocument.Parse(payload);
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !JsonStrings.AreText(payload))
            {
                return ParseResult.Malformed;
            }
            // A transaction, user feedback or a CSP report is not an error, so it carries nothing to store,
            // as an envelope carrying only such an item already does. Sentry's own ingest routes only the
            // default and error types to its error pipeline.
            return GetString(doc.RootElement, "type") is "transaction" or "feedback" or "csp"
                ? ParseResult.NoEvent
                : ParseResult.Parsed(FromRoot(doc.RootElement));
        }
        catch (JsonException)
        {
            return ParseResult.Malformed;
        }
    }

    private static Event FromRoot(JsonElement root)
    {
        string? sdkName = null;
        string? sdkVersion = null;
        if (root.TryGetMember("sdk", out var sdk) && sdk.ValueKind == JsonValueKind.Object)
        {
            sdkName = GetString(sdk, "name");
            sdkVersion = GetString(sdk, "version");
        }

        return new Event
        {
            EventId = EventIds.ToEventId(GetString(root, "event_id")),
            TimestampUnixMs = ParseTimestamp(root),
            Platform = GetString(root, "platform"),
            // The protocol defaults an event's level to error, and stock SDKs rely on it: a captured
            // Android exception carries no level at all. Sentry's ingest applies the default to an
            // unrecognised value too.
            Level = ParseLevel(root) ?? Level.Error,
            Logger = GetString(root, "logger"),
            ServerName = GetString(root, "server_name"),
            Release = GetString(root, "release"),
            Environment = GetString(root, "environment"),
            Transaction = GetString(root, "transaction"),
            Message = ParseMessage(root),
            Exceptions = ParseExceptions(root),
            Breadcrumbs = ParseBreadcrumbs(root),
            Tags = ParseStringMap(root, "tags"),
            Extra = ParseStringMap(root, "extra"),
            Fingerprint = ParseStringArray(root, "fingerprint"),
            SdkName = sdkName,
            SdkVersion = sdkVersion,
            User = ParseUser(root),
            Request = ParseRequest(root),
            Contexts = ParseContexts(root),
            ContextDetails = ParseContextDetails(root),
            Dist = GetString(root, "dist"),
            TraceId = ParseTraceId(root),
            Modules = ParseStringMap(root, "modules"),
            DebugImages = ParseDebugImages(root),
        };
    }

    private static EventUser? ParseUser(JsonElement root)
    {
        if (!root.TryGetMember("user", out var user) || user.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        return new EventUser
        {
            Id = GetString(user, "id"),
            Username = GetString(user, "username"),
            Email = GetString(user, "email"),
            IpAddress = GetString(user, "ip_address"),
        };
    }

    private static RequestInfo? ParseRequest(JsonElement root)
    {
        if (!root.TryGetMember("request", out var request) || request.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        return new RequestInfo
        {
            Url = GetString(request, "url"),
            Method = GetString(request, "method"),
            QueryString = GetString(request, "query_string"),
            Headers = ParseStringMap(request, "headers"),
        };
    }

    private static string? ParseMessage(JsonElement root)
    {
        if (!root.TryGetMember("message", out var m))
        {
            return null;
        }
        if (m.ValueKind == JsonValueKind.String)
        {
            return m.GetString();
        }
        if (m.ValueKind == JsonValueKind.Object)
        {
            return GetString(m, "formatted") ?? GetString(m, "message");
        }
        return null;
    }
    private static IReadOnlyList<Breadcrumb> ParseBreadcrumbs(JsonElement root)
    {
        if (!TryGetValuesArray(root, "breadcrumbs", out var values))
        {
            return [];
        }

        var list = new List<Breadcrumb>();
        foreach (var item in values.EnumerateArray())
        {
            list.Add(new Breadcrumb
            {
                TimestampUnixMs = ParseTimestamp(item),
                Type = GetString(item, "type"),
                Category = GetString(item, "category"),
                Message = GetString(item, "message"),
                // The protocol's breadcrumb default is info, not the event's error.
                Level = ParseLevel(item) ?? Level.Info,
                Data = ParseStringMap(item, "data"),
            });
        }
        return list;
    }
}
