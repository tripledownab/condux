using System.Text.Json;

namespace Condux.Core.Sessions;

/// <summary>
/// The wire form of one envelope's <see cref="SessionTally"/> values on the events topic: a JSON array,
/// under the <c>kind</c> header <see cref="Kind"/>. An array on purpose: a consumer that predates sessions
/// reads every message as an event, and an array cannot be read as one, so during a deploy it skips the
/// message with an error rather than filing it as an empty issue.
/// </summary>
public static class SessionJson
{
    /// <summary>The <c>kind</c> header's value on a message of session tallies.</summary>
    public const string Kind = "sessions";

    public static string ToJson(IReadOnlyList<SessionTally> tallies) => JsonSerializer.Serialize(tallies);

    /// <summary>The tallies in <paramref name="json"/>, or none when it is not an array of them.</summary>
    public static IReadOnlyList<SessionTally> ToTallies(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<List<SessionTally>>(json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }
}
