using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace FlightWatch;

public sealed class SerpApiFailureLog(Action<string, string> save)
{
    public static SerpApiFailureLog InDirectory(string directory) =>
        new((name, content) => RequestLog.SaveFile(directory, name, content));

    public void Write(IReadOnlyDictionary<string, string> query, string status, JsonNode? response, string? note = null)
    {
        var secrets = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (key, value) in query)
            if (Sensitive(key) && !string.IsNullOrEmpty(value)) secrets.Add(value);
        CollectSecrets(response, secrets);

        var sanitizedQuery = new JsonObject();
        foreach (var (key, value) in query)
            sanitizedQuery[key] = Sensitive(key) ? "[redacted]" : SanitizeText(value, secrets);
        var result = new JsonObject
        {
            ["timestamp_utc"] = DateTimeOffset.UtcNow.ToString("O"),
            ["endpoint"] = "https://serpapi.com/search",
            ["status"] = status,
            ["request_parameters"] = sanitizedQuery,
            ["response"] = Sanitize(response, secrets),
            ["response_note"] = note
        };
        string timestamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd_HHmmss_fffffff",
            System.Globalization.CultureInfo.InvariantCulture);
        save($"serpapi_failure_{timestamp}.log", result.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }

    private static bool Sensitive(string name) =>
        name.Contains("token", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("secret", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("password", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("authorization", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("cookie", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("key", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith("_key", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("apikey", StringComparison.OrdinalIgnoreCase);

    private static void CollectSecrets(JsonNode? node, HashSet<string> secrets, bool sensitive = false)
    {
        if (node is JsonObject obj)
        {
            foreach (var (key, value) in obj) CollectSecrets(value, secrets, sensitive || Sensitive(key));
        }
        else if (node is JsonArray array)
        {
            foreach (var value in array) CollectSecrets(value, secrets, sensitive);
        }
        else if (sensitive && node is JsonValue value && value.TryGetValue<string>(out var text) &&
                 !string.IsNullOrEmpty(text))
            secrets.Add(text);
    }

    private static JsonNode? Sanitize(JsonNode? node, HashSet<string> secrets)
    {
        if (node is JsonObject obj)
        {
            var result = new JsonObject();
            foreach (var (key, value) in obj)
                result[SanitizeText(key, secrets)] = Sensitive(key) ? JsonValue.Create("[redacted]") : Sanitize(value, secrets);
            return result;
        }
        if (node is JsonArray array)
        {
            var result = new JsonArray();
            foreach (var value in array) result.Add(Sanitize(value, secrets));
            return result;
        }
        if (node is JsonValue scalar && scalar.TryGetValue<string>(out var text))
            return JsonValue.Create(SanitizeText(text, secrets));
        return node?.DeepClone();
    }

    private static string SanitizeText(string text, HashSet<string> secrets)
    {
        foreach (string secret in secrets.OrderByDescending(value => value.Length))
        {
            text = text.Replace(secret, "[redacted]", StringComparison.Ordinal);
            text = text.Replace(Uri.EscapeDataString(secret), "[redacted]", StringComparison.OrdinalIgnoreCase);
        }
        text = Regex.Replace(text, @"https?://[^\s<>""']+", "[url omitted]", RegexOptions.IgnoreCase);
        return Regex.Replace(text,
            @"(?i)\b(?:[\w-]*(?:token|secret|password|authorization|cookie)|api[_-]?key)\s*[:=]\s*[""']?[^\s,;""']+",
            "[sensitive value omitted]");
    }
}
