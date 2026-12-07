using System.Globalization;
using System.Text;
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
        message.Body = new TextPart("plain") { Text = body };
        using var client = new SmtpClient { Timeout = 30000 };
        var security = config.SmtpSecurity == "ssl" ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTls;
        await client.ConnectAsync(config.SmtpHost, config.SmtpPort, security);
        await client.AuthenticateAsync(credentials.SmtpUsername, credentials.SmtpPassword);
        await client.SendAsync(message);
        await client.DisconnectAsync(true);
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
            await email.SendAsync(config, credentials, Digest(config.Origin, verified, unverified, errors));
            state.MarkSent(verified.Select(o => (o.Key, o.Price))
                .Concat(unverified.Select(c => ($"cached:{c.Key}", c.Price))), now);
            Console.WriteLine($"Digest accepted by SMTP: {verified.Count} checked offer(s), " +
                              $"{unverified.Count} cached lead(s), {errors.Count} warning(s).");
        }
        else Console.WriteLine("No new matching leads or search warnings.");
        return errors.Count > 0 ? 1 : 0;
    }

    public static string Digest(string origin, IReadOnlyList<Verified> verified,
        IReadOnlyList<Candidate> unverified, IReadOnlyList<string> errors)
    {
        var body = new StringBuilder();
        body.AppendLine("FlightWatch - fare observations, not bookings");
        body.AppendLine("Prices and availability may change. Checked baggage, travel taxes and other fees may be extra.");
        body.AppendLine().AppendLine("CHECKED ROUND-TRIP OFFERS");
        if (verified.Count == 0) body.AppendLine("None.");
        foreach (var offer in verified)
        {
            var c = offer.Candidate;
            body.AppendLine().AppendLine(FormattableString.Invariant(
                $"{c.Destination}: PHP {offer.Price} (SerpApi; checked {offer.Observed:O})"));
            foreach (var (label, segments) in new[] { ("Outbound", offer.Outbound), ("Return", offer.Inbound) })
            {
                body.AppendLine($"  {label}: {segments.Count - 1} stop(s)");
                foreach (var segment in segments)
                    body.AppendLine($"    {segment.FlightNumber}: {segment.DepartureAirport} {segment.DepartureTime} -> " +
                                    $"{segment.ArrivalAirport} {segment.ArrivalTime}");
            }
            body.AppendLine($"  Search link (cached lead, not necessarily this offer): " +
                            $"{(c.Link.Length == 0 ? "unavailable" : c.Link)}");
        }
        body.AppendLine().AppendLine("UNVERIFIED CACHED LEADS - dates, fare, stay and availability may not match");
        if (unverified.Count == 0) body.AppendLine("None.");
        foreach (var c in unverified)
        {
            body.AppendLine().AppendLine(FormattableString.Invariant(
                $"{origin} -> {c.Destination}: PHP {c.Price}; outbound {c.Departure:yyyy-MM-dd}, return {c.Returning:yyyy-MM-dd}; stops {c.OutboundStops?.ToString(CultureInfo.InvariantCulture) ?? "unknown"}/{c.ReturnStops?.ToString(CultureInfo.InvariantCulture) ?? "unknown"}"));
            body.AppendLine($"  Travelpayouts cached result retrieved {c.Observed:O}; original fare age unknown.");
            body.AppendLine("  Destination arrival date, stay duration, cabin and final fees are unverified.");
            body.AppendLine($"  Search link: {(c.Link.Length == 0 ? "unavailable" : c.Link)}");
        }
        if (errors.Count > 0)
        {
            body.AppendLine().AppendLine("SEARCH WARNINGS");
            foreach (var error in errors) body.AppendLine($"- {error}");
        }
        return body.ToString();
    }
}
