using FlightWatch;

namespace FlightWatch.Web;

public sealed record FlightSearchResult(
    IReadOnlyList<Verified> Offers, IReadOnlyList<Candidate> CachedLeads,
    int UnverifiedCount, IReadOnlyList<string> Warnings, IReadOnlyList<OneWayLeg>? OneWayLegs = null);

public sealed record SearchOptions(string Origin, int MaximumPhp, DateOnly From, DateOnly To, bool UseSerpApi,
    bool SeparateOneWay = false, int PerLegMaximumPhp = 5000, string? Country = null)
{
    public string? ValidationError(DateOnly today, Configuration? config = null)
    {
        if (!string.IsNullOrEmpty(Country) && config is not null && !config.CountryNames().Contains(Country, StringComparer.OrdinalIgnoreCase))
            return "Choose a destination country from the list.";
        if (Origin is not { Length: 3 } || Origin.Any(c => c is < 'A' or > 'Z'))
            return "Departure airport must be a three-letter airport code.";
        if (!SeparateOneWay && MaximumPhp <= 0) return "Round-trip budget must be greater than zero.";
        if (SeparateOneWay && PerLegMaximumPhp <= 0) return "The one-way budget must be greater than zero.";
        if (From < today || To < From) return "Choose a departure window starting today or later, with the end on or after the start.";
        if (To > today.AddMonths(24)) return "The departure window cannot extend more than 24 months from today.";
        return null;
    }
}

public static class DestinationFilter
{
    public const string Other = "Other destinations";

    public static string CountryOf(this Configuration config, string airport) =>
        config.DestinationCountries.TryGetValue(airport, out var country) ? country : Other;

    public static IReadOnlyList<string> CountryNames(this Configuration config) =>
        config.Destinations.Select(config.CountryOf).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    public static List<string> DestinationsIn(this Configuration config, string? country) =>
        string.IsNullOrEmpty(country)
            ? config.Destinations.ToList()
            : config.Destinations.Where(d => string.Equals(config.CountryOf(d), country, StringComparison.OrdinalIgnoreCase)).ToList();
}

public sealed class SearchInProgressException() : Exception("A search is already in progress.");

public sealed class FlightSearchService(
    Configuration config, State state, Func<Configuration, Providers> providerFactory, string discoveryToken, string? searchKey,
    OneWaySearch? oneWaySearch = null)
{
    private readonly SemaphoreSlim gate = new(1, 1);
    public Configuration Config => config;

    public SearchOptions Defaults(DateOnly today) => new(config.Origin, config.MaximumPhp, today,
        today.AddMonths(Math.Min(config.MonthsAhead, 24)), true);

    public async Task<FlightSearchResult> SearchAsync(SearchOptions options, DateTimeOffset now)
    {
        var today = DateOnly.FromDateTime(now.DateTime);
        var validationError =         options.ValidationError(today, config);
        if (validationError is not null) throw new ArgumentException(validationError, nameof(options));
        if (!await gate.WaitAsync(0)) throw new SearchInProgressException();
        try
        {
            if (options.SeparateOneWay)
            {
                if (oneWaySearch is null) throw new InvalidOperationException("One-way search is not configured.");
                return await oneWaySearch.SearchAsync(options, discoveryToken, searchKey, now);
            }
            int monthsAhead = (options.To.Year - today.Year) * 12 + options.To.Month - today.Month;
            if (today.AddMonths(monthsAhead) < options.To) monthsAhead++;
            var searchConfig = new Configuration
            {
                Origin = options.Origin, Destinations = config.DestinationsIn(options.Country).ToArray(),
                PriorityDestinations = config.PriorityDestinations, DestinationCountries = config.DestinationCountries,
                MaximumPhp = options.MaximumPhp, MonthsAhead = Math.Max(1, monthsAhead),
                MinimumStayDays = config.MinimumStayDays, MaximumStayDays = config.MaximumStayDays,
                MaxStops = config.MaxStops, DailySearchLimit = config.DailySearchLimit,
                MonthlySearchLimit = config.MonthlySearchLimit, DevelopmentMode = config.DevelopmentMode
            };
            var providers = providerFactory(searchConfig);
            var (discovered, warnings) = await providers.DiscoverAsync(discoveryToken, now);
            var candidates = discovered.Where(c => c.Departure >= options.From && c.Departure <= options.To).ToList();
            if (!options.UseSerpApi)
                return new FlightSearchResult([], candidates, candidates.Count, warnings);
            var verified = new List<Verified>();
            int verifiedCandidates = 0;
            if (string.IsNullOrWhiteSpace(searchKey))
                warnings.Add("SerpApi key missing; cached leads cannot be verified.");
            else
            {
                var ordered = candidates.OrderBy(c => state.CheckedAt(c.Key), StringComparer.Ordinal)
                    .ThenBy(c => !config.PriorityDestinations.Contains(c.Destination))
                    .ThenBy(c => c.Price).ThenBy(c => c.Departure).ThenBy(c => c.Destination, StringComparer.Ordinal);
                foreach (var candidate in ordered)
                {
                    try
                    {
                        var offers = await providers.VerifyAsync(candidate, searchKey, now);
                        state.MarkChecked(candidate.Key, now);
                        if (offers.Count > 0) verifiedCandidates++;
                        verified.AddRange(offers);
                    }
                    catch (QuotaException ex)
                    {
                        warnings.Add(ex.Message);
                        break;
                    }
                    catch (ProviderException ex)
                    {
                        warnings.Add($"SerpApi {candidate.Destination} {candidate.Departure:yyyy-MM-dd}: {ex.Message}");
                        break;
                    }
                }
            }
            var offersByItinerary = verified.GroupBy(offer => offer.Key, StringComparer.Ordinal)
                .Select(group => group.OrderBy(offer => offer.Price).First()).ToList();
            return new FlightSearchResult(offersByItinerary, [], candidates.Count - verifiedCandidates, warnings);
        }
        finally
        {
            gate.Release();
        }
    }
}
