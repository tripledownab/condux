using Condux.Core.Events;
using Condux.Core.Ingest;
using Condux.Core.Scrub;
using Xunit;

namespace Condux.Core.Tests;

/// <summary>
/// Sentry's <c>contexts</c>: the device facet names the device by its model, and every context the SDK
/// sent is kept, scrubbed like extra, through the stored form. The shapes are what sentry_flutter 9.6.0
/// sent from an Android phone: a Dart event's device context carries the host name and no model, while
/// sentry-android's carries the model.
/// </summary>
public class SentryContextsTests
{
    private const string Salt = "0123456789abcdef0123456789abcdef";

    private static Event Parse(string contexts) =>
        SentryParser.ParseStore($$"""{"message":"m","contexts":{{contexts}}}""").Event!;

    [Fact]
    public void The_device_facet_is_the_model_and_never_the_host_name()
    {
        var e = Parse("""{"device":{"name":"localhost","model":"SM-G986B","family":"Galaxy"}}""");

        Assert.Equal("SM-G986B", e.Contexts["device"]);
    }

    [Fact]
    public void A_device_with_no_model_falls_back_to_its_family()
    {
        var e = Parse("""{"device":{"name":"localhost","family":"iPhone"}}""");

        Assert.Equal("iPhone", e.Contexts["device"]);
    }

    [Fact]
    public void A_device_named_only_by_its_host_has_no_facet()
    {
        var e = Parse("""{"device":{"name":"localhost","processor_count":8}}""");

        Assert.False(e.Contexts.ContainsKey("device"));
        Assert.Equal("localhost", e.ContextDetails["device"]["name"]);
    }

    [Fact]
    public void Every_context_is_kept_with_each_member_as_text()
    {
        var e = Parse("""
        {
          "api_details": { "endpoint": "condux-test/api-error", "status_code": 422, "response_time_ms": 321 },
          "app": { "app_version": "1.6.1", "app_build": "365", "in_foreground": true },
          "nested": { "limits": { "max": 3 } },
          "empty": {},
          "not_an_object": 7
        }
        """);

        Assert.Equal("condux-test/api-error", e.ContextDetails["api_details"]["endpoint"]);
        Assert.Equal("422", e.ContextDetails["api_details"]["status_code"]);
        Assert.Equal("321", e.ContextDetails["api_details"]["response_time_ms"]);
        Assert.Equal("1.6.1", e.ContextDetails["app"]["app_version"]);
        Assert.Equal("true", e.ContextDetails["app"]["in_foreground"]);
        Assert.Equal("3", e.ContextDetails["nested"]["limits.max"]);
        Assert.False(e.ContextDetails.ContainsKey("empty"));
        Assert.False(e.ContextDetails.ContainsKey("not_an_object"));
    }

    [Fact]
    public void Nesting_below_the_depth_and_arrays_stay_one_json_text()
    {
        var e = Parse("""{"deep":{"a":{"b":{"c":{"d":{"e":1}}}},"list":[{"x":1}]}}""");

        Assert.Equal("""{"e":1}""", e.ContextDetails["deep"]["a.b.c.d"]);
        Assert.Equal("""[{"x":1}]""", e.ContextDetails["deep"]["list"]);
    }

    [Fact]
    public void A_long_parent_key_is_not_repeated_into_its_children()
    {
        var parent = new string('k', 200);
        var e = Parse("{\"big\":{\"" + parent + "\":{\"a\":1,\"b\":2}}}");

        Assert.Equal("""{"a":1,"b":2}""", e.ContextDetails["big"][parent]);
    }

    [Fact]
    public void Only_so_many_nested_members_are_opened_per_event()
    {
        var children = string.Join(",", Enumerable.Range(0, 1001).Select(i => $"\"m{i}\":{i}"));
        var e = Parse("{\"wide\":{\"too_many\":{" + children + "},\"few\":{\"a\":1}}}");

        Assert.False(e.ContextDetails["wide"].ContainsKey("too_many.m0"));
        Assert.StartsWith("""{"m0":0""", e.ContextDetails["wide"]["too_many"]);
        Assert.Equal("1", e.ContextDetails["wide"]["few.a"]);
    }

    [Fact]
    public void An_event_with_no_contexts_keeps_none()
    {
        var e = SentryParser.ParseStore("""{"message":"m"}""").Event!;

        Assert.Empty(e.ContextDetails);
    }

    [Fact]
    public void Contexts_are_scrubbed_like_extra()
    {
        var e = Parse("""
        {
          "api_details": { "password": "hunter2", "note": "mail wally@acme.io" },
          "auth_token": { "value": "abc", "kind": "bearer" }
        }
        """);

        var scrubbed = EventScrubber.Scrub(e, Salt);

        Assert.Equal("[redacted]", scrubbed.ContextDetails["api_details"]["password"]);
        Assert.DoesNotContain("wally@acme.io", scrubbed.ContextDetails["api_details"]["note"]);
        Assert.All(scrubbed.ContextDetails["auth_token"].Values, value => Assert.Equal("[redacted]", value));
    }

    // The shapes SDKs nest: sentry-javascript's HttpClient integration sets a response context with headers
    // and cookies, and a span's data names the client address with a dot in its own key.
    [Fact]
    public void Nested_credentials_and_addresses_are_redacted_wherever_they_sit()
    {
        var e = Parse("""
        {
          "response": {
            "status_code": 500,
            "headers": { "Authorization": "Bearer abc.def", "x-api-key": "k1", "content-type": "text/html" },
            "cookies": { "session": "s3cr3tvalue" }
          },
          "trace": { "data": { "client.address": "203.0.113.9", "http.route": "/pay" } },
          "network": { "x-forwarded-for": "203.0.113.9", "ip": "203.0.113.9" }
        }
        """);

        var scrubbed = EventScrubber.Scrub(e, Salt).ContextDetails;

        Assert.Equal("[redacted]", scrubbed["response"]["headers.Authorization"]);
        Assert.Equal("[redacted]", scrubbed["response"]["headers.x-api-key"]);
        Assert.Equal("[redacted]", scrubbed["response"]["cookies.session"]);
        Assert.Equal("[redacted]", scrubbed["trace"]["data.client.address"]);
        Assert.Equal("[redacted]", scrubbed["network"]["x-forwarded-for"]);
        Assert.Equal("[redacted]", scrubbed["network"]["ip"]);
        Assert.Equal("text/html", scrubbed["response"]["headers.content-type"]);
        Assert.Equal("500", scrubbed["response"]["status_code"]);
        Assert.Equal("/pay", scrubbed["trace"]["data.http.route"]);
    }

    [Fact]
    public void The_device_host_name_is_not_stored()
    {
        var e = Parse("""{"device":{"name":"Williams-MacBook","model":"Mac14,2"}}""");

        var scrubbed = EventScrubber.Scrub(e, Salt);

        Assert.False(scrubbed.ContextDetails["device"].ContainsKey("name"));
        Assert.Equal("Mac14,2", scrubbed.ContextDetails["device"]["model"]);
    }

    [Fact]
    public void A_key_of_many_dots_is_checked_without_joining_every_tail()
    {
        // No single step is sensitive, so only the joined tail finds it, and every tail would be quadratic.
        var key = string.Join(".", Enumerable.Repeat("a", 200_000)) + ".client.address";
        var e = new Event { ContextDetails = new Dictionary<string, IReadOnlyDictionary<string, string>> { ["x"] = new Dictionary<string, string> { [key] = "v" } } };

        var clock = System.Diagnostics.Stopwatch.StartNew();
        var scrubbed = EventScrubber.Scrub(e, Salt);
        clock.Stop();

        Assert.Equal("[redacted]", scrubbed.ContextDetails["x"][key]);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), $"scrubbing took {clock.Elapsed}");
    }

    [Fact]
    public void Contexts_survive_the_stored_form()
    {
        var e = Parse("""{"api_details":{"response_time_ms":321,"endpoint":"a\u0000b"}}""");

        var stored = EventJson.ToEvent(EventJson.ToJson(e))!;

        Assert.Equal("321", stored.ContextDetails["api_details"]["response_time_ms"]);
        Assert.Equal("a�b", stored.ContextDetails["api_details"]["endpoint"]);
    }
}
