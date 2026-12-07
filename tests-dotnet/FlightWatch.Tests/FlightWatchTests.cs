using System.Net;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FlightWatch;
using FlightWatch.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using System.Text.RegularExpressions;

namespace FlightWatch.Tests;

public sealed class FlightWatchTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 7, 9, 0, 0, TimeSpan.FromHours(8));
    private static readonly Credentials Credentials = new("test-token", "test-key", "user", "password",
        "from@example.test", "to@example.test");
    private static readonly SerpApiFailureLog NoFailureLog = new((_, _) => { });

    private static Configuration Config(int daily = 7, bool directCredentials = false, bool developmentMode = false,
        string[]? destinations = null) => new()
    {
        Origin = "MNL", Destinations = destinations ?? ["NRT"], PriorityDestinations = ["NRT"],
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

    [Theory]
    [InlineData("2028-02-28", "2028-02-29", "1 day")]
    [InlineData("2028-02-28", "2028-03-01", "2 days")]
    [InlineData("2027-12-30", "2028-01-03", "4 days")]
    public void WebDisplaysCalendarDaysFromDepartureToReturn(string departure, string returning, string expected)
    {
        var candidate = Candidate() with
        {
            Departure = DateOnly.Parse(departure),
            Returning = DateOnly.Parse(returning)
        };
        Assert.Equal(expected, FlightWatch.Web.Pages.IndexModel.TripLength(candidate));
    }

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
    public void SearchOnlyConfigDoesNotRequireEmailOrDatabase()
    {
        string path = Path.Combine(Path.GetTempPath(), $"flightwatch-web-{Guid.NewGuid():N}.json");
        try
        {
            var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
            var json = JsonSerializer.SerializeToNode(Config(directCredentials: true), options)!.AsObject();
            foreach (string field in new[] { "database", "smtp_host", "smtp_port", "smtp_security",
                         "smtp_username", "smtp_password", "email_from", "email_to",
                         "price_drop_php", "resend_after_days" })
                json.Remove(field);
            File.WriteAllText(path, json.ToJsonString());
            var config = Configuration.Load(path, searchOnly: true);
            Assert.Equal(("test-token", "test-key"), Secrets.ForSearch(config));
            Assert.Throws<InvalidDataException>(() => Configuration.Load(path));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task WebSearchShowsVerifiedOffersOnRepeatedSearchesWithoutAlertDeduplication()
    {
        using var state = new State(":memory:");
        var handler = new FixtureHandler();
        using var http = new HttpClient(handler);
        var config = Config();
        var search = new FlightSearchService(config, state,
            c => new Providers(http, c, state, new RequestLog(TextWriter.Null), NoFailureLog), "test-token", "test-key");
        var first = await search.SearchAsync(search.Defaults(DateOnly.FromDateTime(Now.DateTime)), Now);
        var second = await search.SearchAsync(search.Defaults(DateOnly.FromDateTime(Now.DateTime)), Now);
        Assert.Single(first.Offers);
        Assert.Single(second.Offers);
        Assert.Equal(first.Offers[0].Key, second.Offers[0].Key);
        Assert.Empty(first.Warnings);
        Assert.Equal(0, first.UnverifiedCount);
        Assert.Equal(6, handler.SearchRequests);
    }

    [Fact]
    public async Task WebSearchDoesNotDisplayUnverifiedOrOverBudgetFlights()
    {
        foreach (bool missingKey in new[] { true, false })
        {
            using var state = new State(":memory:");
            var handler = new FixtureHandler(bookingPrice: 16000);
            using var http = new HttpClient(handler);
            var config = Config();
            var search = new FlightSearchService(config, state,
                c => new Providers(http, c, state, new RequestLog(TextWriter.Null), NoFailureLog),
                "test-token", missingKey ? null : "test-key");
            var result = await search.SearchAsync(search.Defaults(DateOnly.FromDateTime(Now.DateTime)), Now);
            Assert.Empty(result.Offers);
            Assert.Equal(1, result.UnverifiedCount);
            if (missingKey)
            {
                Assert.Contains(result.Warnings, warning => warning.Contains("key missing"));
                Assert.Equal(0, handler.SearchRequests);
            }
        }
    }

    [Fact]
    public async Task WebSearchReportsQuotaExhaustionWithoutDisplayingCachedLeads()
    {
        using var state = new State(":memory:");
        using var http = new HttpClient(new FixtureHandler());
        var config = Config(daily: 1);
        var search = new FlightSearchService(config, state,
            c => new Providers(http, c, state, new RequestLog(TextWriter.Null), NoFailureLog), "test-token", "test-key");
        var result = await search.SearchAsync(search.Defaults(DateOnly.FromDateTime(Now.DateTime)), Now);
        Assert.Empty(result.Offers);
        Assert.Equal(1, result.UnverifiedCount);
        Assert.Contains(result.Warnings, warning => warning.Contains("request cap reached"));
    }

    [Fact]
    public async Task WebSearchRejectsConcurrentSearches()
    {
        using var state = new State(":memory:");
        var handler = new BlockingDiscoveryHandler();
        using var http = new HttpClient(handler);
        var config = Config();
        var search = new FlightSearchService(config, state,
            c => new Providers(http, c, state, new RequestLog(TextWriter.Null), NoFailureLog), "test-token", null);
        var options = search.Defaults(DateOnly.FromDateTime(Now.DateTime));
        var first = search.SearchAsync(options, Now);
        try
        {
            await handler.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Assert.ThrowsAsync<SearchInProgressException>(() => search.SearchAsync(options, Now));
        }
        finally
        {
            handler.Release.TrySetResult();
        }
        Assert.Empty((await first).Offers);
    }

    [Fact]
    public async Task WebCustomSearchUsesOriginBudgetAndInclusiveDatesForDiscoveryAndVerification()
    {
        using var state = new State(":memory:");
        var handler = new FixtureHandler { Origin = "CEB" };
        using var http = new HttpClient(handler);
        var config = Config();
        var search = new FlightSearchService(config, state,
            c => new Providers(http, c, state, new RequestLog(TextWriter.Null), NoFailureLog), "test-token", "test-key");
        var options = new SearchOptions("CEB", 14500, new DateOnly(2027, 1, 5), new DateOnly(2027, 1, 5), true);

        var result = await search.SearchAsync(options, Now);
        Assert.Single(result.Offers);
        Assert.All(handler.Requests.Where(uri => uri.Host == "api.travelpayouts.com"),
            uri => Assert.Contains("origin=CEB", uri.Query));
        Assert.Contains(handler.Requests, uri => uri.Host == "serpapi.com" && uri.Query.Contains("departure_id=CEB"));
        Assert.Equal("MNL", config.Origin);
        Assert.Equal(15000, config.MaximumPhp);

        Assert.Empty((await search.SearchAsync(options with { MaximumPhp = 14499 }, Now)).Offers);
        int requests = handler.SearchRequests;
        var outside = await search.SearchAsync(options with { From = new DateOnly(2027, 1, 6), To = new DateOnly(2027, 1, 6) }, Now);
        Assert.Empty(outside.Offers);
        Assert.Equal(requests, handler.SearchRequests);
        Assert.Empty((await search.SearchAsync(options with { MaximumPhp = 13999 }, Now)).Offers);
    }

    [Fact]
    public async Task WebSearchWithoutSerpApiShowsOnlyFilteredUnverifiedCachedLeads()
    {
        using var state = new State(":memory:");
        var handler = new FixtureHandler();
        using var http = new HttpClient(handler);
        var config = Config();
        var search = new FlightSearchService(config, state,
            c => new Providers(http, c, state, new RequestLog(TextWriter.Null), NoFailureLog), "test-token", "test-key");
        var options = new SearchOptions("MNL", 14000, new DateOnly(2027, 1, 5), new DateOnly(2027, 1, 5), false);
        var result = await search.SearchAsync(options, Now);
        Assert.Single(result.CachedLeads);
        Assert.Empty(result.Offers);
        Assert.Equal(0, handler.SearchRequests);
        Assert.Empty((await search.SearchAsync(options with { MaximumPhp = 13999 }, Now)).CachedLeads);
        Assert.Empty((await search.SearchAsync(options with { From = new DateOnly(2027, 1, 6), To = new DateOnly(2027, 1, 6) }, Now)).CachedLeads);
        Assert.Equal(0, handler.SearchRequests);
    }

    [Fact]
    public async Task WebSearchRejectsInvalidFiltersBeforeCallingProviders()
    {
        using var state = new State(":memory:");
        var handler = new FixtureHandler();
        using var http = new HttpClient(handler);
        var search = new FlightSearchService(Config(), state,
            c => new Providers(http, c, state, new RequestLog(TextWriter.Null), NoFailureLog), "test-token", "test-key");
        var options = new SearchOptions("MNL", 15000, new DateOnly(2026, 12, 7), new DateOnly(2027, 1, 5), true);
        foreach (var invalid in new[] {
            options with { Origin = "M1L" }, options with { MaximumPhp = 0 },
            options with { From = new DateOnly(2026, 12, 6) },
            options with { To = new DateOnly(2026, 12, 6) },
            options with { To = new DateOnly(2028, 12, 8) } })
            await Assert.ThrowsAsync<ArgumentException>(() => search.SearchAsync(invalid, Now));
        Assert.Empty(handler.Requests);
    }

    private sealed class FakeSecretClient(Dictionary<string, string> secrets) : Azure.Security.KeyVault.Secrets.SecretClient
    {
        public override Task<Azure.Response<Azure.Security.KeyVault.Secrets.KeyVaultSecret>> GetSecretAsync(
            string name, string? version, Azure.Security.KeyVault.Secrets.SecretContentType? outContentType,
            CancellationToken cancellationToken = default) => GetSecretAsync(name, version, cancellationToken);

        public override Task<Azure.Response<Azure.Security.KeyVault.Secrets.KeyVaultSecret>> GetSecretAsync(
            string name, string? version = null, CancellationToken cancellationToken = default) =>
            secrets.TryGetValue(name, out var value)
                ? Task.FromResult(Azure.Response.FromValue(
                    new Azure.Security.KeyVault.Secrets.KeyVaultSecret(name, value), null!))
                : throw new Azure.RequestFailedException(404, "missing");
    }

    [Fact]
    public async Task WebSecurityAllowsAnonymousAzureRequestsButKeepsLocalRestrictions()
    {
        static DefaultHttpContext Context(string host, string ip)
        {
            var context = new DefaultHttpContext();
            context.Request.Host = new HostString(host);
            context.Connection.RemoteIpAddress = IPAddress.Parse(ip);
            return context;
        }

        var azure = Context("flightwatch.azurewebsites.net", "192.0.2.1");
        bool reached = false;
        await WebSecurity.InvokeAsync(azure, _ => { reached = true; return Task.CompletedTask; }, true);
        Assert.True(reached);
        Assert.Equal("no-store", azure.Response.Headers.CacheControl.ToString());
        Assert.Equal("nosniff", azure.Response.Headers.XContentTypeOptions.ToString());
        var csp = azure.Response.Headers.ContentSecurityPolicy.ToString();
        Assert.Contains("default-src 'none'", csp);
        Assert.Contains("img-src 'self'", csp);
        Assert.Contains("manifest-src 'self'", csp);

        foreach (var context in new[]
        {
            Context("localhost", "192.0.2.1"),
            Context("example.test", "127.0.0.1")
        })
        {
            reached = false;
            await WebSecurity.InvokeAsync(context, _ => { reached = true; return Task.CompletedTask; }, false);
            Assert.False(reached);
            Assert.Equal(StatusCodes.Status400BadRequest, context.Response.StatusCode);
        }

        var local = Context("localhost", "127.0.0.1");
        reached = false;
        await WebSecurity.InvokeAsync(local, _ => { reached = true; return Task.CompletedTask; }, false);
        Assert.True(reached);
    }

    [Fact]
    public async Task AzureCredentialsComeFromKeyVaultAndTheSearchKeyIsOptional()
    {
        var both = await AzureHosting.LoadCredentialsAsync(new FakeSecretClient(new()
            { ["travelpayouts-token"] = "t", ["serpapi-key"] = "s" }));
        Assert.Equal(("t", "s"), both);
        var tokenOnly = await AzureHosting.LoadCredentialsAsync(new FakeSecretClient(new() { ["travelpayouts-token"] = "t" }));
        Assert.Null(tokenOnly.SearchKey);
        await Assert.ThrowsAsync<InvalidDataException>(() => AzureHosting.LoadCredentialsAsync(new FakeSecretClient(new())));
        Assert.Null(AzureHosting.KeyVaultUri(" "));
        Assert.Throws<InvalidDataException>(() => AzureHosting.KeyVaultUri("http://vault.example.test"));
        Assert.Equal("vault.vault.azure.net", AzureHosting.KeyVaultUri("https://vault.vault.azure.net/")!.Host);
    }

    [Fact]
    public async Task WebCountryFilterRestrictsDestinationsInBothModesAndRejectsUnknownCountries()
    {
        using var state = new State(":memory:");
        var handler = new OneWayFixtureHandler();
        using var http = new HttpClient(handler);
        var config = Config(destinations: ["NRT", "TPE"]);
        var oneWay = new OneWaySearch(http, config, state, NullLogger<OneWaySearch>.Instance);
        var search = new FlightSearchService(config, state,
            c => new Providers(http, c, state, new RequestLog(TextWriter.Null), NoFailureLog),
            "test-token", "test-key", oneWay);
        var options = new SearchOptions("MNL", 15000, new DateOnly(2027, 1, 5), new DateOnly(2027, 1, 9),
            false, true, 5000, "Taiwan");
        await search.SearchAsync(options, Now);
        Assert.NotEmpty(handler.Requests);
        Assert.All(handler.Requests, uri => Assert.DoesNotContain("NRT", uri.Query));
        handler.Requests.Clear();
        await search.SearchAsync(options with { SeparateOneWay = false }, Now);
        Assert.NotEmpty(handler.Requests);
        Assert.All(handler.Requests, uri => Assert.DoesNotContain("NRT", uri.Query));
        handler.Requests.Clear();
        await Assert.ThrowsAsync<ArgumentException>(() => search.SearchAsync(options with { Country = "Narnia" }, Now));
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData("South Korea", "ICN,PUS", false)]
    [InlineData("South Korea", "ICN,PUS", true)]
    [InlineData("Vietnam", "HAN,SGN,DAD", false)]
    [InlineData("Vietnam", "HAN,SGN,DAD", true)]
    public async Task WebAzureDestinationsSearchOnlyTheSelectedCountry(string country, string airportList, bool oneWayMode)
    {
        var config = Configuration.Load(Path.Combine(AppContext.BaseDirectory, "config.azure.json"), searchOnly: true);
        Assert.Contains(country, config.CountryNames());
        var airports = airportList.Split(',');
        using var state = new State(":memory:");
        var handler = new OneWayFixtureHandler();
        using var http = new HttpClient(handler);
        var oneWay = new OneWaySearch(http, config, state, NullLogger<OneWaySearch>.Instance);
        var search = new FlightSearchService(config, state,
            c => new Providers(http, c, state, new RequestLog(TextWriter.Null), NoFailureLog),
            "test-token", null, oneWay);
        var options = new SearchOptions("MNL", 15000, new DateOnly(2027, 1, 5), new DateOnly(2027, 1, 9),
            false, oneWayMode, 5000, country);

        await search.SearchAsync(options, Now);

        Assert.NotEmpty(handler.Requests);
        foreach (var airport in airports)
        {
            Assert.Contains(handler.Requests, uri => uri.Query.Contains($"destination={airport}"));
            if (oneWayMode)
                Assert.Contains(handler.Requests, uri => uri.Query.Contains($"origin={airport}"));
        }
        Assert.All(handler.Requests, uri =>
            Assert.Contains(airports, airport => uri.Query.Contains($"destination={airport}") ||
                (oneWayMode && uri.Query.Contains($"origin={airport}"))));
    }

    [Fact]
    public async Task WebOneWayLegsAreIndependentAndBothDirectionsUseTheDateWindow()
    {
        using var state = new State(":memory:");
        var handler = new OneWayFixtureHandler { OutboundPrice = 4999, ReturnPrice = 4500 };
        using var http = new HttpClient(handler);
        var config = Config();
        var oneWay = new OneWaySearch(http, config, state, NullLogger<OneWaySearch>.Instance);
        var search = new FlightSearchService(config, state,
            c => new Providers(http, c, state, new RequestLog(TextWriter.Null), NoFailureLog),
            "test-token", "test-key", oneWay);
        var options = new SearchOptions("MNL", 1, new DateOnly(2027, 1, 5), new DateOnly(2027, 1, 5),
            false, true, 5000);
        var result = await search.SearchAsync(options, Now);
        var outbound = Assert.Single(result.OneWayLegs!);
        Assert.Equal(4999, outbound.Price);
        Assert.Equal("MNL", outbound.Lead.Origin);
        var inbound = Assert.Single((await search.SearchAsync(options with {
            From = new DateOnly(2027, 1, 9), To = new DateOnly(2027, 1, 9) }, Now)).OneWayLegs!);
        Assert.Equal(4500, inbound.Price);
        Assert.Equal("NRT", inbound.Lead.Origin);
        Assert.Equal(2, (await search.SearchAsync(options with { To = new DateOnly(2027, 1, 9) }, Now)).OneWayLegs!.Count);
        Assert.Equal(0, handler.SearchRequests);
        Assert.All(handler.Requests, uri => Assert.Contains("one_way=true", uri.Query));
        Assert.Empty((await search.SearchAsync(options with { PerLegMaximumPhp = 4999 }, Now)).OneWayLegs!);
        Assert.Empty((await search.SearchAsync(options with { From = new DateOnly(2027, 1, 6), To = new DateOnly(2027, 1, 6) }, Now)).OneWayLegs!);
    }

    [Fact]
    public async Task WebOneWayVerificationChecksEachLegWithoutRequiringAStayOrMatchingLeg()
    {
        using var state = new State(":memory:");
        var handler = new OneWayFixtureHandler { OutboundPrice = 4200, ReturnPrice = 4300 };
        using var http = new HttpClient(handler);
        var config = Config(developmentMode: true);
        var oneWay = new OneWaySearch(http, config, state, NullLogger<OneWaySearch>.Instance);
        var options = new SearchOptions("MNL", 0, new DateOnly(2027, 1, 5), new DateOnly(2027, 1, 9),
            true, true, 5000);
        var result = await oneWay.SearchAsync(options, "test-token", "test-key", Now);
        Assert.Equal(2, result.OneWayLegs!.Count);
        Assert.Contains(result.OneWayLegs, leg => leg.Price == 4200 && leg.Lead.Origin == "MNL");
        Assert.Contains(result.OneWayLegs, leg => leg.Price == 4300 && leg.Lead.Origin == "NRT");
        Assert.Equal(2, handler.SearchRequests);
        Assert.All(handler.Requests.Where(uri => uri.Host == "serpapi.com"), uri =>
        {
            Assert.Contains("type=2", uri.Query);
            Assert.DoesNotContain("return_date=", uri.Query);
        });

        handler.VerifiedReturnPrice = 5000;
        Assert.Single((await oneWay.SearchAsync(options, "test-token", "test-key", Now)).OneWayLegs!);
        handler.VerifiedReturnPrice = 4300;
        handler.OutboundArrival = "2027-01-08 04:00";
        Assert.Equal(2, (await oneWay.SearchAsync(options, "test-token", "test-key", Now)).OneWayLegs!.Count);
        handler.OutboundArrival = null;
        handler.ReturnDestination = "CEB";
        Assert.Single((await oneWay.SearchAsync(options, "test-token", "test-key", Now)).OneWayLegs!);
        handler.ReturnDestination = "MNL";
        handler.Cabin = "Business";
        Assert.Empty((await oneWay.SearchAsync(options, "test-token", "test-key", Now)).OneWayLegs!);
    }

    [Fact]
    public async Task WebSeparateTicketVerificationLimitsRequestsEvenInDevelopmentMode()
    {
        using var state = new State(":memory:");
        var handler = new OneWayFixtureHandler { ManyDates = true };
        using var http = new HttpClient(handler);
        var oneWay = new OneWaySearch(http, Config(developmentMode: true), state, NullLogger<OneWaySearch>.Instance);
        var options = new SearchOptions("MNL", 15000, new DateOnly(2027, 1, 5), new DateOnly(2027, 1, 20),
            true, true, 5000);
        var result = await oneWay.SearchAsync(options, "test-token", "test-key", Now);
        Assert.Equal(20, handler.SearchRequests);
        Assert.Contains(result.Warnings, warning => warning.Contains("20 SerpApi requests"));
    }

    [Fact]
    public async Task WebSeparateTicketsSurfaceProviderFailuresAndRejectInvalidBudget()
    {
        using var state = new State(":memory:");
        var handler = new OneWayFixtureHandler { FailVerification = true };
        using var http = new HttpClient(handler);
        var config = Config();
        var oneWay = new OneWaySearch(http, config, state, NullLogger<OneWaySearch>.Instance);
        var search = new FlightSearchService(config, state,
            c => new Providers(http, c, state, new RequestLog(TextWriter.Null), NoFailureLog),
            "test-token", "test-key", oneWay);
        var options = new SearchOptions("MNL", 15000, new DateOnly(2027, 1, 5), new DateOnly(2027, 1, 5),
            true, true, 5000);
        var result = await search.SearchAsync(options, Now);
        Assert.Empty(result.OneWayLegs!);
        Assert.Contains(result.Warnings, warning => warning.Contains("HTTP 400"));
        int requests = handler.Requests.Count;
        await Assert.ThrowsAsync<ArgumentException>(() => search.SearchAsync(options with { PerLegMaximumPhp = 0 }, Now));
        Assert.Equal(requests, handler.Requests.Count);
        int verifications = handler.SearchRequests;
        var noKey = await oneWay.SearchAsync(options, "test-token", null, Now);
        Assert.Contains(noKey.Warnings, warning => warning.Contains("key missing"));
        Assert.Empty(noKey.OneWayLegs!);
        Assert.Equal(verifications, handler.SearchRequests);
    }

    [Fact]
    public async Task WebOneWayLegsRenderEachFareInBothModesWithoutExternalRequests()
    {
        var departure = DateOnly.FromDateTime(DateTime.Now).AddDays(10);
        var returning = departure.AddDays(4);
        var handler = new OneWayFixtureHandler
        {
            OutboundPrice = 4200, ReturnPrice = 4300, OutboundDate = departure, ReturnDate = returning
        };
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(FlightWatch.Web.Pages.IndexModel).Assembly.GetName().Name,
            EnvironmentName = "Development"
        });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.WebHost.UseStaticWebAssets();
        builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
        builder.Services.AddRazorPages();
        builder.Services.AddSingleton(Config());
        builder.Services.AddSingleton(_ => new State(":memory:"));
        builder.Services.AddSingleton(_ => new HttpClient(handler));
        builder.Services.AddSingleton<OneWaySearch>();
        builder.Services.AddSingleton<Func<Configuration, Providers>>(services => config =>
            new Providers(services.GetRequiredService<HttpClient>(), config, services.GetRequiredService<State>(),
                new RequestLog(TextWriter.Null), NoFailureLog));
        builder.Services.AddSingleton(services => new FlightSearchService(services.GetRequiredService<Configuration>(),
            services.GetRequiredService<State>(), services.GetRequiredService<Func<Configuration, Providers>>(),
            "test-token", "test-key", services.GetRequiredService<OneWaySearch>()));
        await using var app = builder.Build();
        app.UseStaticFiles();
        app.MapRazorPages();
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        using var browser = new HttpClient(new HttpClientHandler { UseCookies = true }) { BaseAddress = new Uri(address) };
        var initial = await browser.GetStringAsync("");
        Assert.Contains("rel=\"manifest\" href=\"/manifest.webmanifest\"", initial);
        Assert.Contains("rel=\"icon\" type=\"image/svg+xml\" href=\"/icon.svg\"", initial);
        Assert.Contains("rel=\"apple-touch-icon\" href=\"/icon-180.png\"", initial);
        Assert.Contains("name=\"theme-color\" content=\"#164ec7\"", initial);
        Assert.Contains("id=\"compare-widget\" class=\"compare-widget\" aria-label=\"Flight comparison\" hidden", initial);
        Assert.Contains("id=\"compare-panel\" class=\"compare-panel\" aria-labelledby=\"compare-heading\" tabindex=\"0\" hidden", initial);
        Assert.Contains("aria-controls=\"compare-panel\" aria-expanded=\"false\"", initial);
        Assert.Contains("id=\"search-overlay\" class=\"search-overlay\" aria-labelledby=\"search-overlay-heading\"", initial);
        Assert.Contains("role=\"progressbar\" aria-label=\"Search in progress\"", initial);

        using var manifestResponse = await browser.GetAsync("manifest.webmanifest");
        manifestResponse.EnsureSuccessStatusCode();
        Assert.Equal("application/manifest+json", manifestResponse.Content.Headers.ContentType?.MediaType);
        using var manifest = JsonDocument.Parse(await manifestResponse.Content.ReadAsStringAsync());
        var root = manifest.RootElement;
        Assert.Equal("/", root.GetProperty("start_url").GetString());
        Assert.Equal("/", root.GetProperty("scope").GetString());
        Assert.Equal("standalone", root.GetProperty("display").GetString());
        var icons = root.GetProperty("icons").EnumerateArray().ToArray();
        Assert.Equal(2, icons.Length);
        foreach (int size in new[] { 192, 512 })
        {
            var icon = Assert.Single(icons, item => item.GetProperty("sizes").GetString() == $"{size}x{size}");
            Assert.Equal("image/png", icon.GetProperty("type").GetString());
            Assert.Contains("maskable", icon.GetProperty("purpose").GetString());
            using var response = await browser.GetAsync(icon.GetProperty("src").GetString());
            response.EnsureSuccessStatusCode();
            Assert.Equal("image/png", response.Content.Headers.ContentType?.MediaType);
            var png = await response.Content.ReadAsByteArrayAsync();
            Assert.Equal(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }, png[..8]);
            Assert.Equal(size, System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16, 4)));
            Assert.Equal(size, System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20, 4)));
        }
        using var appleIcon = await browser.GetAsync("icon-180.png");
        appleIcon.EnsureSuccessStatusCode();
        Assert.Equal("image/png", appleIcon.Content.Headers.ContentType?.MediaType);
        using var favicon = await browser.GetAsync("icon.svg");
        favicon.EnsureSuccessStatusCode();
        Assert.Equal("image/svg+xml", favicon.Content.Headers.ContentType?.MediaType);

        var token = Regex.Match(initial, "name=\"__RequestVerificationToken\" type=\"hidden\" value=\"([^\"]+)\"").Groups[1].Value;
        Assert.NotEmpty(token);
        static string DirectionSection(string html, string direction)
        {
            var section = Regex.Match(html, $"<section class=\"leg-group\" aria-labelledby=\"{direction}-heading\">(.*?)</section>",
                RegexOptions.Singleline);
            Assert.True(section.Success);
            return section.Groups[1].Value;
        }
        foreach (bool verify in new[] { false, true })
        {
            var form = new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = token, ["Origin"] = "MNL",
                ["From"] = departure.ToString("yyyy-MM-dd"), ["To"] = returning.ToString("yyyy-MM-dd"),
                ["SeparateOneWay"] = "true", ["PerLegMaximumPhp"] = "5000"
            };
            if (verify) form["UseSerpApi"] = "true";
            using var response = await browser.PostAsync("", new FormUrlEncodedContent(form));
            response.EnsureSuccessStatusCode();
            var html = await response.Content.ReadAsStringAsync();
            Assert.Contains("PHP 4,200", html);
            Assert.Contains("PHP 4,300", html);
            Assert.DoesNotContain("PHP 8,500", html);
            Assert.Contains(verify ? "Checked one-way search price" : "Unverified cached lead", html);
            Assert.Contains("per person &middot; one way", html);
            Assert.Contains("data-kind=\"One-way outbound\"", html);
            Assert.Contains("data-kind=\"One-way inbound\"", html);
            Assert.Contains("data-route=\"MNL to NRT\"", html);
            Assert.Contains("data-route=\"NRT to MNL\"", html);
            Assert.Contains("data-price=\"4200\"", html);
            Assert.Contains(verify ? "data-status=\"Checked one-way search price\"" : "data-status=\"Unverified cached lead\"", html);
            var outbound = DirectionSection(html, "outbound");
            var inbound = DirectionSection(html, "inbound");
            Assert.Contains("MNL &rarr; NRT", outbound);
            Assert.DoesNotContain("NRT &rarr; MNL", outbound);
            Assert.Contains("NRT &rarr; MNL", inbound);
            Assert.DoesNotContain("MNL &rarr; NRT", inbound);
        }
        Assert.Equal(2, handler.SearchRequests);
        foreach (var (date, missingDirection) in new[] { (departure, "inbound"), (returning, "outbound") })
        {
            using var response = await browser.PostAsync("", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = token, ["Origin"] = "MNL",
                ["From"] = date.ToString("yyyy-MM-dd"), ["To"] = date.ToString("yyyy-MM-dd"),
                ["SeparateOneWay"] = "true", ["PerLegMaximumPhp"] = "5000"
            }));
            response.EnsureSuccessStatusCode();
            var html = await response.Content.ReadAsStringAsync();
            Assert.Contains($"No matching {missingDirection} flights found.", DirectionSection(html, missingDirection));
        }
        foreach (bool verify in new[] { false, true })
        {
            var form = new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = token, ["Origin"] = "MNL", ["MaximumPhp"] = "15000",
                ["From"] = departure.ToString("yyyy-MM-dd"), ["To"] = departure.ToString("yyyy-MM-dd"),
                ["SeparateOneWay"] = "false"
            };
            if (verify) form["UseSerpApi"] = "true";
            using var response = await browser.PostAsync("", new FormUrlEncodedContent(form));
            response.EnsureSuccessStatusCode();
            var html = await response.Content.ReadAsStringAsync();
            Assert.Contains("data-kind=\"Round trip\"", html);
            Assert.Contains("data-route=\"MNL to NRT\"", html);
            Assert.Contains(verify ? "data-price=\"8400\"" : "data-price=\"4200\"", html);
            Assert.Contains(verify ? "data-status=\"Checked against your filters\"" : "data-status=\"Unverified cached lead\"", html);
            if (verify) Assert.Contains("AB 1", html);
        }
        int requests = handler.Requests.Count;
        using var invalid = await browser.PostAsync("", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = token, ["Origin"] = "MNL",
            ["From"] = departure.ToString("yyyy-MM-dd"), ["To"] = returning.ToString("yyyy-MM-dd"),
            ["SeparateOneWay"] = "true", ["PerLegMaximumPhp"] = "0", ["MaximumPhp"] = "not-a-number"
        }));
        var invalidHtml = await invalid.Content.ReadAsStringAsync();
        Assert.Contains("The one-way budget must be greater than zero", invalidHtml);
        Assert.DoesNotContain("not-a-number", invalidHtml);
        Assert.Equal(requests, handler.Requests.Count);

        using var roundTrip = await browser.PostAsync("", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = token, ["Origin"] = "MNL", ["MaximumPhp"] = "15000",
            ["From"] = returning.ToString("yyyy-MM-dd"), ["To"] = departure.ToString("yyyy-MM-dd"),
            ["SeparateOneWay"] = "false", ["PerLegMaximumPhp"] = "not-a-number"
        }));
        var roundTripHtml = await roundTrip.Content.ReadAsStringAsync();
        Assert.Contains("Choose a departure window", roundTripHtml);
        Assert.DoesNotContain("The one-way budget must be greater than zero", roundTripHtml);
        Assert.Equal(requests, handler.Requests.Count);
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

    private sealed class BlockingDiscoveryHandler : HttpMessageHandler
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Entered.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"success":true,"data":[]}""", Encoding.UTF8, "application/json")
            };
        }
    }

    private sealed class OneWayFixtureHandler : HttpMessageHandler
    {
        public int OutboundPrice { get; init; } = 4000;
        public int ReturnPrice { get; init; } = 4000;
        public int? VerifiedReturnPrice { get; set; }
        public string? OutboundArrival { get; set; }
        public string ReturnDestination { get; set; } = "MNL";
        public string Cabin { get; set; } = "Economy";
        public DateOnly OutboundDate { get; init; } = new(2027, 1, 5);
        public DateOnly ReturnDate { get; init; } = new(2027, 1, 9);
        public bool ManyDates { get; init; }
        public bool FailVerification { get; init; }
        public int SearchRequests { get; private set; }
        public List<Uri> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            Requests.Add(uri);
            JsonObject response;
            if (uri.Host == "api.travelpayouts.com")
            {
                bool outbound = uri.Query.Contains("origin=MNL", StringComparison.Ordinal);
                var data = new JsonArray();
                var firstDate = outbound ? OutboundDate : ReturnDate;
                if (uri.Query.Contains($"departure_at={firstDate:yyyy-MM}", StringComparison.Ordinal))
                {
                    for (int day = 0; day <= (ManyDates ? 20 : 0); day++)
                    {
                        var date = firstDate.AddDays(day);
                        data.Add(new JsonObject
                        {
                            ["origin_airport"] = outbound ? "MNL" : "NRT",
                            ["destination_airport"] = outbound ? "NRT" : "MNL",
                            ["departure_at"] = $"{date:yyyy-MM-dd}T10:00:00+08:00",
                            ["return_at"] = uri.Query.Contains("one_way=false", StringComparison.Ordinal)
                                ? $"{date.AddDays(4):yyyy-MM-dd}T08:00:00+09:00" : null,
                            ["price"] = outbound ? OutboundPrice : ReturnPrice,
                            ["currency"] = "PHP", ["transfers"] = 0, ["link"] = "/search/example"
                        });
                    }
                }
                response = new JsonObject { ["success"] = true, ["data"] = data };
            }
            else
            {
                SearchRequests++;
                if (FailVerification)
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest));
                if (uri.Query.Contains("type=1", StringComparison.Ordinal))
                {
                    var outFlight = Outbound();
                    var backFlight = Inbound();
                    outFlight["flights"]![0]!["departure_airport"]!["time"] = $"{OutboundDate:yyyy-MM-dd} 23:00";
                    outFlight["flights"]![0]!["arrival_airport"]!["time"] = $"{OutboundDate.AddDays(1):yyyy-MM-dd} 04:00";
                    backFlight["flights"]![0]!["departure_airport"]!["time"] = $"{ReturnDate:yyyy-MM-dd} 08:00";
                    backFlight["flights"]![0]!["arrival_airport"]!["time"] = $"{ReturnDate:yyyy-MM-dd} 12:00";
                    if (uri.Query.Contains("booking_token=", StringComparison.Ordinal))
                        response = new JsonObject
                        {
                            ["selected_flights"] = new JsonArray(outFlight, backFlight),
                            ["booking_options"] = new JsonArray(new JsonObject
                                { ["together"] = new JsonObject { ["price"] = 8400 } })
                        };
                    else
                        response = new JsonObject
                        {
                            ["best_flights"] = new JsonArray(uri.Query.Contains("departure_token=", StringComparison.Ordinal)
                                ? backFlight : outFlight)
                        };
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(response.ToJsonString(), Encoding.UTF8, "application/json")
                    });
                }
                bool outbound = uri.Query.Contains("departure_id=MNL", StringComparison.Ordinal);
                var flight = outbound ? Outbound() : Inbound();
                flight["type"] = "One way";
                flight["price"] = outbound ? OutboundPrice : VerifiedReturnPrice ?? ReturnPrice;
                flight["flights"]![0]!["travel_class"] = Cabin;
                if (outbound)
                {
                    flight["flights"]![0]!["departure_airport"]!["time"] = $"{OutboundDate:yyyy-MM-dd} 23:00";
                    flight["flights"]![0]!["arrival_airport"]!["time"] = OutboundArrival ?? $"{OutboundDate.AddDays(1):yyyy-MM-dd} 04:00";
                }
                else
                {
                    flight["flights"]![0]!["departure_airport"]!["time"] = $"{ReturnDate:yyyy-MM-dd} 08:00";
                    flight["flights"]![0]!["arrival_airport"]!["time"] = $"{ReturnDate:yyyy-MM-dd} 12:00";
                    flight["flights"]![0]!["arrival_airport"]!["id"] = ReturnDestination;
                }
                response = new JsonObject { ["best_flights"] = new JsonArray(flight) };
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(response.ToJsonString(), Encoding.UTF8, "application/json")
            });
        }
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
        public string Origin { get; init; } = "MNL";
        public List<Uri> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            Requests.Add(uri);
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
                if (january)
                {
                    var candidate = Cached();
                    candidate["origin_airport"] = Origin;
                    response["data"]!.AsArray().Add(candidate);
                }
            }
            else if (uri.Query.Contains("booking_token=", StringComparison.Ordinal))
            {
                var outbound = Outbound();
                var inbound = Inbound();
                outbound["flights"]![0]!["departure_airport"]!["id"] = Origin;
                inbound["flights"]![0]!["arrival_airport"]!["id"] = Origin;
                response = new JsonObject
                {
                    ["selected_flights"] = new JsonArray(outbound, inbound),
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
