using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using FlightWatch;
using Microsoft.Data.Sqlite;

namespace FlightWatch.Tests;

public sealed class FlightWatchTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 7, 9, 0, 0, TimeSpan.FromHours(8));
    private static readonly Credentials Credentials = new("test-token", "test-key", "user", "password",
        "from@example.test", "to@example.test");

    private static Configuration Config(int daily = 7) => new()
    {
        Origin = "MNL", Destinations = ["NRT"], PriorityDestinations = ["NRT"],
        MaximumPhp = 15000, MonthsAhead = 6, MinimumStayDays = 3, MaximumStayDays = 14,
        MaxStops = 1, DailySearchLimit = daily, MonthlySearchLimit = 200, PriceDropPhp = 500,
        ResendAfterDays = 7, Database = ":memory:", SmtpHost = "smtp.example.test", SmtpPort = 587,
        SmtpSecurity = "starttls", SmtpUsernameEnv = "USER", SmtpPasswordEnv = "PASSWORD",
        EmailFromEnv = "FROM", EmailToEnv = "TO", TravelpayoutsTokenEnv = "TOKEN", SerpapiKeyEnv = "KEY"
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
        var worker = new Worker(Config(), state, new Providers(http, Config(), state), email);
        Assert.Equal(0, await worker.RunAsync(Credentials, Now));
        Assert.Single(email.Messages);
        Assert.Contains("PHP 14500", email.Messages[0]);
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
        var worker = new Worker(Config(), state, new Providers(http, Config(), state), email);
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
            var worker = new Worker(config, state, new Providers(http, config, state), email);
            Assert.Equal(1, await worker.RunAsync(missingKey ? Credentials with { SearchKey = null } : Credentials, Now));
            Assert.Contains("UNVERIFIED CACHED LEADS", email.Messages[0]);
            Assert.Contains(missingKey ? "key missing" : "request cap reached", email.Messages[0]);
        }
    }

    [Fact]
    public async Task SearchFailureIsReportedWithoutLosingTheCachedLead()
    {
        using var state = new State(":memory:");
        using var http = new HttpClient(new FixtureHandler(failSearch: true));
        var email = new FakeEmail();
        var worker = new Worker(Config(), state, new Providers(http, Config(), state), email);
        Assert.Equal(1, await worker.RunAsync(Credentials, Now));
        Assert.Contains("HTTP 503", email.Messages[0]);
        Assert.Contains("UNVERIFIED CACHED LEADS", email.Messages[0]);
        Assert.False(state.ReserveSearch(DateOnly.FromDateTime(Now.DateTime), 1, 200));
    }

    [Fact]
    public async Task EmailFailureDoesNotMarkAlertSent()
    {
        using var state = new State(":memory:");
        using var http = new HttpClient(new FixtureHandler());
        var email = new FakeEmail { Fail = true };
        var worker = new Worker(Config(), state, new Providers(http, Config(), state), email);
        await Assert.ThrowsAsync<IOException>(() => worker.RunAsync(Credentials, Now));
        email.Fail = false;
        Assert.Equal(0, await worker.RunAsync(Credentials, Now.AddDays(1)));
        Assert.Single(email.Messages);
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

    private sealed class FixtureHandler(int bookingPrice = 14500, bool together = true, bool failSearch = false) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            if (failSearch && uri.Host == "serpapi.com")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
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
