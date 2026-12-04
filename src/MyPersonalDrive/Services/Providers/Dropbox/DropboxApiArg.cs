using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace MyPersonalDrive.Services.Providers.Dropbox;

/// <summary>
/// The two formatting rules Dropbox puts on what the app sends (docs/PLAN-CLOUD-PROVIDERS.md §9.2).
/// </summary>
public static class DropboxApiArg
{
    /// <summary>
    /// The value of a <c>Dropbox-API-Arg</c> header: the argument as JSON on one line, with 0x7F and every
    /// character above 0x7E written as <c>\uXXXX</c>. Dropbox requires exactly that, so a file named
    /// <c>Café.txt</c> sent raw breaks the request. A character outside the Basic Multilingual Plane is two
    /// UTF-16 units, each escaped on its own, which is valid JSON for a surrogate pair.
    /// </summary>
    /// <remarks>
    /// Serialized through the source-generated <paramref name="typeInfo"/> (Native AOT has no reflection
    /// fallback). The app's JSON context writes indented output, which has no place in a header, so the
    /// result is rewritten compact first.
    /// </remarks>
    public static string ToHeaderValue<T>(T value, JsonTypeInfo<T> typeInfo)
    {
        var element = JsonSerializer.SerializeToElement(value, typeInfo);
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            element.WriteTo(writer);
        }

        return EscapeForHeader(Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length));
    }

    /// <summary>Escapes 0x7F and everything above 0x7E as <c>\uXXXX</c>. Anything below, including the backslashes JSON already wrote, is left alone.</summary>
    internal static string EscapeForHeader(string json)
    {
        var escaped = new StringBuilder(json.Length);
        foreach (var c in json)
        {
            if (c > '~')
            {
                escaped.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
            }
            else
            {
                escaped.Append(c);
            }
        }

        return escaped.ToString();
    }

    /// <summary>
    /// A time in the one format Dropbox accepts for <c>client_modified</c>: UTC, whole seconds, a literal
    /// <c>Z</c>, such as <c>2015-05-12T15:50:38Z</c>.
    /// </summary>
    public static string FormatTimestamp(DateTimeOffset time)
        => time.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
}
