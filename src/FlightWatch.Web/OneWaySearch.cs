using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using FlightWatch;

namespace FlightWatch.Web;

public sealed record OneWayLead(string Origin, string Destination, DateOnly Date, decimal Price,
    int? Stops, string Link);
public sealed record OneWayLeg(OneWayLead Lead, decimal Price, IReadOnlyList<Segment> Segments);

public sealed class OneWaySearch(HttpClient http, Configuration config, State state, ILogger<OneWaySearch> logger)
{
    private const int VerificationRequestLimit = 20;
    private static readonly CultureInfo Culture = CultureInfo.InvariantCulture;

    public async Task<FlightSearchResult> SearchAsync(SearchOptions options, string discoveryToken,
        string? searchKey, DateTimeOffset now)
    {
        var warnings = new List<string>();
        var leads = new List<OneWayLead>();
        foreach (var destination in config.DestinationsIn(options.Country))
        {
            leads.AddRange(await DiscoverAsync(options.Origin, destination, options.From, options.To,
                options.PerLegMaximumPhp, discoveryToken, warnings));
            leads.AddRange(await DiscoverAsync(destination, options.Origin, options.From, options.To,
                options.PerLegMaximumPhp, discoveryToken, warnings));
        }
        if (!options.UseSerpApi)
        {
            var cached = leads.Select(lead => new OneWayLeg(lead, lead.Price, [])).ToList();
            return new FlightSearchResult([], [], 0, warnings, cached);
        }
        if (string.IsNullOrWhiteSpace(searchKey))
        {
            warnings.Add("SerpApi key missing; one-way leads cannot be verified.");
            return new FlightSearchResult([], [], 0, warnings, []);
        }

        var verified = new List<OneWayLeg>();
        int attempts = 0;
        var orderedLegs = leads.OrderBy(leg => state.CheckedAt(CheckKey(leg)), StringComparer.Ordinal)
            .ThenBy(leg => leg.Price).ThenBy(leg => leg.Date).ToList();
        foreach (var leg in orderedLegs)
        {
            try
            {
                verified.AddRange(await VerifyAsync(leg, options.PerLegMaximumPhp, searchKey, now,
                    () => attempts++, () => attempts >= VerificationRequestLimit));
                state.MarkChecked(CheckKey(leg), now);
            }
            catch (QuotaException ex)
            {
                warnings.Add(ex.Message);
                break;
            }
            catch (ProviderException ex)
            {
                warnings.Add($"SerpApi {leg.Origin} to {leg.Destination} {leg.Date:yyyy-MM-dd}: {ex.Message}");
                break;
            }
        }
        return new FlightSearchResult([], [], 0, warnings, verified);
    }

    private static string CheckKey(OneWayLead leg) => $"one-way:{leg.Origin}:{leg.Destination}:{leg.Date:yyyy-MM-dd}";

    private async Task<IReadOnlyList<OneWayLead>> DiscoverAsync(string origin, string destination,
        DateOnly from, DateOnly to, int budget, string token, List<string> warnings)
    {
        var leads = new Dictionary<DateOnly, OneWayLead>();
        for (var month = new DateOnly(from.Year, from.Month, 1); month <= to; month = month.AddMonths(1))
        {
            for (int page = 1; page <= 10; page++)
            {
                var query = new Dictionary<string, string>
                {
                    ["origin"] = origin, ["destination"] = destination,
                    ["departure_at"] = month.ToString("yyyy-MM", Culture), ["one_way"] = "true",
                    ["currency"] = "php", ["sorting"] = "price", ["limit"] = "1000",
                    ["page"] = page.ToString(Culture)
                };
                try
                {
                    var response = await GetJsonAsync("https://api.travelpayouts.com/aviasales/v3/prices_for_dates",
                        query, token, null, null, null);
                    if (response["success"] is not JsonValue success || !success.TryGetValue<bool>(out var ok) ||
                        !ok || response["data"] is not JsonArray data)
                        throw new ProviderException("API rejected request or returned an invalid response");
                    int invalid = 0;
                    foreach (var item in data)
                    {
                        try
                        {
                            var lead = ParseLead(item, origin, destination, from, to, budget);
                            if (lead is not null && (!leads.TryGetValue(lead.Date, out var old) || lead.Price < old.Price))
                                leads[lead.Date] = lead;
                        }
                        catch (InvalidDataException) { invalid++; }
                    }
                    if (invalid > 0) warnings.Add($"Travelpayouts {origin} to {destination} {month:yyyy-MM}: {invalid} invalid results");
                    if (data.Count < 1000) break;
                    if (page == 10) warnings.Add($"Travelpayouts {origin} to {destination} {month:yyyy-MM}: pagination limit reached");
                }
                catch (ProviderException ex)
                {
                    warnings.Add($"Travelpayouts {origin} to {destination} {month:yyyy-MM}: {ex.Message}");
                    break;
                }
            }
        }
        return leads.Values.ToList();
    }

    private OneWayLead? ParseLead(JsonNode? node, string origin, string destination, DateOnly from,
        DateOnly to, int budget)
    {
        if (node is not JsonObject data) throw new InvalidDataException("Invalid one-way result.");
        if (Text(data["origin_airport"]) != origin || Text(data["destination_airport"]) != destination) return null;
        if (data["return_at"] is not null && !string.IsNullOrEmpty(data["return_at"]!.ToString()))
            throw new InvalidDataException("Unexpected return date in one-way result.");
        if (data["currency"] is not null && !Text(data["currency"]).Equals("PHP", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Unexpected currency.");
        var dateText = Text(data["departure_at"]);
        if (dateText.Length < 10 || !DateOnly.TryParseExact(dateText[..10], "yyyy-MM-dd", Culture,
                DateTimeStyles.None, out var date)) throw new InvalidDataException("Invalid departure date.");
        decimal price = Price(data["price"]);
        if (date < from || date > to || price >= budget) return null;
        int? stops = null;
        if (data["transfers"] is not null)
        {
            if (data["transfers"] is not JsonValue value || !value.TryGetValue<int>(out int count) || count < 0)
                throw new InvalidDataException("Invalid stops.");
            stops = count;
        }
        if (stops > config.MaxStops) return null;
        string link = data["link"] is null ? "" :
            data["link"] is JsonValue linkValue && linkValue.TryGetValue<string>(out var text)
                ? text : throw new InvalidDataException("Invalid discovery link.");
        if (link.Length > 0)
        {
            if (!Uri.TryCreate(new Uri("https://www.aviasales.com"), link, out var uri) ||
                uri.Scheme != Uri.UriSchemeHttps || uri.Host != "www.aviasales.com")
                throw new InvalidDataException("Unexpected discovery link.");
            link = uri.ToString();
        }
        return new OneWayLead(origin, destination, date, price, stops, link);
    }

    private async Task<IReadOnlyList<OneWayLeg>> VerifyAsync(OneWayLead lead, int budget, string key,
        DateTimeOffset now, Action countAttempt, Func<bool> atLimit)
    {
        var query = new Dictionary<string, string>
        {
            ["engine"] = "google_flights", ["api_key"] = key, ["type"] = "2",
            ["currency"] = "PHP", ["gl"] = "ph", ["hl"] = "en", ["travel_class"] = "1",
            ["adults"] = "1", ["sort_by"] = "2", ["departure_id"] = lead.Origin,
            ["arrival_id"] = lead.Destination, ["outbound_date"] = lead.Date.ToString("yyyy-MM-dd", Culture)
        };
        var data = await GetJsonAsync("https://serpapi.com/search", query, null, now, countAttempt, atLimit);
        if (!data.ContainsKey("best_flights") && !data.ContainsKey("other_flights"))
            throw new ProviderException("SerpApi returned no flight lists; search result is incomplete");
        var results = new List<OneWayLeg>();
        foreach (string list in new[] { "best_flights", "other_flights" })
        {
            if (!data.ContainsKey(list)) continue;
            if (data[list] is not JsonArray flights) throw new ProviderException($"SerpApi returned invalid {list}");
            foreach (var flight in flights)
            {
                try
                {
                    var leg = ParseVerifiedLeg(lead, flight, budget);
                    if (leg is not null) results.Add(leg);
                }
                catch (InvalidDataException ex) { throw new ProviderException($"Invalid one-way itinerary: {ex.Message}"); }
            }
        }
        return results;
    }

    private OneWayLeg? ParseVerifiedLeg(OneWayLead lead, JsonNode? node, int budget)
    {
        if (node is not JsonObject data) throw new InvalidDataException("Invalid flight.");
        if (Text(data["type"]) != "One way") return null;
        decimal price = Price(data["price"]);
        if (price >= budget) return null;
        if (data["flights"] is not JsonArray flights) throw new InvalidDataException("Invalid segments.");
        var segments = new List<Segment>();
        foreach (var nodeSegment in flights)
        {
            if (nodeSegment is not JsonObject segment || segment["departure_airport"] is not JsonObject departure ||
                segment["arrival_airport"] is not JsonObject arrival) throw new InvalidDataException("Invalid segment.");
            if (!Text(segment["travel_class"]).Equals("Economy", StringComparison.OrdinalIgnoreCase)) return null;
            var depTime = Text(departure["time"]);
            var arrTime = Text(arrival["time"]);
            _ = LocalDateTime(depTime);
            _ = LocalDateTime(arrTime);
            segments.Add(new Segment(Text(segment["flight_number"]), Text(departure["id"]), depTime,
                Text(arrival["id"]), arrTime));
        }
        if (segments.Count == 0 || segments.Count - 1 > config.MaxStops ||
            segments[0].DepartureAirport != lead.Origin || segments[^1].ArrivalAirport != lead.Destination ||
            DateOnly.FromDateTime(LocalDateTime(segments[0].DepartureTime)) != lead.Date ||
            !segments.Zip(segments.Skip(1), (a, b) => a.ArrivalAirport == b.DepartureAirport).All(x => x))
            return null;
        return new OneWayLeg(lead, price, segments);
    }

    private async Task<JsonObject> GetJsonAsync(string url, Dictionary<string, string> query, string? token,
        DateTimeOffset? searchTime, Action? countAttempt, Func<bool>? atLimit)
    {
        string uri = url + "?" + string.Join("&", query.Select(x =>
            $"{Uri.EscapeDataString(x.Key)}={Uri.EscapeDataString(x.Value)}"));
        for (int attempt = 1; attempt <= 3; attempt++)
        {
            if (searchTime is not null)
            {
                if (atLimit!()) throw new QuotaException($"One-way verification stopped at {VerificationRequestLimit} SerpApi requests per search.");
                if (!state.ReserveSearch(DateOnly.FromDateTime(searchTime.Value.DateTime),
                    config.DailySearchLimit, config.MonthlySearchLimit, config.DevelopmentMode))
                    throw new QuotaException("SerpApi daily, calendar-month or rolling 31-day request cap reached.");
                countAttempt!();
            }
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, uri);
                if (token is not null) request.Headers.Add("X-Access-Token", token);
                using var response = await http.SendAsync(request);
                logger.LogInformation("A one-way flight-provider request finished with HTTP {Status}.", (int)response.StatusCode);
                if (!response.IsSuccessStatusCode)
                {
                    var delay = response.Headers.RetryAfter?.Delta ??
                        (response.Headers.RetryAfter?.Date is { } date ? date - DateTimeOffset.UtcNow : null);
                    bool retryable = response.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests ||
                                     (int)response.StatusCode >= 500;
                    if (!retryable || attempt == 3 || delay > TimeSpan.FromSeconds(30))
                        throw new ProviderException($"HTTP {(int)response.StatusCode}");
                    var wait = TimeSpan.FromSeconds(attempt);
                    if (delay > wait) wait = delay.Value;
                    await Task.Delay(wait);
                    continue;
                }
                await using var stream = await response.Content.ReadAsStreamAsync();
                if (await JsonNode.ParseAsync(stream) is not JsonObject data)
                    throw new ProviderException("Unexpected response format");
                if (searchTime is not null && data.ContainsKey("error"))
                {
                    logger.LogWarning("A one-way SerpApi request was rejected.");
                    if (attempt == 3)
                        throw new ProviderException("SerpApi rejected the search; check account and quota");
                    await Task.Delay(TimeSpan.FromSeconds(attempt));
                    continue;
                }
                return data;
            }
            catch (JsonException)
            {
                throw new ProviderException("Invalid JSON response");
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
            {
                logger.LogWarning("A one-way flight-provider request failed: {ErrorType}.", ex.GetType().Name);
                if (attempt == 3) throw new ProviderException("Network error or timeout");
                await Task.Delay(TimeSpan.FromSeconds(attempt));
            }
        }
        throw new ProviderException("Provider request failed after retries");
    }

    private static string Text(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text)
            ? text : throw new InvalidDataException("Missing or invalid text.");

    private static decimal Price(JsonNode? node) =>
        node is JsonValue value && decimal.TryParse(value.ToString(), NumberStyles.Number, Culture, out var price) && price >= 0
            ? price : throw new InvalidDataException("Invalid price.");

    private static DateTime LocalDateTime(string text) =>
        DateTime.TryParse(text, Culture, DateTimeStyles.None, out var time)
            ? time : throw new InvalidDataException("Invalid flight time.");
}
