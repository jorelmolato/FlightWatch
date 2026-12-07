using System.Globalization;
using System.Text.Json.Nodes;

namespace FlightWatch;

public sealed record Candidate(
    string Destination, DateOnly Departure, DateOnly Returning, decimal Price,
    int? OutboundStops, int? ReturnStops, string Link, DateTimeOffset Observed)
{
    public string Key => $"{Destination}:{Departure:yyyy-MM-dd}:{Returning:yyyy-MM-dd}";
}

public sealed record Segment(string FlightNumber, string DepartureAirport, string DepartureTime,
    string ArrivalAirport, string ArrivalTime);

public sealed record Verified(Candidate Candidate, decimal Price, IReadOnlyList<Segment> Outbound,
    IReadOnlyList<Segment> Inbound, DateTimeOffset Observed)
{
    public string Key => $"verified:{Candidate.Key}:" +
        string.Join("|", Outbound.Concat(Inbound).Select(s => $"{s.FlightNumber}:{s.DepartureTime}"));
}

public static class Flights
{
    private static readonly CultureInfo Culture = CultureInfo.InvariantCulture;

    private static string Text(JsonNode? node, string field) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrEmpty(text)
            ? text : throw new InvalidDataException($"Invalid or missing {field}.");

    private static int? Stops(JsonNode? node, string field)
    {
        if (node is null) return null;
        if (node is JsonValue value && value.TryGetValue<int>(out int count) && count >= 0) return count;
        throw new InvalidDataException($"Invalid {field}.");
    }

    private static decimal Price(JsonNode? node)
    {
        if (node is not JsonValue value || !decimal.TryParse(value.ToString(), NumberStyles.Number,
                Culture, out var price) || price < 0)
            throw new InvalidDataException("Invalid price.");
        return price;
    }

    private static DateOnly LocalDate(string text)
    {
        if (text.Length < 10 || !DateOnly.TryParseExact(text[..10], "yyyy-MM-dd", Culture,
                DateTimeStyles.None, out var date))
            throw new InvalidDataException("Invalid local flight date.");
        return date;
    }

    public static Candidate? ParseCandidate(JsonNode? node, Configuration config, DateOnly today,
        DateTimeOffset observed)
    {
        if (node is not JsonObject data) throw new InvalidDataException("Invalid discovery result.");
        var destination = Text(data["destination_airport"], "destination_airport");
        if (Text(data["origin_airport"], "origin_airport") != config.Origin ||
            !config.Destinations.Contains(destination)) return null;
        var departure = LocalDate(Text(data["departure_at"], "departure_at"));
        var returning = LocalDate(Text(data["return_at"], "return_at"));
        var price = Price(data["price"]);
        if (data["currency"] is not null &&
            !Text(data["currency"], "currency").Equals("PHP", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Discovery returned a non-PHP price.");
        if (departure < today || departure > today.AddMonths(config.MonthsAhead) ||
            returning <= departure || price > config.MaximumPhp) return null;
        var outboundStops = Stops(data["transfers"], "transfers");
        var returnStops = Stops(data["return_transfers"], "return_transfers");
        if (outboundStops > config.MaxStops || returnStops > config.MaxStops) return null;
        var link = data["link"] is null ? "" :
            data["link"] is JsonValue linkValue && linkValue.TryGetValue<string>(out var text)
                ? text : throw new InvalidDataException("Invalid discovery link.");
        if (link.Length > 0)
        {
            if (!Uri.TryCreate(new Uri("https://www.aviasales.com"), link, out var uri) ||
                uri.Scheme != Uri.UriSchemeHttps || uri.Host != "www.aviasales.com")
                throw new InvalidDataException("Unexpected discovery link host.");
            link = uri.ToString();
        }
        return new Candidate(destination, departure, returning, price, outboundStops, returnStops, link, observed);
    }

    public static Verified? ValidateRoundTrip(Candidate candidate, JsonNode? outbound, JsonNode? inbound,
        JsonNode? priceNode, Configuration config, DateTimeOffset observed)
    {
        if (outbound is not JsonObject outObject || inbound is not JsonObject backObject)
            throw new InvalidDataException("Invalid selected itinerary.");
        if (backObject["type"] is null || Text(backObject["type"], "type") != "Round trip") return null;
        var outSegments = ParseSegments(outObject["flights"]);
        var backSegments = ParseSegments(backObject["flights"]);
        if (!ValidLeg(outSegments, config.Origin, candidate.Destination, config.MaxStops) ||
            !ValidLeg(backSegments, candidate.Destination, config.Origin, config.MaxStops)) return null;
        var arrival = LocalDate(outSegments[^1].ArrivalTime);
        var returnDate = LocalDate(backSegments[0].DepartureTime);
        if (LocalDate(outSegments[0].DepartureTime) != candidate.Departure || returnDate != candidate.Returning)
            return null;
        int stay = returnDate.DayNumber - arrival.DayNumber;
        var price = Price(priceNode);
        if (stay < config.MinimumStayDays || stay > config.MaximumStayDays || price > config.MaximumPhp)
            return null;
        return new Verified(candidate, price, outSegments, backSegments, observed);
    }

    private static List<Segment> ParseSegments(JsonNode? node)
    {
        if (node is not JsonArray array) throw new InvalidDataException("Invalid flight segments.");
        var result = new List<Segment>();
        foreach (var item in array)
        {
            if (item is not JsonObject segment || segment["departure_airport"] is not JsonObject departure ||
                segment["arrival_airport"] is not JsonObject arrival)
                throw new InvalidDataException("Invalid flight segment.");
            if (!Text(segment["travel_class"], "travel_class").Equals("Economy", StringComparison.OrdinalIgnoreCase))
                return [];
            var departureTime = Text(departure["time"], "departure time");
            var arrivalTime = Text(arrival["time"], "arrival time");
            if (!DateTime.TryParse(departureTime, Culture, DateTimeStyles.None, out _) ||
                !DateTime.TryParse(arrivalTime, Culture, DateTimeStyles.None, out _))
                throw new InvalidDataException("Invalid flight time.");
            result.Add(new Segment(Text(segment["flight_number"], "flight_number"),
                Text(departure["id"], "departure airport"), departureTime,
                Text(arrival["id"], "arrival airport"), arrivalTime));
        }
        return result;
    }

    private static bool ValidLeg(List<Segment> segments, string origin, string destination, int maxStops)
    {
        if (segments.Count == 0 || segments.Count - 1 > maxStops ||
            segments[0].DepartureAirport != origin || segments[^1].ArrivalAirport != destination)
            return false;
        return segments.Zip(segments.Skip(1), (first, next) => first.ArrivalAirport == next.DepartureAirport)
            .All(connected => connected);
    }
}
