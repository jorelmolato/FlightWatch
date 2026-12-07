using System.Text.Json;

namespace FlightWatch;

public sealed class Configuration
{
    public required string Origin { get; init; }
    public required string[] Destinations { get; init; }
    public required string[] PriorityDestinations { get; init; }
    public required int MaximumPhp { get; init; }
    public required int MonthsAhead { get; init; }
    public required int MinimumStayDays { get; init; }
    public required int MaximumStayDays { get; init; }
    public required int MaxStops { get; init; }
    public required int DailySearchLimit { get; init; }
    public required int MonthlySearchLimit { get; init; }
    public required int PriceDropPhp { get; init; }
    public required int ResendAfterDays { get; init; }
    public required string Database { get; init; }
    public required string SmtpHost { get; init; }
    public required int SmtpPort { get; init; }
    public required string SmtpSecurity { get; init; }
    public required string SmtpUsernameEnv { get; init; }
    public required string SmtpPasswordEnv { get; init; }
    public required string EmailFromEnv { get; init; }
    public required string EmailToEnv { get; init; }
    public required string TravelpayoutsTokenEnv { get; init; }
    public required string SerpapiKeyEnv { get; init; }

    public static Configuration Load(string path)
    {
        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
        var config = JsonSerializer.Deserialize<Configuration>(File.ReadAllText(path), options)
            ?? throw new InvalidDataException("Configuration must be a JSON object.");
        config.Validate();
        return config;
    }

    private void Validate()
    {
        static bool Airport(string? value) =>
            value is { Length: 3 } && value.All(c => c is >= 'A' and <= 'Z');

        if (!Airport(Origin) || Destinations is not { Length: > 0 } ||
            PriorityDestinations is null || Destinations.Any(x => !Airport(x)) ||
            PriorityDestinations.Any(x => !Airport(x) || !Destinations.Contains(x)))
            throw new InvalidDataException("Origin and destinations must be valid uppercase airport codes.");
        if (MaximumPhp <= 0 || MonthsAhead <= 0 || DailySearchLimit is <= 0 or > 7 ||
            MonthlySearchLimit is <= 0 or > 200 || ResendAfterDays <= 0 ||
            MinimumStayDays < 0 || MaximumStayDays < MinimumStayDays ||
            MaxStops < 0 || PriceDropPhp < 0)
            throw new InvalidDataException("Invalid search limits, stay, price or quota settings.");
        if (string.IsNullOrWhiteSpace(Database) || string.IsNullOrWhiteSpace(SmtpHost) ||
            SmtpPort is < 1 or > 65535 || SmtpSecurity is not ("starttls" or "ssl") ||
            new[] { SmtpUsernameEnv, SmtpPasswordEnv, EmailFromEnv, EmailToEnv,
                TravelpayoutsTokenEnv, SerpapiKeyEnv }.Any(string.IsNullOrWhiteSpace))
            throw new InvalidDataException("Invalid database, SMTP, or environment variable settings.");
    }
}

public static class Secrets
{
    public static string Require(string name) =>
        string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(name))
            ? throw new InvalidDataException($"Required environment variable {name} is not set.")
            : Environment.GetEnvironmentVariable(name)!;
}
