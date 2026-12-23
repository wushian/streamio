using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace StreamioSetup.Core;

public sealed record WindowsUser(
    [property: JsonPropertyName("sub")] string Subject,
    [property: JsonPropertyName("sid")] string Sid);

/// <summary>The WINDOWS_USERS setting.</summary>
public static class WindowsUsers
{
    private static readonly JsonSerializerOptions Options = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static IReadOnlyList<WindowsUser> Parse(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.EnumerateArray().Select(ParseRow).ToList();
        }
        // Reject anything that a round trip would silently drop or rewrite. The parser's message could show the text.
        catch (Exception error) when (error is JsonException or InvalidOperationException or KeyNotFoundException)
        {
            throw new SetupException("WINDOWS_USERS must be a JSON array of objects with only sub and sid text fields.");
        }
    }

    private static WindowsUser ParseRow(JsonElement row)
    {
        if (row.EnumerateObject().Count() != 2) throw new JsonException();
        return new WindowsUser(
            row.GetProperty("sub").GetString() ?? throw new JsonException(),
            row.GetProperty("sid").GetString() ?? throw new JsonException());
    }

    public static string Format(IEnumerable<WindowsUser> users) => JsonSerializer.Serialize(users.ToArray(), Options);
}

public static class Secrets
{
    /// <summary>Always the same text, so neither the length nor an empty value shows.</summary>
    public const string Mask = "********";

    public static string Generate() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
}
