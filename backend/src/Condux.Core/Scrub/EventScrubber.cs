using Condux.Core.Events;

namespace Condux.Core.Scrub;

/// <summary>
/// Applies <see cref="Scrubber"/> across a full <see cref="Event"/>: message, exception values,
/// breadcrumb messages, frame context and locals, and the breadcrumb data, tag, extra, context, request
/// header and module maps, so secrets never reach storage or a model.
///
/// <para><b>This is the only scrub on the ingest path, not one of two.</b> A previous version of this
/// comment said the relay also scrubbed the raw request body first. It does not, and it has no code
/// that ever did: both ingest endpoints parse, call this once, and publish the result. The correction
/// matters because a reader deciding how much this pass can safely be relaxed was being told there was
/// another one behind it.</para>
/// </summary>
public static class EventScrubber
{
    /// <param name="userKeySalt">The project's salt for the pseudonymous counting key. Taken as a
    /// parameter rather than read from configuration because it is per project, and the relay already
    /// holds the authenticated project when it calls this.</param>
    public static Event Scrub(Event e, string userKeySalt) => e with
    {
        Message = e.Message is null ? null : Scrubber.ScrubString(e.Message),
        // What names the operation, not only what describes it: a transaction is a route or a span name,
        // and an exception type or a fingerprint component is whatever the sender called it. Each is
        // shown as the issue's title or used to group it, and any of them can be built from a URL.
        Transaction = e.Transaction is null ? null : Scrubber.ScrubString(e.Transaction),
        Fingerprint = e.Fingerprint.Select(Scrubber.ScrubString).ToList(),
        Exceptions = e.Exceptions.Select(ScrubException).ToList(),
        Breadcrumbs = e.Breadcrumbs
            .Select(b => b with
            {
                Message = b.Message is null ? null : Scrubber.ScrubString(b.Message),
                Data = ScrubMap(b.Data),
            })
            .ToList(),
        Tags = ScrubMap(e.Tags),
        Extra = ScrubMap(e.Extra),
        // Modules keys are package names by convention, not field names, so the sensitive key rule does
        // not fit here: it substring matches "token", "secret", "password" and "apikey", which redacted
        // the version of jsonwebtoken, csrf-token, secretbox and tokenizer. Those are ordinary
        // dependencies, and their installed version is what a CVE exposure read needs (ADR-0041).
        // Values still go through the string scrub. Nothing validates these keys, so the exemption does
        // give up a protection, and it is accepted because that protection was incidental rather than
        // designed: it fired only when a key happened to contain one of four substrings, and no shape
        // check replaces it, since a short unprefixed secret is not distinguishable from a version
        // string. Reviewed deliberately, 2026-09-03. Fuller reasoning in ADR-0041.
        Modules = ScrubMap(e.Modules, redactSensitiveKeys: false),
        // Privacy-first user capture: derive the pseudonymous counting key from the raw identifiers,
        // then redact the email (ScrubString redacts email shapes) and drop the IP, so neither ever
        // reaches storage.
        //
        // Derived unconditionally. This used to keep an incoming UserKey when one was set, and no
        // parser has ever set one, so the branch decided nothing. It is removed rather than left,
        // because the day a parser did map a field to it a sender would be choosing the pseudonym:
        // they could poison a project's counts, or submit another person's key, and the salt below
        // would be bypassed entirely by the one input nobody keys.
        UserKey = UserKeys.Derive(e.User, userKeySalt),
        User = e.User is null ? null : e.User with
        {
            Id = e.User.Id is null ? null : Scrubber.ScrubString(e.User.Id),
            Username = e.User.Username is null ? null : Scrubber.ScrubString(e.User.Username),
            Email = e.User.Email is null ? null : Scrubber.ScrubString(e.User.Email),
            IpAddress = null,
        },
        Request = e.Request is null ? null : e.Request with
        {
            Url = e.Request.Url is null ? null : Scrubber.ScrubString(e.Request.Url),
            QueryString = e.Request.QueryString is null ? null : Scrubber.ScrubString(e.Request.QueryString),
            Headers = ScrubMap(e.Request.Headers),
        },
        Contexts = ScrubMap(e.Contexts),
        ContextDetails = e.ContextDetails.ToDictionary(context => context.Key, context => ScrubContext(context)),
    };

    // A context's members are keyed by their dotted path ("headers.Authorization"), so a member is redacted
    // when any step of its path, or the context's own name, is a sensitive key; its text is scrubbed
    // otherwise. The device's name is not kept: sentry-dart sets it to the host name, which names a
    // machine and nothing about the error.
    private static IReadOnlyDictionary<string, string> ScrubContext(
        KeyValuePair<string, IReadOnlyDictionary<string, string>> context)
    {
        var result = new Dictionary<string, string>(context.Value.Count);
        foreach (var (key, value) in context.Value)
        {
            if (context.Key == "device" && key == "name")
            {
                continue;
            }
            result[key] = Scrubber.IsSensitiveKey(context.Key) || IsSensitivePath(key)
                ? Scrubber.Redacted
                : Scrubber.ScrubString(value);
        }
        return result;
    }

    // Each step of the path, and its last few steps joined, since an SDK's own key may hold a dot
    // ("client.address" inside a span's data reads as the path data, client, address). Only the last few:
    // the sender chooses how many dots a key holds, and every tail would cost the square of that.
    private const int JoinedTailSteps = 4;

    private static bool IsSensitivePath(string path)
    {
        var steps = path.Split('.');
        var tails = Enumerable.Range(Math.Max(0, steps.Length - JoinedTailSteps), Math.Min(steps.Length, JoinedTailSteps));
        return steps.Any(Scrubber.IsSensitiveKey)
            || tails.Any(i => Scrubber.IsSensitiveKey(string.Join('.', steps[i..])));
    }

    private static ExceptionValue ScrubException(ExceptionValue x) =>
        x with
        {
            Type = x.Type is null ? null : Scrubber.ScrubString(x.Type),
            Value = x.Value is null ? null : Scrubber.ScrubString(x.Value),
            Stacktrace = x.Stacktrace is null
                ? null
                : x.Stacktrace with { Frames = x.Stacktrace.Frames.Select(ScrubFrame).ToList() },
        };

    // Source context and locals are code content and can carry secrets; every line and value goes
    // through the string scrub, and sensitive var names are redacted outright.
    private static Frame ScrubFrame(Frame f) => f with
    {
        ContextLine = f.ContextLine is null ? null : Scrubber.ScrubString(f.ContextLine),
        ContextBefore = f.ContextBefore.Select(Scrubber.ScrubString).ToList(),
        ContextAfter = f.ContextAfter.Select(Scrubber.ScrubString).ToList(),
        Vars = ScrubMap(f.Vars),
    };

    /// <param name="redactSensitiveKeys">
    /// Whether a key that names a credential drops its value outright. True for every map whose key is
    /// a field name chosen by the reporting app: a header, a tag, an extra, a frame local. False only
    /// where the key is data in its own right, which today means <see cref="Event.Modules"/> alone.
    /// </param>
    private static IReadOnlyDictionary<string, string> ScrubMap(
        IReadOnlyDictionary<string, string> map, bool redactSensitiveKeys = true)
    {
        var result = new Dictionary<string, string>(map.Count);
        foreach (var (key, value) in map)
        {
            result[key] = redactSensitiveKeys && Scrubber.IsSensitiveKey(key)
                ? "[redacted]"
                : Scrubber.ScrubString(value);
        }
        return result;
    }
}
