using System.Text.Json.Nodes;
using System.Text;
using System.Globalization;

namespace FlightWatch;

public sealed class RequestLog(Action<string, string> save)
{
    public RequestLog(TextWriter writer) : this((_, content) =>
    {
        writer.Write(content);
        writer.Flush();
    }) { }

    public static RequestLog InDirectory(string directory) =>
        new((name, content) => SaveFile(directory, name, content));

    internal static void SaveFile(string directory, string name, string content)
    {
        using var file = new FileStream(Path.Combine(directory, name), FileMode.CreateNew, FileAccess.Write);
        using var writer = new StreamWriter(file, new UTF8Encoding(false));
        writer.Write(content);
    }

    private static readonly string[] QueryFields =
    [
        "origin", "destination", "departure_at", "one_way", "currency", "sorting", "limit", "page",
        "departure_id", "arrival_id", "outbound_date", "return_date", "type", "travel_class", "adults"
    ];

    public void Write(string url, IReadOnlyDictionary<string, string> query, string status, JsonObject? data)
    {
        using var writer = new StringWriter(CultureInfo.InvariantCulture);
        writer.WriteLine($"[{DateTimeOffset.Now:O}] {new Uri(url).Host} {new Uri(url).AbsolutePath}");
        writer.WriteLine($"  Status: {status}");
        foreach (var key in QueryFields)
            if (query.TryGetValue(key, out var value)) writer.WriteLine($"  {key}: {Safe(value)}");
        if (query.ContainsKey("departure_token")) writer.WriteLine("  Search stage: return flights");
        else if (query.ContainsKey("booking_token")) writer.WriteLine("  Search stage: booking options");
        else if (query.ContainsKey("engine")) writer.WriteLine("  Search stage: outbound flights");

        if (data is not null)
        {
            if (data["success"] is JsonValue success) writer.WriteLine($"  Provider success: {Safe(success.ToString())}");
            if (data.ContainsKey("error")) writer.WriteLine("  Provider reported an error (details omitted).");
            WriteItems(writer, data["data"], "Cached fares", Fare);
            WriteItems(writer, data["best_flights"], "Best flights", Flight);
            WriteItems(writer, data["other_flights"], "Other flights", Flight);
            WriteItems(writer, data["selected_flights"], "Selected flights", Flight);
            WriteItems(writer, data["booking_options"], "Booking options", Booking);
        }
        writer.WriteLine();
        string timestamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd_HHmmss_fffffff", CultureInfo.InvariantCulture);
        save($"flightwatch_request_{timestamp}.log", writer.ToString());
    }

    private static void WriteItems(TextWriter writer, JsonNode? node, string label, Action<TextWriter, JsonObject> write)
    {
        if (node is not JsonArray items) return;
        writer.WriteLine($"  {label}: {items.Count}");
        foreach (var item in items)
        {
            if (item is JsonObject entry) write(writer, entry);
            else writer.WriteLine("    Unrecognized result");
        }
    }

    private static void Field(TextWriter writer, JsonObject item, string key, string label, string indent = "    ")
    {
        if (item[key] is JsonValue value)
            writer.WriteLine($"{indent}{label}: {Safe(value.ToString())}");
    }

    private static void Fare(TextWriter writer, JsonObject item)
    {
        writer.WriteLine("    Cached fare:");
        foreach (var (key, label) in new[]
        {
            ("origin_airport", "Origin"), ("destination_airport", "Destination"), ("departure_at", "Departure"),
            ("return_at", "Return departure"), ("price", "Price"), ("currency", "Currency"),
            ("airline", "Airline"), ("flight_number", "Flight"), ("transfers", "Outbound stops"),
            ("return_transfers", "Return stops"), ("duration", "Duration (minutes)")
        }) Field(writer, item, key, label, "      ");
    }

    private static void Flight(TextWriter writer, JsonObject item)
    {
        writer.WriteLine("    Itinerary:");
        Field(writer, item, "type", "Trip type", "      ");
        Field(writer, item, "price", "Price", "      ");
        Field(writer, item, "total_duration", "Duration (minutes)", "      ");
        WriteItems(writer, item["flights"], "Segments", Segment);
    }

    private static void Segment(TextWriter writer, JsonObject item)
    {
        writer.WriteLine("    Segment:");
        foreach (var (key, label) in new[]
        {
            ("flight_number", "Flight"), ("airline", "Airline"), ("travel_class", "Cabin"),
            ("duration", "Duration (minutes)")
        }) Field(writer, item, key, label, "      ");
        foreach (var (key, label) in new[] { ("departure_airport", "Departure"), ("arrival_airport", "Arrival") })
        {
            if (item[key] is not JsonObject airport) continue;
            Field(writer, airport, "id", $"{label} airport", "      ");
            Field(writer, airport, "time", $"{label} time", "      ");
        }
    }

    private static void Booking(TextWriter writer, JsonObject item)
    {
        writer.WriteLine("    Booking option:");
        if (item["together"] is JsonObject together)
        {
            Field(writer, together, "book_with", "Seller", "      ");
            Field(writer, together, "option_title", "Fare", "      ");
            Field(writer, together, "price", "Together price", "      ");
        }
        else if (item.ContainsKey("separate"))
            writer.WriteLine("      Separate-ticket option");
    }

    private static string Safe(string value) =>
        string.Concat(value.Select(c => char.IsControl(c) ? ' ' : c));
}
