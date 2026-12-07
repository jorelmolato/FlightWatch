using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace FlightWatch;

public class ProviderException(string message) : Exception(message);
public sealed class QuotaException(string message) : ProviderException(message);

public sealed class Providers(HttpClient http, Configuration config, State state)
{
    private static readonly CultureInfo Culture = CultureInfo.InvariantCulture;

    private async Task<JsonObject> GetJsonAsync(string url, Dictionary<string, string> query,
        string? token = null)
    {
        var uri = url + "?" + string.Join("&", query.Select(x =>
            $"{Uri.EscapeDataString(x.Key)}={Uri.EscapeDataString(x.Value)}"));
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        if (token is not null) request.Headers.Add("X-Access-Token", token);
        try
        {
            using var response = await http.SendAsync(request);
            if (!response.IsSuccessStatusCode)
                throw new ProviderException($"HTTP {(int)response.StatusCode}");
            await using var stream = await response.Content.ReadAsStreamAsync();
            return await JsonNode.ParseAsync(stream) as JsonObject
                ?? throw new ProviderException("Unexpected response format");
        }
        catch (HttpRequestException)
        {
            throw new ProviderException("Network error");
        }
        catch (TaskCanceledException)
        {
            throw new ProviderException("Network timeout");
        }
        catch (JsonException)
        {
            throw new ProviderException("Invalid JSON response");
        }
    }

    public async Task<(List<Candidate> Candidates, List<string> Errors)> DiscoverAsync(
        string token, DateTimeOffset now)
    {
        var today = DateOnly.FromDateTime(now.DateTime);
        var last = today.AddMonths(config.MonthsAhead);
        var month = new DateOnly(today.Year, today.Month, 1);
        var candidates = new Dictionary<string, Candidate>();
        var errors = new List<string>();
        while (month <= last)
        {
            foreach (var destination in config.Destinations)
            {
                for (int page = 1; page <= 10; page++)
                {
                    var query = new Dictionary<string, string>
                    {
                        ["origin"] = config.Origin, ["destination"] = destination,
                        ["departure_at"] = month.ToString("yyyy-MM", Culture), ["one_way"] = "false",
                        ["currency"] = "php", ["sorting"] = "price", ["limit"] = "1000",
                        ["page"] = page.ToString(Culture)
                    };
                    try
                    {
                        var response = await GetJsonAsync(
                            "https://api.travelpayouts.com/aviasales/v3/prices_for_dates", query, token);
                        if (response["success"] is not JsonValue success || !success.TryGetValue<bool>(out var ok) ||
                            !ok || response["data"] is not JsonArray results)
                            throw new ProviderException("API rejected request or returned an invalid response");
                        int invalid = 0;
                        foreach (var item in results)
                        {
                            try
                            {
                                var candidate = Flights.ParseCandidate(item, config, today, now);
                                if (candidate is not null && (!candidates.TryGetValue(candidate.Key, out var existing)
                                    || candidate.Price < existing.Price))
                                    candidates[candidate.Key] = candidate;
                            }
                            catch (InvalidDataException)
                            {
                                invalid++;
                            }
                        }
                        if (invalid > 0) errors.Add($"Travelpayouts {destination} {month:yyyy-MM}: {invalid} invalid results");
                        if (results.Count < 1000) break;
                        if (page == 10) errors.Add($"Travelpayouts {destination} {month:yyyy-MM}: pagination limit reached");
                    }
                    catch (ProviderException ex)
                    {
                        errors.Add($"Travelpayouts {destination} {month:yyyy-MM}: {ex.Message}");
                        break;
                    }
                }
            }
            month = month.AddMonths(1);
        }
        return (candidates.Values.ToList(), errors);
    }

    private async Task<JsonObject> SearchAsync(string apiKey, DateTimeOffset now,
        Dictionary<string, string> parameters)
    {
        if (!state.ReserveSearch(DateOnly.FromDateTime(now.DateTime), config.DailySearchLimit,
                config.MonthlySearchLimit))
            throw new QuotaException("SerpApi daily, calendar-month or rolling 31-day request cap reached");
        var query = new Dictionary<string, string>
        {
            ["engine"] = "google_flights", ["api_key"] = apiKey, ["type"] = "1",
            ["currency"] = "PHP", ["gl"] = "ph", ["hl"] = "en", ["travel_class"] = "1",
            ["adults"] = "1", ["sort_by"] = "2"
        };
        foreach (var (key, value) in parameters) query[key] = value;
        var result = await GetJsonAsync("https://serpapi.com/search", query);
        if (result.ContainsKey("error"))
            throw new ProviderException("SerpApi rejected the search; check account and quota");
        return result;
    }

    private static IEnumerable<JsonObject> FlightResults(JsonObject response)
    {
        if (!response.ContainsKey("best_flights") && !response.ContainsKey("other_flights"))
            throw new ProviderException("SerpApi returned no flight lists; search result is incomplete");
        var results = new List<JsonObject>();
        foreach (string key in new[] { "best_flights", "other_flights" })
        {
            if (!response.ContainsKey(key)) continue;
            if (response[key] is not JsonArray flights || flights.Any(item => item is not JsonObject))
                throw new ProviderException($"SerpApi returned invalid {key}");
            results.AddRange(flights.Cast<JsonObject>());
        }
        return results;
    }

    private static string? Token(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var token) && !string.IsNullOrEmpty(token)
            ? token : null;

    public async Task<List<Verified>> VerifyAsync(Candidate candidate, string apiKey, DateTimeOffset now)
    {
        var query = new Dictionary<string, string>
        {
            ["departure_id"] = config.Origin, ["arrival_id"] = candidate.Destination,
            ["outbound_date"] = candidate.Departure.ToString("yyyy-MM-dd", Culture),
            ["return_date"] = candidate.Returning.ToString("yyyy-MM-dd", Culture)
        };
        var departures = FlightResults(await SearchAsync(apiKey, now, query));
        var results = new List<Verified>();
        foreach (var outbound in departures)
        {
            var departureToken = Token(outbound["departure_token"]);
            if (departureToken is null) continue;
            var returns = FlightResults(await SearchAsync(apiKey, now,
                new Dictionary<string, string>(query) { ["departure_token"] = departureToken }));
            foreach (var inbound in returns)
            {
                var bookingToken = Token(inbound["booking_token"]);
                if (bookingToken is null) continue;
                var booking = await SearchAsync(apiKey, now,
                    new Dictionary<string, string>(query) { ["booking_token"] = bookingToken });
                if (booking["selected_flights"] is not JsonArray selected || selected.Count != 2 ||
                    selected.Any(x => x is not JsonObject) || booking["booking_options"] is not JsonArray options)
                    throw new ProviderException("SerpApi booking response lacks selected flights or booking options");
                foreach (var option in options)
                {
                    if (option is not JsonObject item)
                        throw new ProviderException("SerpApi returned an invalid booking option");
                    if (item["together"] is not JsonObject together || together["price"] is null) continue;
                    try
                    {
                        var offer = Flights.ValidateRoundTrip(candidate, selected[0], selected[1],
                            together["price"], config, now);
                        if (offer is not null) results.Add(offer);
                    }
                    catch (InvalidDataException ex)
                    {
                        throw new ProviderException($"Invalid verification itinerary: {ex.Message}");
                    }
                }
                break;
            }
            break;
        }
        return results;
    }
}
