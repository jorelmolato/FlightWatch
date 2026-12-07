using System.Net;
using System.Text.Json;
using FlightWatch;
using FlightWatch.Web;
using Microsoft.AspNetCore.DataProtection;

if (args.Length != 0 && (args.Length != 2 || args[0] != "--config"))
{
    Console.Error.WriteLine("Usage: FlightWatch.Web [--config <config.json>]");
    return 1;
}

var vaultUri = AzureHosting.KeyVaultUri(Environment.GetEnvironmentVariable(AzureHosting.KeyVaultUriSetting));
Configuration config;
(string DiscoveryToken, string? SearchKey) credentials;
try
{
    if (vaultUri is null)
    {
        string path = Configuration.ResolvePath(args.Length == 0 ? null : args[1],
            Directory.GetCurrentDirectory(), AppContext.BaseDirectory);
        config = Configuration.Load(path, searchOnly: true);
        credentials = Secrets.ForSearch(config);
    }
    else
    {
        config = Configuration.Load(Path.Combine(AppContext.BaseDirectory, "config.azure.json"), searchOnly: true);
        credentials = await AzureHosting.LoadCredentialsAsync(AzureHosting.CreateClient(vaultUri));
    }
}
catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or ArgumentException
                           or Azure.RequestFailedException or Azure.Identity.CredentialUnavailableException
                           or Azure.Identity.AuthenticationFailedException)
{
    Console.Error.WriteLine($"FlightWatch.Web configuration error: {ex.GetType().Name}: {ex.Message}");
    return 1;
}

var builder = WebApplication.CreateBuilder();
if (vaultUri is null) builder.WebHost.UseUrls("http://127.0.0.1:5088");
builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
builder.Services.AddRazorPages();
builder.Services.AddSingleton(config);
builder.Services.AddSingleton(_ => new State(":memory:"));
builder.Services.AddSingleton(_ => new HttpClient { Timeout = TimeSpan.FromSeconds(30) });
builder.Services.AddSingleton<OneWaySearch>();
builder.Services.AddSingleton<Func<Configuration, Providers>>(serviceProvider => searchConfig =>
{
    var logger = serviceProvider.GetRequiredService<ILogger<Providers>>();
    var requestLog = new RequestLog((_, _) => logger.LogInformation("A flight-provider request finished."));
    var failureLog = new SerpApiFailureLog((_, _) =>
        logger.LogWarning("A SerpApi request failed; response details are not stored."));
    return new Providers(serviceProvider.GetRequiredService<HttpClient>(), searchConfig,
        serviceProvider.GetRequiredService<State>(), requestLog, failureLog);
});
builder.Services.AddSingleton(serviceProvider => new FlightSearchService(config,
    serviceProvider.GetRequiredService<State>(), serviceProvider.GetRequiredService<Func<Configuration, Providers>>(),
    credentials.DiscoveryToken, credentials.SearchKey, serviceProvider.GetRequiredService<OneWaySearch>()));

var app = builder.Build();
bool azure = vaultUri is not null;
app.Use(async (context, next) =>
{
    // Local mode: loopback only. Azure mode: App Service authentication must have signed the caller in;
    // the platform strips this header from client requests when authentication is enabled.
    bool allowed = azure
        ? !string.IsNullOrEmpty(context.Request.Headers[AzureHosting.PrincipalHeader])
        : IPAddress.IsLoopback(context.Connection.RemoteIpAddress ?? IPAddress.None) &&
          context.Request.Host.Host is "localhost" or "127.0.0.1";
    if (!allowed)
    {
        context.Response.StatusCode = azure ? StatusCodes.Status401Unauthorized : StatusCodes.Status400BadRequest;
        return;
    }
    context.Response.Headers.CacheControl = "no-store";
    context.Response.Headers.ContentSecurityPolicy =
        "default-src 'none'; script-src 'self'; style-src 'unsafe-inline'; form-action 'self'; base-uri 'none'; frame-ancestors 'none'";
    context.Response.Headers.XContentTypeOptions = "nosniff";
    await next();
});
app.UseStaticFiles();
app.UseRouting();
app.MapRazorPages();
await app.RunAsync();
return 0;
