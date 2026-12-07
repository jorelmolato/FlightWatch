using System.Text.Json;

namespace FlightWatch;

public sealed class Configuration
{
    public required string Origin { get; init; }
    public required string[] Destinations { get; init; }
    public required string[] PriorityDestinations { get; init; }
    public Dictionary<string, string> DestinationCountries { get; init; } = new()
    {
        ["NRT"] = "Japan", ["HND"] = "Japan", ["KIX"] = "Japan",
        ["TPE"] = "Taiwan", ["PVG"] = "China", ["SHA"] = "China"
    };
    public required int MaximumPhp { get; init; }
    public required int MonthsAhead { get; init; }
    public required int MinimumStayDays { get; init; }
    public required int MaximumStayDays { get; init; }
    public required int MaxStops { get; init; }
    public required int DailySearchLimit { get; init; }
    public required int MonthlySearchLimit { get; init; }
    public bool DevelopmentMode { get; init; }
    public int PriceDropPhp { get; init; } = -1;
    public int ResendAfterDays { get; init; }
    public string Database { get; init; } = "";
    public string SmtpHost { get; init; } = "";
    public int SmtpPort { get; init; }
    public string SmtpSecurity { get; init; } = "";
    public string? SmtpUsername { get; init; }
    public string? SmtpPassword { get; init; }
    public string? EmailFrom { get; init; }
    public string? EmailTo { get; init; }
    public string? TravelpayoutsToken { get; init; }
    public string? SerpapiKey { get; init; }
    public string? SmtpUsernameEnv { get; init; }
    public string? SmtpPasswordEnv { get; init; }
    public string? EmailFromEnv { get; init; }
    public string? EmailToEnv { get; init; }
    public string? TravelpayoutsTokenEnv { get; init; }
    public string? SerpapiKeyEnv { get; init; }

    public static string ResolvePath(string? requestedPath, string workingDirectory, string applicationDirectory)
    {
        if (requestedPath is not null) return Path.GetFullPath(requestedPath, workingDirectory);

        string localPath = Path.GetFullPath("config.json", workingDirectory);
        if (File.Exists(localPath)) return localPath;

        foreach (string start in new[] { workingDirectory, applicationDirectory })
        {
            for (var directory = new DirectoryInfo(start); directory is not null; directory = directory.Parent)
            {
                if (!File.Exists(Path.Combine(directory.FullName, "FlightWatch.sln"))) continue;
                string solutionConfig = Path.Combine(directory.FullName, "config.json");
                if (File.Exists(solutionConfig)) return solutionConfig;
                break;
            }
        }
        throw new FileNotFoundException(
            "Could not find config.json in the working directory or FlightWatch solution folder. " +
            "Create it from config.example.json or specify its path with --config.");
    }

    public static Configuration Load(string path, bool searchOnly = false)
    {
        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
        var config = JsonSerializer.Deserialize<Configuration>(File.ReadAllText(path), options)
            ?? throw new InvalidDataException("Configuration must be a JSON object.");
        config.Validate(searchOnly);
        return config;
    }

    private void Validate(bool searchOnly)
    {
        static bool Airport(string? value) =>
            value is { Length: 3 } && value.All(c => c is >= 'A' and <= 'Z');

        if (!Airport(Origin) || Destinations is not { Length: > 0 } ||
            PriorityDestinations is null || DestinationCountries is null ||
            DestinationCountries.Any(x => !Airport(x.Key) || string.IsNullOrWhiteSpace(x.Value)) ||
            Destinations.Any(x => !Airport(x)) ||
            PriorityDestinations.Any(x => !Airport(x) || !Destinations.Contains(x)))
            throw new InvalidDataException("Origin and destinations must be valid uppercase airport codes.");
        if (MaximumPhp <= 0 || MonthsAhead <= 0 || DailySearchLimit is <= 0 or > 7 ||
            MonthlySearchLimit is <= 0 or > 200 ||
            MinimumStayDays < 0 || MaximumStayDays < MinimumStayDays ||
            MaxStops < 0 || (!searchOnly && (ResendAfterDays <= 0 || PriceDropPhp < 0)))
            throw new InvalidDataException("Invalid search limits, stay, price or quota settings.");
        if (!searchOnly && (string.IsNullOrWhiteSpace(Database) || string.IsNullOrWhiteSpace(SmtpHost) ||
            SmtpPort is < 1 or > 65535 || SmtpSecurity is not ("starttls" or "ssl")))
            throw new InvalidDataException("Invalid database or SMTP settings.");
    }
}

public static class Secrets
{
    public static (string DiscoveryToken, string? SearchKey) ForSearch(Configuration config) => (
        Resolve(config.TravelpayoutsToken, config.TravelpayoutsTokenEnv, "travelpayouts_token", required: true)!,
        Resolve(config.SerpapiKey, config.SerpapiKeyEnv, "serpapi_key", required: false));

    public static Credentials FromConfiguration(Configuration config) => new(
        Resolve(config.TravelpayoutsToken, config.TravelpayoutsTokenEnv, "travelpayouts_token", required: true)!,
        Resolve(config.SerpapiKey, config.SerpapiKeyEnv, "serpapi_key", required: false),
        Resolve(config.SmtpUsername, config.SmtpUsernameEnv, "smtp_username", required: true)!,
        Resolve(config.SmtpPassword, config.SmtpPasswordEnv, "smtp_password", required: true)!,
        Resolve(config.EmailFrom, config.EmailFromEnv, "email_from", required: true)!,
        Resolve(config.EmailTo, config.EmailToEnv, "email_to", required: true)!);

    public static string Redact(string message, Credentials? credentials)
    {
        if (credentials is null) return message;
        var values = new[] { credentials.DiscoveryToken, credentials.SearchKey, credentials.SmtpUsername,
            credentials.SmtpPassword, credentials.Sender, credentials.Recipient };
        foreach (var value in values.Where(value => !string.IsNullOrEmpty(value))
                     .OrderByDescending(value => value!.Length))
            message = message.Replace(value!, "[redacted]", StringComparison.Ordinal);
        return message;
    }

    private static string? Resolve(string? value, string? name, string setting, bool required)
    {
        if (!string.IsNullOrWhiteSpace(value)) return value;
        if (!string.IsNullOrWhiteSpace(name))
            return required ? Require(name, $"{setting}_env") : Optional(name, $"{setting}_env");
        if (required) throw new InvalidDataException($"Required setting {setting} is missing.");
        return null;
    }

    public static string? Optional(string name, string setting)
    {
        if (name.Contains('\0') || name.Contains('='))
            throw new InvalidDataException($"Invalid environment variable name in {setting}. Set this field to a variable name, not a credential.");
        try
        {
            return Environment.GetEnvironmentVariable(name);
        }
        catch (ArgumentException)
        {
            throw new InvalidDataException($"Invalid environment variable name in {setting}. Set this field to a variable name, not a credential.");
        }
    }

    public static string Require(string name, string setting)
    {
        var value = Optional(name, setting);
        return string.IsNullOrWhiteSpace(value)
            ? throw new InvalidDataException($"Required environment variable for {setting} is not set. Set this field to a variable name, not a credential.")
            : value;
    }
}
