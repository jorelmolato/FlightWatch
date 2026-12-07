using System.Net;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FlightWatch;
using Microsoft.Data.Sqlite;

namespace FlightWatch.Tests;

public sealed class FlightWatchTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 7, 9, 0, 0, TimeSpan.FromHours(8));
    private static readonly Credentials Credentials = new("test-token", "test-key", "user", "password",
        "from@example.test", "to@example.test");
    private static readonly SerpApiFailureLog NoFailureLog = new((_, _) => { });

    private static Configuration Config(int daily = 7, bool directCredentials = false, bool developmentMode = false) => new()
    {
        Origin = "MNL", Destinations = ["NRT"], PriorityDestinations = ["NRT"],
        MaximumPhp = 15000, MonthsAhead = 6, MinimumStayDays = 3, MaximumStayDays = 14,
        MaxStops = 1, DailySearchLimit = daily, MonthlySearchLimit = 200, DevelopmentMode = developmentMode, PriceDropPhp = 500,
        ResendAfterDays = 7, Database = ":memory:", SmtpHost = "smtp.example.test", SmtpPort = 587,
        SmtpSecurity = "starttls", SmtpUsernameEnv = "USER", SmtpPasswordEnv = "PASSWORD",
        EmailFromEnv = "FROM", EmailToEnv = "TO", TravelpayoutsTokenEnv = "TOKEN", SerpapiKeyEnv = "KEY",
        SmtpUsername = directCredentials ? "user" : null,
        SmtpPassword = directCredentials ? "password" : null,
        EmailFrom = directCredentials ? "from@example.test" : null,
        EmailTo = directCredentials ? "to@example.test" : null,
        TravelpayoutsToken = directCredentials ? "test-token" : null,
        SerpapiKey = directCredentials ? "test-key" : null
    };

    private static JsonObject Cached() => JsonNode.Parse("""
        {"origin_airport":"MNL","destination_airport":"NRT","price":14000,"currency":"PHP",
         "departure_at":"2027-01-05T23:00:00+08:00","return_at":"2027-01-09T08:00:00+09:00",
         "transfers":0,"return_transfers":1,"link":"/search/example"}
        """)!.AsObject();

    private static JsonObject Outbound() => JsonNode.Parse("""
        {"departure_token":"depart-token","flights":[{"flight_number":"AB 1","travel_class":"Economy",
         "departure_airport":{"id":"MNL","time":"2027-01-05 23:00"},
         "arrival_airport":{"id":"NRT","time":"2027-01-06 04:00"}}]}
        """)!.AsObject();

    private static JsonObject Inbound() => JsonNode.Parse("""
        {"type":"Round trip","booking_token":"book-token","price":14500,"flights":[
         {"flight_number":"AB 2","travel_class":"Economy",
          "departure_airport":{"id":"NRT","time":"2027-01-09 08:00"},
          "arrival_airport":{"id":"MNL","time":"2027-01-09 12:00"}}]}
        """)!.AsObject();

    private static Candidate Candidate() =>
        Flights.ParseCandidate(Cached(), Config(), DateOnly.FromDateTime(Now.DateTime), Now)!;

    [Fact]
    public void MissingOrInvalidEnvironmentVariableDoesNotExposeConfiguredValue()
    {
        string missing = $"FAKE_SECRET_{Guid.NewGuid():N}";
        var error = Assert.Throws<InvalidDataException>(() => Secrets.Require(missing, "travelpayouts_token_env"));
        Assert.Contains("travelpayouts_token_env", error.Message);
        Assert.DoesNotContain(missing, error.Message);

        string invalid = $"FAKE_SECRET_{Guid.NewGuid():N}\0";
        var invalidError = Assert.Throws<InvalidDataException>(() => Secrets.Optional(invalid, "serpapi_key_env"));
        Assert.Contains("serpapi_key_env", invalidError.Message);
        Assert.DoesNotContain(invalid, invalidError.Message);
        Assert.DoesNotContain(invalid.TrimEnd('\0'), invalidError.Message);
    }

    [Fact]
    public void ReadsCredentialsFromConfigAndRedactsErrors()
    {
        string path = Path.Combine(Path.GetTempPath(), $"flightwatch-config-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(path, JsonSerializer.Serialize(Config(directCredentials: true),
                new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower }));
            var credentials = Secrets.FromConfiguration(Configuration.Load(path));
            Assert.Equal(Credentials, credentials);
            string message = Secrets.Redact("test-token test-key password from@example.test", credentials);
            Assert.DoesNotContain("test-token", message);
            Assert.DoesNotContain("test-key", message);
            Assert.DoesNotContain("password", message);
            Assert.DoesNotContain("from@example.test", message);
            Assert.Contains("[redacted]", message);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task FindsSolutionConfigWhenStartedFromProjectDirectory()
    {
        string root = Path.Combine(Path.GetTempPath(), $"flightwatch-solution-{Guid.NewGuid():N}");
        string src = Path.Combine(root, "src");
        string project = Path.Combine(src, "FlightWatch");
        string unrelated = root + "-unrelated";
        string solution = Path.Combine(root, "FlightWatch.sln");
        string configPath = Path.Combine(root, "config.json");
        string localConfig = Path.Combine(project, "config.json");
        Directory.CreateDirectory(project);
        Directory.CreateDirectory(unrelated);
        try
        {
            File.WriteAllText(solution, "");
            var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
            var config = JsonSerializer.SerializeToNode(Config(), options)!.AsObject();
            foreach (string field in new[] { "travelpayouts_token", "serpapi_key", "smtp_username",
                         "smtp_password", "email_from", "email_to" })
                config[$"{field}_env"] = null;
            File.WriteAllText(configPath, config.ToJsonString());

            Assert.Equal(configPath, Configuration.ResolvePath(null, project, project));
            Assert.Equal(configPath, Configuration.ResolvePath(null, unrelated, project));
            Assert.Equal(Path.Combine(project, "missing.json"),
                Configuration.ResolvePath("missing.json", project, project));
            File.WriteAllText(localConfig, "{}");
            Assert.Equal(localConfig, Configuration.ResolvePath(null, project, project));
            File.Delete(localConfig);

            var start = new ProcessStartInfo("dotnet")
            {
                WorkingDirectory = project,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            start.ArgumentList.Add(typeof(Configuration).Assembly.Location);
            using var process = Process.Start(start)!;
            Task<string> stdout = process.StandardOutput.ReadToEndAsync();
            Task<string> stderr = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            Assert.Equal(1, process.ExitCode);
            Assert.Contains("Required setting travelpayouts_token is missing", await stderr);
            Assert.DoesNotContain("Could not find", await stdout);
            File.Delete(configPath);
            var error = Assert.Throws<FileNotFoundException>(() =>
                Configuration.ResolvePath(null, project, project));
            Assert.Contains("--config", error.Message);
        }
        finally
        {
            File.Delete(localConfig);
            File.Delete(configPath);
            File.Delete(solution);
            Directory.Delete(project);
            Directory.Delete(src);
            Directory.Delete(root);
            Directory.Delete(unrelated);
        }
    }

    [Fact]
    public void UsesLegacyEnvironmentSettingsWhenDirectValuesAreAbsent()
    {
        string name = $"FLIGHTWATCH_TEST_{Guid.NewGuid():N}";
        Environment.SetEnvironmentVariable(name, "legacy-value");
        try
        {
            var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
            var json = JsonSerializer.SerializeToNode(Config(), options)!.AsObject();
            foreach (string field in new[] { "travelpayouts_token", "serpapi_key", "smtp_username",
                         "smtp_password", "email_from", "email_to" })
                json[$"{field}_env"] = name;
            var config = json.Deserialize<Configuration>(options)!;
            Assert.Equal(new Credentials("legacy-value", "legacy-value", "legacy-value", "legacy-value",
                "legacy-value", "legacy-value"), Secrets.FromConfiguration(config));

            json["serpapi_key_env"] = null;
            Assert.Null(Secrets.FromConfiguration(json.Deserialize<Configuration>(options)!).SearchKey);

            json["travelpayouts_token_env"] = null;
            var error = Assert.Throws<InvalidDataException>(
                () => Secrets.FromConfiguration(json.Deserialize<Configuration>(options)!));
            Assert.Contains("travelpayouts_token", error.Message);
            Assert.DoesNotContain("legacy-value", error.Message);
        }
        finally { Environment.SetEnvironmentVariable(name, null); }
    }

    [Fact]
    public void DestinationArrivalDateAndStayBoundariesAreEnforced()
    {
        var candidate = Candidate();
        Assert.NotNull(Flights.ValidateRoundTrip(candidate, Outbound(), Inbound(), JsonValue.Create(15000), Config(), Now));
        var shortCandidate = candidate with { Returning = new DateOnly(2027, 1, 8) };
        var shortReturn = Inbound();
        shortReturn["flights"]![0]!["departure_airport"]!["time"] = "2027-01-08 08:00";
        Assert.Null(Flights.ValidateRoundTrip(shortCandidate, Outbound(), shortReturn, JsonValue.Create(14000), Config(), Now));
        var lastDay = candidate with { Returning = new DateOnly(2027, 1, 20) };
        var lastDayReturn = Inbound();
        lastDayReturn["flights"]![0]!["departure_airport"]!["time"] = "2027-01-20 08:00";
        Assert.NotNull(Flights.ValidateRoundTrip(lastDay, Outbound(), lastDayReturn, JsonValue.Create(14000), Config(), Now));
        var tooLong = lastDay with { Returning = new DateOnly(2027, 1, 21) };
        lastDayReturn["flights"]![0]!["departure_airport"]!["time"] = "2027-01-21 08:00";
        Assert.Null(Flights.ValidateRoundTrip(tooLong, Outbound(), lastDayReturn, JsonValue.Create(14000), Config(), Now));
    }

    [Fact]
    public void OnlyCompleteRoundTripMatchingFiltersIsAccepted()
    {
        var inbound = Inbound();
        inbound.Remove("type");
        Assert.Null(Flights.ValidateRoundTrip(Candidate(), Outbound(), inbound, JsonValue.Create(14000), Config(), Now));
        inbound = Inbound();
        Assert.Null(Flights.ValidateRoundTrip(Candidate(), Outbound(), inbound, JsonValue.Create(15001), Config(), Now));
        inbound["flights"]![0]!["departure_airport"]!["id"] = "HND";
        Assert.Null(Flights.ValidateRoundTrip(Candidate(), Outbound(), inbound, JsonValue.Create(14000), Config(), Now));
        var twoStops = Outbound();
        var segment = twoStops["flights"]![0]!.DeepClone();
        twoStops["flights"]!.AsArray().Add(segment);
        twoStops["flights"]!.AsArray().Add(segment.DeepClone());
        Assert.Null(Flights.ValidateRoundTrip(Candidate(), twoStops, Inbound(), JsonValue.Create(14000), Config(), Now));
    }

    [Fact]
    public void DiscoveryRejectsForeignCurrencyAndKnownExcessStops()
    {
        var data = Cached();
        data["currency"] = "USD";
        Assert.Throws<InvalidDataException>(() => Flights.ParseCandidate(data, Config(), DateOnly.FromDateTime(Now.DateTime), Now));
        data["currency"] = "PHP";
        data["return_transfers"] = 2;
        Assert.Null(Flights.ParseCandidate(data, Config(), DateOnly.FromDateTime(Now.DateTime), Now));
        data["return_transfers"] = null;
        data["link"] = "";
        Assert.Null(Flights.ParseCandidate(data, Config(), DateOnly.FromDateTime(Now.DateTime), Now)!.ReturnStops);
    }

    [Fact]
    public void QuotaPersistsAndIncludesRollingWindow()
    {
        string path = Path.Combine(Path.GetTempPath(), $"flightwatch-{Guid.NewGuid():N}.sqlite3");
        try
        {
            using (var state = new State(path))
                for (int i = 0; i < 7; i++) Assert.True(state.ReserveSearch(new DateOnly(2026, 12, 7), 7, 200));
            using (var state = new State(path))
            {
                Assert.False(state.ReserveSearch(new DateOnly(2026, 12, 7), 7, 200));
                Assert.True(state.ReserveSearch(new DateOnly(2026, 12, 8), 7, 200));
            }
            using var rolling = new State(":memory:");
            for (int i = 2; i <= 5; i++) Assert.True(rolling.ReserveSearch(new DateOnly(2026, 12, i), 7, 4));
            Assert.False(rolling.ReserveSearch(new DateOnly(2027, 1, 1), 7, 4));
            Assert.True(rolling.ReserveSearch(new DateOnly(2027, 1, 6), 7, 4));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void DevelopmentReservationsBypassLimitsButRemainCounted()
    {
        using var state = new State(":memory:");
        var date = new DateOnly(2026, 12, 31);
        for (int i = 0; i < 205; i++)
            Assert.True(state.ReserveSearch(date, 7, 200, bypassQuota: true));

        Assert.False(state.ReserveSearch(date, 7, 200));
        Assert.False(state.ReserveSearch(date.AddDays(1), 7, 200));
        Assert.True(state.ReserveSearch(date.AddDays(31), 7, 200));
    }

    [Fact]
    public void DevelopmentModeDefaultsOffAndLoadsFromJson()
    {
        string path = Path.Combine(Path.GetTempPath(), $"flightwatch-dev-{Guid.NewGuid():N}.json");
        try
        {
            var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
            var json = JsonSerializer.SerializeToNode(Config(), options)!.AsObject();
            json.Remove("development_mode");
            File.WriteAllText(path, json.ToJsonString());
            Assert.False(Configuration.Load(path).DevelopmentMode);
            json["development_mode"] = true;
            File.WriteAllText(path, json.ToJsonString());
            Assert.True(Configuration.Load(path).DevelopmentMode);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void DeduplicationRequiresPriceDropOrElapsedInterval()
    {
        using var state = new State(":memory:");
        state.MarkSent([("key", 14500m)], Now);
        Assert.False(state.ShouldAlert("key", 14400m, Now, Config()));
        Assert.True(state.ShouldAlert("key", 14000m, Now, Config()));
        Assert.True(state.ShouldAlert("key", 14500m, Now.AddDays(7), Config()));
    }

    [Fact]
    public void ReadsPythonStateDataWithoutResettingQuotaOrAlerts()
    {
        string path = Path.Combine(Path.GetTempPath(), $"flightwatch-{Guid.NewGuid():N}.sqlite3");
        try
        {
            using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
                   { DataSource = path, Pooling = false }.ToString()))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = """
                    CREATE TABLE searches(day TEXT NOT NULL);
                    CREATE TABLE checks(key TEXT PRIMARY KEY, checked_at TEXT NOT NULL);
                    CREATE TABLE alerts(key TEXT PRIMARY KEY, price TEXT NOT NULL, sent_at TEXT NOT NULL);
                    INSERT INTO searches VALUES ('2026-12-07');
                    INSERT INTO checks VALUES ('NRT:2027-01-05:2027-01-09', '2026-12-07T09:00:00+08:00');
                    INSERT INTO alerts VALUES ('cached:NRT:2027-01-05:2027-01-09', '14000', '2026-12-07T09:00:00+08:00');
                    """;
                command.ExecuteNonQuery();
            }
            using var state = new State(path);
            Assert.False(state.ReserveSearch(new DateOnly(2026, 12, 7), 1, 200));
            Assert.Equal("2026-12-07T09:00:00+08:00", state.CheckedAt(Candidate().Key));
            Assert.False(state.ShouldAlert($"cached:{Candidate().Key}", 14000, Now.AddDays(1), Config()));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void EmbeddedSqliteUsesPatchedNativeVersion()
    {
        using var state = new State(":memory:");
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "select sqlite_version()";
        var version = Version.Parse((string)command.ExecuteScalar()!);
        Assert.True(version >= new Version(3, 50, 2), $"Unexpected SQLite version {version}");
    }

    [Fact]
    public async Task EndToEndChecksTogetherPriceAndSuppressesDuplicates()
    {
        using var state = new State(":memory:");
        using var http = new HttpClient(new FixtureHandler());
        var email = new FakeEmail();
        var worker = new Worker(Config(), state, new Providers(http, Config(), state, new RequestLog(TextWriter.Null), NoFailureLog), email);
        Assert.Equal(0, await worker.RunAsync(Credentials, Now));
        Assert.Single(email.Messages);
        Assert.Contains("PHP 14,500", email.Messages[0]);
        Assert.Contains("AB 1", email.Messages[0]);
        Assert.Equal(0, await worker.RunAsync(Credentials, Now.AddDays(1)));
        Assert.Single(email.Messages);
    }

    [Theory]
    [InlineData(16000, true)]
    [InlineData(1000, false)]
    public async Task ExcessPriceOrSeparateTicketRemainsUnverified(int price, bool together)
    {
        using var state = new State(":memory:");
        using var http = new HttpClient(new FixtureHandler(price, together));
        var email = new FakeEmail();
        var worker = new Worker(Config(), state, new Providers(http, Config(), state, new RequestLog(TextWriter.Null), NoFailureLog), email);
        Assert.Equal(0, await worker.RunAsync(Credentials, Now));
        Assert.Contains("UNVERIFIED CACHED LEADS", email.Messages[0]);
        Assert.DoesNotContain("AB 1", email.Messages[0]);
    }

    [Fact]
    public async Task QuotaExhaustionAndMissingKeyAreVisibleAndUnverified()
    {
        foreach (bool missingKey in new[] { false, true })
        {
            using var state = new State(":memory:");
            using var http = new HttpClient(new FixtureHandler());
            var email = new FakeEmail();
            var config = Config(daily: 1);
            var worker = new Worker(config, state, new Providers(http, config, state, new RequestLog(TextWriter.Null), NoFailureLog), email);
            Assert.Equal(1, await worker.RunAsync(missingKey ? Credentials with { SearchKey = null } : Credentials, Now));
            Assert.Contains("UNVERIFIED CACHED LEADS", email.Messages[0]);
            Assert.Contains(missingKey ? "key missing" : "request cap reached", email.Messages[0]);
        }
    }

    [Fact]
    public async Task DevelopmentModeAllowsRetriesAndFollowUpsBeyondLocalLimit()
    {
        using var state = new State(":memory:");
        Assert.True(state.ReserveSearch(DateOnly.FromDateTime(Now.DateTime), 1, 200));
        var config = Config(daily: 1, developmentMode: true);
        var handler = new FixtureHandler(searchErrors: 1);
        using var http = new HttpClient(handler);
        var email = new FakeEmail();
        var worker = new Worker(config, state,
            new Providers(http, config, state, new RequestLog(TextWriter.Null), NoFailureLog), email);
        Assert.Equal(0, await worker.RunAsync(Credentials, Now));
        Assert.Equal(4, handler.SearchRequests);
        Assert.Contains("CHECKED ROUND-TRIP OFFER", email.Messages[0]);
        Assert.False(state.ReserveSearch(DateOnly.FromDateTime(Now.DateTime), 5, 200));
    }

    [Fact]
    public async Task SearchFailureIsReportedWithoutLosingTheCachedLead()
    {
        using var state = new State(":memory:");
        var handler = new FixtureHandler(failSearch: true);
        using var http = new HttpClient(handler);
        var email = new FakeEmail();
        var worker = new Worker(Config(), state, new Providers(http, Config(), state, new RequestLog(TextWriter.Null), NoFailureLog), email);
        Assert.Equal(1, await worker.RunAsync(Credentials, Now));
        Assert.Contains("HTTP 503", email.Messages[0]);
        Assert.Contains("UNVERIFIED CACHED LEADS", email.Messages[0]);
        Assert.Equal(3, handler.SearchRequests);
        Assert.False(state.ReserveSearch(DateOnly.FromDateTime(Now.DateTime), 1, 200));
    }

    [Fact]
    public async Task RetriesTransientNetworkFailure()
    {
        using var state = new State(":memory:");
        var handler = new FixtureHandler(networkFailures: 1);
        using var http = new HttpClient(handler);
        var email = new FakeEmail();
        var worker = new Worker(Config(), state, new Providers(http, Config(), state, new RequestLog(TextWriter.Null), NoFailureLog), email);
        Assert.Equal(0, await worker.RunAsync(Credentials, Now));
        Assert.Equal(4, handler.SearchRequests);
        Assert.Contains("CHECKED ROUND-TRIP OFFER", email.Messages[0]);
    }

    [Fact]
    public async Task RetriesProviderErrorAndCountsEveryAttemptAgainstQuota()
    {
        using var state = new State(":memory:");
        var handler = new FixtureHandler(searchErrors: 1);
        using var http = new HttpClient(handler);
        var email = new FakeEmail();
        var worker = new Worker(Config(), state, new Providers(http, Config(), state, new RequestLog(TextWriter.Null), NoFailureLog), email);
        Assert.Equal(0, await worker.RunAsync(Credentials, Now));
        Assert.Equal(4, handler.SearchRequests);
        Assert.False(state.ReserveSearch(DateOnly.FromDateTime(Now.DateTime), 4, 200));
        Assert.Contains("CHECKED ROUND-TRIP OFFER", email.Messages[0]);
    }

    [Fact]
    public async Task RetryStopsAtQuotaAndReportsOriginalFailure()
    {
        using var state = new State(":memory:");
        var handler = new FixtureHandler(failSearch: true);
        using var http = new HttpClient(handler);
        var email = new FakeEmail();
        var config = Config(daily: 1);
        var worker = new Worker(config, state, new Providers(http, config, state, new RequestLog(TextWriter.Null), NoFailureLog), email);
        Assert.Equal(1, await worker.RunAsync(Credentials, Now));
        Assert.Equal(1, handler.SearchRequests);
        Assert.Contains("request cap reached after HTTP 503", email.Messages[0]);
    }

    [Fact]
    public async Task DoesNotRetryPermanentHttpErrors()
    {
        using var state = new State(":memory:");
        var handler = new FixtureHandler(failSearch: true, searchFailureStatus: HttpStatusCode.Unauthorized);
        using var http = new HttpClient(handler);
        var email = new FakeEmail();
        var worker = new Worker(Config(), state, new Providers(http, Config(), state, new RequestLog(TextWriter.Null), NoFailureLog), email);
        Assert.Equal(1, await worker.RunAsync(Credentials, Now));
        Assert.Equal(1, handler.SearchRequests);
        Assert.Contains("HTTP 401", email.Messages[0]);
    }

    [Fact]
    public async Task DoesNotRetryBeforeLongProviderRetryAfter()
    {
        using var state = new State(":memory:");
        var handler = new FixtureHandler(failSearch: true, searchFailureStatus: HttpStatusCode.TooManyRequests,
            retryAfter: TimeSpan.FromMinutes(1));
        using var http = new HttpClient(handler);
        var email = new FakeEmail();
        var worker = new Worker(Config(), state, new Providers(http, Config(), state, new RequestLog(TextWriter.Null), NoFailureLog), email);
        Assert.Equal(1, await worker.RunAsync(Credentials, Now));
        Assert.Equal(1, handler.SearchRequests);
        Assert.Contains("HTTP 429", email.Messages[0]);
    }

    [Fact]
    public async Task RetriesTransientDiscoveryFailure()
    {
        using var state = new State(":memory:");
        var handler = new FixtureHandler(discoveryFailures: 1);
        using var http = new HttpClient(handler);
        var email = new FakeEmail();
        var worker = new Worker(Config(), state, new Providers(http, Config(), state, new RequestLog(TextWriter.Null), NoFailureLog), email);
        Assert.Equal(0, await worker.RunAsync(Credentials, Now));
        Assert.Equal(8, handler.DiscoveryRequests);
        Assert.Contains("CHECKED ROUND-TRIP OFFER", email.Messages[0]);
    }

    [Fact]
    public void DigestOrdersCountriesAndDatesAcrossBothOfferTypes()
    {
        var sample = Candidate();
        var early = sample with { Destination = "KIX", Departure = new DateOnly(2027, 1, 1) };
        var late = sample with { Departure = new DateOnly(2027, 2, 1) };
        var offer = new Verified(late, 14500, [new Segment("AB 1", "MNL", "2027-02-01 10:00",
            "NRT", "2027-02-01 15:00")], [new Segment("AB 2", "NRT", "2027-02-05 10:00",
            "MNL", "2027-02-05 15:00")], Now);
        var china = sample with { Destination = "PVG" };
        var taiwan = sample with { Destination = "TPE" };
        var unknown = sample with { Destination = "SIN" };
        string text = Worker.Digest("MNL", [offer], [taiwan, late with { Destination = "HND" }, early, china, unknown],
            [], Config().DestinationCountries);

        Assert.True(text.IndexOf("--- CHINA ---", StringComparison.Ordinal) < text.IndexOf("--- JAPAN ---", StringComparison.Ordinal));
        Assert.True(text.IndexOf("--- JAPAN ---", StringComparison.Ordinal) < text.IndexOf("--- OTHER DESTINATIONS ---", StringComparison.Ordinal));
        Assert.True(text.IndexOf("--- OTHER DESTINATIONS ---", StringComparison.Ordinal) < text.IndexOf("--- TAIWAN ---", StringComparison.Ordinal));
        Assert.True(text.IndexOf("MNL -> KIX", StringComparison.Ordinal) < text.IndexOf("MNL -> NRT", StringComparison.Ordinal));
        Assert.Contains("CHECKED ROUND-TRIP OFFER", text);
        Assert.Contains("UNVERIFIED CACHED LEADS", text);
    }

    [Fact]
    public void HtmlEmailEscapesTextAndPreservesSearchLinks()
    {
        string html = SmtpEmailSender.FormatHtml("<script>alert('x')</script>\nhttps://www.aviasales.com/search?a=1&b=2");
        Assert.DoesNotContain("<script>", html);
        Assert.Contains("&lt;script&gt;", html);
        Assert.Contains("href=\"https://www.aviasales.com/search?a=1&amp;b=2\"", html);
    }

    [Fact]
    public async Task EmailFailureDoesNotMarkAlertSent()
    {
        using var state = new State(":memory:");
        using var http = new HttpClient(new FixtureHandler());
        var email = new FakeEmail { Fail = true };
        var worker = new Worker(Config(), state, new Providers(http, Config(), state, new RequestLog(TextWriter.Null), NoFailureLog), email);
        await Assert.ThrowsAsync<IOException>(() => worker.RunAsync(Credentials, Now));
        email.Fail = false;
        Assert.Equal(0, await worker.RunAsync(Credentials, Now.AddDays(1)));
        Assert.Single(email.Messages);
    }

    [Fact]
    public async Task WritesReadableResultsForEachRequestWithoutSecrets()
    {
        string path = Path.Combine(Path.GetTempPath(), $"flightwatch-log-{Guid.NewGuid():N}.log");
        try
        {
            using var state = new State(":memory:");
            using var http = new HttpClient(new FixtureHandler());
            File.WriteAllText(path, "Earlier run\n");
            using (var file = new StreamWriter(path, append: true))
            {
                var worker = new Worker(Config(), state, new Providers(http, Config(), state, new RequestLog(file), NoFailureLog), new FakeEmail());
                Assert.Equal(0, await worker.RunAsync(Credentials, Now));
            }
            string text = File.ReadAllText(path);
            Assert.StartsWith("Earlier run", text);
            Assert.Contains("api.travelpayouts.com", text);
            Assert.Contains("Cached fares: 1", text);
            Assert.Contains("Departure: 2027-01-05", text);
            Assert.Contains("Price: 14000", text);
            Assert.Contains("Search stage: outbound flights", text);
            Assert.Contains("Search stage: return flights", text);
            Assert.Contains("Search stage: booking options", text);
            Assert.Contains("Flight: AB 1", text);
            Assert.Contains("Together price: 14500", text);
            Assert.DoesNotContain("test-token", text);
            Assert.DoesNotContain("test-key", text);
            Assert.DoesNotContain("depart-token", text);
            Assert.DoesNotContain("book-token", text);
            Assert.DoesNotContain("/search/example", text);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task LogsFailedRequestsWithoutResponseBodyOrCredentials()
    {
        using var state = new State(":memory:");
        using var http = new HttpClient(new FixtureHandler(failSearch: true));
        using var text = new StringWriter();
        var worker = new Worker(Config(), state, new Providers(http, Config(), state, new RequestLog(text), NoFailureLog), new FakeEmail());
        Assert.Equal(1, await worker.RunAsync(Credentials, Now));
        Assert.Contains("Status: HTTP 503", text.ToString());
        Assert.DoesNotContain("test-key", text.ToString());
    }

    [Fact]
    public async Task LogsMalformedResponseAndReportsWriteFailure()
    {
        using var state = new State(":memory:");
        using var http = new HttpClient(new FixtureHandler(invalidJson: true));
        using var text = new StringWriter();
        var worker = new Worker(Config(), state, new Providers(http, Config(), state, new RequestLog(text), NoFailureLog), new FakeEmail());
        Assert.Equal(1, await worker.RunAsync(Credentials, Now));
        Assert.Contains("invalid JSON response", text.ToString());

        using var failingState = new State(":memory:");
        var failing = new Worker(Config(), failingState,
            new Providers(http, Config(), failingState, new RequestLog(new FailingWriter()), NoFailureLog), new FakeEmail());
        await Assert.ThrowsAsync<IOException>(() => failing.RunAsync(Credentials, Now));
    }

    [Fact]
    public async Task CreatesSeparateTimestampedRequestAndRedactedFailureLogs()
    {
        string directory = Path.Combine(Path.GetTempPath(), $"flightwatch-logs-{Guid.NewGuid():N}");
        string logDirectory = Path.Combine(directory, "logs");
        Directory.CreateDirectory(logDirectory);
        try
        {
            using var state = new State(":memory:");
            var handler = new FixtureHandler(searchErrors: 1);
            using var http = new HttpClient(handler);
            var worker = new Worker(Config(), state,
                new Providers(http, Config(), state, RequestLog.InDirectory(logDirectory),
                    SerpApiFailureLog.InDirectory(logDirectory)), new FakeEmail());
            Assert.Equal(0, await worker.RunAsync(Credentials, Now));
            Assert.Empty(Directory.GetFiles(directory));
            var requests = Directory.GetFiles(logDirectory, "flightwatch_request_*.log");
            Assert.Equal(handler.DiscoveryRequests + handler.SearchRequests, requests.Length);
            Assert.All(requests, path => Assert.Matches(@"^flightwatch_request_\d{8}_\d{6}_\d{7}\.log$", Path.GetFileName(path)));
            Assert.All(requests, path =>
            {
                string request = File.ReadAllText(path);
                Assert.DoesNotContain("test-key", request);
                Assert.DoesNotContain("depart-token", request);
            });
            string failure = Assert.Single(Directory.GetFiles(logDirectory, "serpapi_failure_*.log"));
            Assert.Matches(@"^serpapi_failure_\d{8}_\d{6}_\d{7}\.log$", Path.GetFileName(failure));
            string text = File.ReadAllText(failure);
            Assert.Contains("fixture error", text);
            Assert.Contains("MNL", text);
            Assert.Contains("NRT", text);
            Assert.Contains("HTTP 200", text);
            Assert.DoesNotContain("test-key", text);
            Assert.DoesNotContain("depart-token", text);
            Assert.DoesNotContain("returned-secret", text);
            Assert.DoesNotContain("serpapi.com/search?", text);
            Assert.Contains("[redacted]", text);
            using var json = JsonDocument.Parse(text);
            Assert.Equal("fixture error [redacted]", json.RootElement.GetProperty("response").GetProperty("error").GetString());
        }
        finally
        {
            foreach (string file in Directory.GetFiles(logDirectory)) File.Delete(file);
            Directory.Delete(logDirectory);
            Directory.Delete(directory);
        }
    }

    [Fact]
    public async Task FailureLogRecordsNetworkAndNonJsonResponsesWithoutSecrets()
    {
        foreach (bool network in new[] { true, false })
        {
            using var state = new State(":memory:");
            var handler = new FixtureHandler(networkFailures: network ? 1 : 0, invalidJson: !network);
            using var http = new HttpClient(handler);
            var logs = new List<string>();
            var config = Config(daily: 1);
            var worker = new Worker(config, state,
                new Providers(http, config, state, new RequestLog(TextWriter.Null),
                    new SerpApiFailureLog((_, content) => logs.Add(content))), new FakeEmail());
            Assert.Equal(1, await worker.RunAsync(Credentials, Now));
            string text = Assert.Single(logs);
            Assert.Contains(network ? "No response received" : "Invalid JSON response omitted", text);
            Assert.DoesNotContain("test-key", text);
        }
    }

    [Fact]
    public async Task FailureLogIncludesSanitizedHttpErrorAndSurfacesWriteErrors()
    {
        const string body = """{"error":"Account not authorized","api_key":"test-key"}""";
        using var state = new State(":memory:");
        using var http = new HttpClient(new FixtureHandler(failSearch: true,
            searchFailureStatus: HttpStatusCode.Unauthorized, failureBody: body));
        var logs = new List<string>();
        var worker = new Worker(Config(), state,
            new Providers(http, Config(), state, new RequestLog(TextWriter.Null),
                new SerpApiFailureLog((_, content) => logs.Add(content))), new FakeEmail());
        Assert.Equal(1, await worker.RunAsync(Credentials, Now));
        string text = Assert.Single(logs);
        Assert.Contains("HTTP 401", text);
        Assert.Contains("Account not authorized", text);
        Assert.DoesNotContain("test-key", text);

        using var otherState = new State(":memory:");
        var failing = new Worker(Config(), otherState,
            new Providers(http, Config(), otherState, new RequestLog(TextWriter.Null),
                new SerpApiFailureLog((_, _) => throw new IOException("Failure log unavailable"))), new FakeEmail());
        await Assert.ThrowsAsync<IOException>(() => failing.RunAsync(Credentials, Now));
    }

    private sealed class FailingWriter : StringWriter
    {
        public override void Write(string? value) => throw new IOException("Log unavailable");
    }

    private sealed class FakeEmail : IEmailSender
    {
        public List<string> Messages { get; } = [];
        public bool Fail { get; set; }
        public Task SendAsync(Configuration config, Credentials credentials, string body)
        {
            if (Fail) throw new IOException("Fixture failure");
            Messages.Add(body);
            return Task.CompletedTask;
        }
    }

    private sealed class FixtureHandler(int bookingPrice = 14500, bool together = true,
        bool failSearch = false, bool invalidJson = false, int searchErrors = 0, int discoveryFailures = 0,
        HttpStatusCode searchFailureStatus = HttpStatusCode.ServiceUnavailable, int networkFailures = 0,
        TimeSpan? retryAfter = null, string? failureBody = null) : HttpMessageHandler
    {
        public int SearchRequests { get; private set; }
        public int DiscoveryRequests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            if (uri.Host == "serpapi.com") SearchRequests++;
            if (uri.Host == "serpapi.com" && networkFailures-- > 0)
                throw new HttpRequestException("Fixture network failure");
            if (uri.Host == "api.travelpayouts.com")
            {
                DiscoveryRequests++;
                if (discoveryFailures-- > 0)
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            }
            if (failSearch && uri.Host == "serpapi.com")
            {
                var failureResponse = new HttpResponseMessage(searchFailureStatus);
                if (failureBody is not null)
                    failureResponse.Content = new StringContent(failureBody, Encoding.UTF8, "application/json");
                if (retryAfter is not null)
                    failureResponse.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(retryAfter.Value);
                return Task.FromResult(failureResponse);
            }
            if (uri.Host == "serpapi.com" && searchErrors-- > 0)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""
                        {"error":"fixture error test-key","api_key":"test-key",
                         "metadata":{"departure_token":"depart-token","client_secret":"returned-secret",
                         "echo":"depart-token returned-secret",
                         "url":"https://serpapi.com/search?api_key=test-key"}}
                        """, Encoding.UTF8, "application/json")
                });
            if (invalidJson && uri.Host == "serpapi.com")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{invalid", Encoding.UTF8, "application/json")
                });
            JsonObject response;
            if (uri.Host == "api.travelpayouts.com")
            {
                bool january = uri.Query.Contains("departure_at=2027-01", StringComparison.Ordinal);
                response = new JsonObject { ["success"] = true, ["data"] = new JsonArray() };
                if (january) response["data"]!.AsArray().Add(Cached());
            }
            else if (uri.Query.Contains("booking_token=", StringComparison.Ordinal))
            {
                response = new JsonObject
                {
                    ["selected_flights"] = new JsonArray(Outbound(), Inbound()),
                    ["booking_options"] = new JsonArray(together
                        ? new JsonObject { ["together"] = new JsonObject { ["price"] = bookingPrice } }
                        : new JsonObject { ["separate"] = new JsonArray() })
                };
            }
            else if (uri.Query.Contains("departure_token=", StringComparison.Ordinal))
                response = new JsonObject { ["best_flights"] = new JsonArray(Inbound()) };
            else response = new JsonObject { ["best_flights"] = new JsonArray(Outbound()) };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(response.ToJsonString(), Encoding.UTF8, "application/json")
            });
        }
    }
}
