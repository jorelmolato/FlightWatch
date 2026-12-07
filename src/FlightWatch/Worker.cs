using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;

namespace FlightWatch;

public sealed record Credentials(string DiscoveryToken, string? SearchKey, string SmtpUsername,
    string SmtpPassword, string Sender, string Recipient);

public interface IEmailSender
{
    Task SendAsync(Configuration config, Credentials credentials, string body);
}

public sealed class SmtpEmailSender : IEmailSender
{
    public async Task SendAsync(Configuration config, Credentials credentials, string body)
    {
        var message = new MimeMessage();
        message.From.Add(MailboxAddress.Parse(credentials.Sender));
        message.To.Add(MailboxAddress.Parse(credentials.Recipient));
        message.Subject = "FlightWatch: flight leads and search status";
        message.Body = new BodyBuilder { TextBody = body, HtmlBody = FormatHtml(body) }.ToMessageBody();
        using var client = new SmtpClient { Timeout = 30000 };
        var security = config.SmtpSecurity == "ssl" ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTls;
        await client.ConnectAsync(config.SmtpHost, config.SmtpPort, security);
        await client.AuthenticateAsync(credentials.SmtpUsername, credentials.SmtpPassword);
        await client.SendAsync(message);
        await client.DisconnectAsync(true);
    }

    public static string FormatHtml(string body)
    {
        var content = new StringBuilder();
        int position = 0;
        foreach (Match match in Regex.Matches(body, @"https://www\.aviasales\.com/[^\s]+"))
        {
            content.Append(WebUtility.HtmlEncode(body[position..match.Index]));
            string link = WebUtility.HtmlEncode(match.Value);
            content.Append($"<a href=\"{link}\">{link}</a>");
            position = match.Index + match.Length;
        }
        content.Append(WebUtility.HtmlEncode(body[position..]));
        return "<!doctype html><html><body style=\"margin:0;padding:24px;background:#f3f6fa;" +
            "font-family:Arial,sans-serif;color:#17233a\"><div style=\"max-width:720px;margin:auto;" +
            "padding:24px;background:#ffffff;border-radius:12px\"><h1 style=\"margin:0 0 16px;" +
            "color:#174a7e\">FlightWatch</h1><pre style=\"white-space:pre-wrap;overflow-wrap:anywhere;" +
            "font-family:Arial,sans-serif;font-size:14px;line-height:1.55\">" +
            content + "</pre></div></body></html>";
    }
}

public sealed class Worker(Configuration config, State state, Providers providers, IEmailSender email)
{
    public async Task<int> RunAsync(Credentials credentials, DateTimeOffset now)
    {
        var (candidates, errors) = await providers.DiscoverAsync(credentials.DiscoveryToken, now);
        string? apiKey = credentials.SearchKey;
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            apiKey = null;
            errors.Add("SerpApi key missing; all leads remain unverified");
        }
        var ordered = candidates.OrderBy(c => state.CheckedAt(c.Key), StringComparer.Ordinal)
            .ThenBy(c => !config.PriorityDestinations.Contains(c.Destination))
            .ThenBy(c => c.Price).ThenBy(c => c.Departure).ThenBy(c => c.Destination, StringComparer.Ordinal);
        var verified = new List<Verified>();
        var unverified = new List<Candidate>();
        bool quotaExhausted = false;
        foreach (var candidate in ordered)
        {
            var offers = new List<Verified>();
            if (apiKey is not null && !quotaExhausted)
            {
                try
                {
                    offers = await providers.VerifyAsync(candidate, apiKey, now);
                    state.MarkChecked(candidate.Key, now);
                }
                catch (QuotaException ex)
                {
                    quotaExhausted = true;
                    errors.Add(ex.Message);
                }
                catch (ProviderException ex)
                {
                    errors.Add($"SerpApi {candidate.Destination} {candidate.Departure:yyyy-MM-dd}: {ex.Message}");
                    apiKey = null;
                }
            }
            if (offers.Count > 0) verified.AddRange(offers);
            else unverified.Add(candidate);
        }

        verified = verified.Where(o => state.ShouldAlert(o.Key, o.Price, now, config)).ToList();
        unverified = unverified.Where(c => state.ShouldAlert($"cached:{c.Key}", c.Price, now, config)).ToList();
        if (verified.Count > 0 || unverified.Count > 0 || errors.Count > 0)
        {
            await email.SendAsync(config, credentials,
                Digest(config.Origin, verified, unverified, errors, config.DestinationCountries));
            state.MarkSent(verified.Select(o => (o.Key, o.Price))
                .Concat(unverified.Select(c => ($"cached:{c.Key}", c.Price))), now);
            Console.WriteLine($"Digest accepted by SMTP: {verified.Count} checked offer(s), " +
                              $"{unverified.Count} cached lead(s), {errors.Count} warning(s).");
        }
        else Console.WriteLine("No new matching leads or search warnings.");
        return errors.Count > 0 ? 1 : 0;
    }

    public static string Digest(string origin, IReadOnlyList<Verified> verified,
        IReadOnlyList<Candidate> unverified, IReadOnlyList<string> errors,
        IReadOnlyDictionary<string, string> countries)
    {
        var body = new StringBuilder();
        body.AppendLine("YOUR FLIGHT DEALS");
        body.AppendLine($"{verified.Count} checked offer(s) | {unverified.Count} unverified lead(s) | {errors.Count} warning(s)");
        body.AppendLine("Prices are observations, not bookings; availability may change.");
        body.AppendLine("Checked baggage, travel taxes and other fees may be extra.");

        string Country(Candidate candidate) =>
            countries.TryGetValue(candidate.Destination, out var country) ? country : "Other destinations";
        var entries = verified.Select(offer => (Candidate: offer.Candidate, Offer: (Verified?)offer))
            .Concat(unverified.Select(candidate => (Candidate: candidate, Offer: (Verified?)null)))
            .OrderBy(entry => Country(entry.Candidate), StringComparer.OrdinalIgnoreCase)
            .ThenBy(entry => entry.Candidate.Departure)
            .ThenBy(entry => entry.Candidate.Destination, StringComparer.Ordinal)
            .ThenBy(entry => entry.Candidate.Returning)
            .ThenBy(entry => entry.Offer?.Price ?? entry.Candidate.Price);
        string? currentCountry = null;
        foreach (var (candidate, offer) in entries)
        {
            string country = Country(candidate);
            if (!string.Equals(country, currentCountry, StringComparison.OrdinalIgnoreCase))
            {
                body.AppendLine().AppendLine($"--- {country.ToUpperInvariant()} ---");
                currentCountry = country;
            }
            string price = (offer?.Price ?? candidate.Price).ToString("#,##0.##", CultureInfo.InvariantCulture);
            body.AppendLine().AppendLine($"{origin} -> {candidate.Destination}  |  PHP {price}");
            body.AppendLine(FormattableString.Invariant(
                $"  Depart: {candidate.Departure:yyyy-MM-dd}  |  Return: {candidate.Returning:yyyy-MM-dd}"));
            if (offer is not null)
            {
                body.AppendLine($"  CHECKED ROUND-TRIP OFFER (SerpApi; checked {offer.Observed:O})");
                foreach (var (label, segments) in new[] { ("Outbound", offer.Outbound), ("Return", offer.Inbound) })
                {
                    body.AppendLine($"  {label}: {segments.Count - 1} stop(s)");
                    foreach (var segment in segments)
                        body.AppendLine($"    {segment.FlightNumber}: {segment.DepartureAirport} {segment.DepartureTime} -> " +
                                        $"{segment.ArrivalAirport} {segment.ArrivalTime}");
                }
                body.AppendLine("  Search link is for the cached lead, not necessarily this offer.");
            }
            else
            {
                body.AppendLine("  UNVERIFIED CACHED LEADS - dates, fare, stay and availability may not match.");
                body.AppendLine($"  Stops: {candidate.OutboundStops?.ToString(CultureInfo.InvariantCulture) ?? "unknown"} outbound / " +
                                $"{candidate.ReturnStops?.ToString(CultureInfo.InvariantCulture) ?? "unknown"} return");
                body.AppendLine($"  Travelpayouts result retrieved {candidate.Observed:O}; original fare age unknown.");
                body.AppendLine("  Destination arrival date, stay duration, cabin and final fees are unverified.");
            }
            body.AppendLine($"  Search link: {(candidate.Link.Length == 0 ? "unavailable" : candidate.Link)}");
        }
        if (verified.Count == 0 && unverified.Count == 0) body.AppendLine().AppendLine("No new matching leads.");
        if (errors.Count > 0)
        {
            body.AppendLine().AppendLine("SEARCH WARNINGS");
            foreach (var error in errors) body.AppendLine($"- {error}");
        }
        return body.ToString();
    }
}
