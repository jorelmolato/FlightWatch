using Azure;
using Azure.Identity;
using Azure.Security.KeyVault.Secrets;

namespace FlightWatch.Web;

public static class AzureHosting
{
    public const string KeyVaultUriSetting = "FLIGHTWATCH_KEY_VAULT_URI";
    public const string PrincipalHeader = "X-MS-CLIENT-PRINCIPAL-ID";
    public const string TravelpayoutsSecret = "travelpayouts-token";
    public const string SerpApiSecret = "serpapi-key";

    public static Uri? KeyVaultUri(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null
        : Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
            ? uri : throw new InvalidDataException($"{KeyVaultUriSetting} must be an https URL.");

    public static async Task<(string DiscoveryToken, string? SearchKey)> LoadCredentialsAsync(SecretClient client)
    {
        var token = await GetAsync(client, TravelpayoutsSecret)
            ?? throw new InvalidDataException($"Key Vault secret {TravelpayoutsSecret} is missing or empty.");
        return (token, await GetAsync(client, SerpApiSecret));
    }

    public static SecretClient CreateClient(Uri vaultUri) => new(vaultUri, new DefaultAzureCredential());

    private static async Task<string?> GetAsync(SecretClient client, string name)
    {
        try
        {
            var value = (await client.GetSecretAsync(name)).Value.Value;
            return string.IsNullOrWhiteSpace(value) ? null : value;
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            return null;
        }
    }
}
