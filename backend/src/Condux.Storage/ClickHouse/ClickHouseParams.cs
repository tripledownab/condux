namespace Condux.Storage.ClickHouse;

/// <summary>
/// Writing a value into a bound query parameter (<c>param_name=</c> on the HTTP interface). ClickHouse reads a
/// String parameter in its escaped format, so a backslash starts an escape: a value ending in one is refused
/// as a bad escape sequence (HTTP 400, which a reader then throws on) and <c>a\t</c> arrives as a tab.
/// Measured on 24.8.14.39. A String parameter whose value can hold a backslash goes through
/// <see cref="ToStringParam"/>, which doubles it so the value arrives as written; the URL escaping comes after.
/// A project id is digits only and is passed as it is.
/// </summary>
internal static class ClickHouseParams
{
    /// <summary>The query-string text for a String parameter: <paramref name="value"/> with each backslash
    /// doubled, then URL-escaped.</summary>
    public static string ToStringParam(string value) => Uri.EscapeDataString(value.Replace("\\", "\\\\"));
}
