using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Data.Sqlite;
using System.Text.Json;
using System.ComponentModel.DataAnnotations;

namespace FlightWatch.Web.Pages;

public sealed class IndexModel(FlightSearchService search, ILogger<IndexModel> logger) : PageModel
{
    public FlightWatch.Configuration Config => search.Config;
    public FlightSearchResult? Results { get; private set; }
    public string? Error { get; private set; }

    public static string TripLength(Candidate candidate)
    {
        int days = candidate.Returning.DayNumber - candidate.Departure.DayNumber;
        return $"{days} {(days == 1 ? "day" : "days")}";
    }

    [BindProperty, Required, RegularExpression(@"[A-Za-z]{3}", ErrorMessage = "Departure airport must be a three-letter airport code.")]
    public string Origin { get; set; } = "";
    [BindProperty]
    public int? MaximumPhp { get; set; }
    [BindProperty, Required]
    public DateOnly? From { get; set; }
    [BindProperty, Required]
    public DateOnly? To { get; set; }
    [BindProperty]
    public bool UseSerpApi { get; set; }
    [BindProperty]
    public bool SeparateOneWay { get; set; }
    [BindProperty]
    public int? PerLegMaximumPhp { get; set; }

    [BindProperty]
    public string? Country { get; set; }

    public void OnGet()
    {
        var defaults = search.Defaults(DateOnly.FromDateTime(DateTime.Now));
        Origin = defaults.Origin;
        MaximumPhp = defaults.MaximumPhp;
        From = defaults.From;
        To = defaults.To;
        UseSerpApi = false;
        SeparateOneWay = defaults.SeparateOneWay;
        PerLegMaximumPhp = defaults.PerLegMaximumPhp;
    }

    public async Task<IActionResult> OnPostAsync()
    {
        ModelState.Remove(SeparateOneWay ? nameof(MaximumPhp) : nameof(PerLegMaximumPhp));
        if (!ModelState.IsValid) return Page();
        var now = DateTimeOffset.Now;
        var options = new SearchOptions(Origin.ToUpperInvariant(), MaximumPhp.GetValueOrDefault(), From!.Value, To!.Value,
            UseSerpApi, SeparateOneWay,             PerLegMaximumPhp.GetValueOrDefault(), Country);
                    var validationError = options.ValidationError(DateOnly.FromDateTime(now.DateTime), Config);
        if (validationError is not null)
        {
            ModelState.AddModelError(string.Empty, validationError);
            return Page();
        }
        try
        {
            Results = await search.SearchAsync(options, now);
        }
        catch (SearchInProgressException)
        {
            Error = "A search is already running. Please wait for it to finish.";
        }
        catch (Exception ex) when (ex is IOException or SqliteException or HttpRequestException or
                                   JsonException or UnauthorizedAccessException or OperationCanceledException)
        {
            logger.LogError("Flight search failed with {ErrorType}.", ex.GetType().Name);
            Error = "The search could not be completed. Check the application console and try again.";
        }
        return Page();
    }
}
