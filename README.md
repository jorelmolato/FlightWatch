# FlightWatch

A local, one-shot C# worker that looks for flight leads and emails a digest. It does not book flights. It targets .NET 10 and uses MailKit for SMTP and SQLite for local state.

The previous Python implementation remains in `flightwatch` and `tests` for reference. It requires the older environment-variable configuration; it cannot use the C# credential fields below. Both versions use the same SQLite schema. Do not run them concurrently or use separate databases for the same SerpApi account: that can bypass the local request limits.

Open `FlightWatch.sln` in Visual Studio to edit the worker and tests together.

## Browse flights locally

`FlightWatch.Web` is a separate, local-only website for searching on demand instead of receiving email. It uses `config.json` for default search parameters and flight-provider credentials, but does not require SMTP credentials or database/alert settings. Change the departure airport, budget and inclusive departure date window for each search without changing the worker's configuration. Dates must start today or later and end within 24 months. Pick **All countries** or a single **Destination country** from the dropdown (it applies to both trip types); stay length and stops remain configured in `config.json`.

**Verify with SerpApi** starts unchecked, so no SerpApi requests are made and Travelpayouts cached leads are shown instead. Those leads are unverified: availability and prices may be stale, and cabin, actual stay and stops may not meet your filters. Check the box to verify offers; round-trip leads that cannot be verified are counted but not displayed.

Choose **One-way legs** to find individual outbound and return-direction flights departing within the selected date window, each strictly below the adjustable per-leg PHP budget (default PHP 5,000). Results are grouped into outbound and inbound containers. No matching opposite leg or stay-length range is required. The round-trip budget does not apply. Verification uses one-way search prices, not booking quotes, and makes at most 20 SerpApi requests per search including retries, even in development mode. With verification off, cached leads may be stale and their cabin and stops are not confirmed. Each leg is independent, not a protected round trip.

Select **Save to compare** on round trips or one-way legs to keep their prices and details in the floating comparison panel, which stays accessible while scrolling. Use **Compare flights** to open or close it, and remove flights when finished. The list is stored only in your browser, survives searches and restarts, and does not sync across browsers or devices. Saved prices are snapshots, not live updates or bookings; clearing browser site data removes them.

Run it from the solution directory:

```powershell
dotnet run --project src\FlightWatch.Web\FlightWatch.Web.csproj
```

Open `http://127.0.0.1:5088` and select **Search flights**. In Visual Studio, set `FlightWatch.Web` as the startup project. To use a different config, append `-- --config <path>` to the command. Searches can take several minutes and can use multiple SerpApi requests. The search overlay blocks page controls while the request runs; its animated progress bar does not indicate how much time remains.

On a supported browser, install the HTTPS website using the browser's install or add-to-home-screen option. The app icon also works as a browser tab icon. Searching requires an internet connection; installed-app storage may be separate from the browser's saved comparisons.

The website sends no email and writes no flight data, request logs, quota database or alert history on the server. Saved comparisons are stored in the browser. Its quota counters exist only in memory and reset on restart; they are **not shared** with the worker, Postman or other website instances. Do not rely on them as an account-wide spending limit. `development_mode: true` bypasses even those in-memory limits, and provider limits and charges still apply. Locally, the site listens on the local machine only and has no user authentication, so other local users can access it.

## Deploy the website to Azure

Only `FlightWatch.Web` is deployed; the console worker is not. When the `FLIGHTWATCH_KEY_VAULT_URI` app setting is present the website runs in Azure mode: it listens on the platform port, reads non-secret defaults from the bundled `config.azure.json`, and loads the `travelpayouts-token` and (optional) `serpapi-key` secrets from Key Vault using the app's managed identity. No credentials are stored in app settings or source. The Azure website has no sign-in: anyone who can reach it can search and consume your provider quotas or incur charges. The in-memory limits reset on restart and do not provide an account-wide spending limit.

1. Deploy `infra\web.bicep` (a Windows App Service plan on the free F1 tier by default, running .NET 10; pass `planSku=B1` for always-on. It also creates the web app with managed identity and an RBAC Key Vault granting the app **Key Vault Secrets User**). It runs a single instance because quota state is in memory. On F1 the app sleeps when idle and has a daily CPU quota.

```powershell
az group create -n flightwatch-rg -l southeastasia
az deployment group create -g flightwatch-rg -f infra\web.bicep `
  -p webAppName=<unique-name> keyVaultName=<unique-vault>
```

2. Grant yourself **Key Vault Secrets Officer** on the vault, then add the secrets:

```powershell
az keyvault secret set --vault-name <unique-vault> -n travelpayouts-token --value <token>
az keyvault secret set --vault-name <unique-vault> -n serpapi-key --value <key>
```

3. Set the App Service environment variable `AllowedHosts` to the exact public hostname from its Overview page, without `https://` or a path. If App Service authentication was previously enabled, disable it under **Authentication**.

4. Publish and deploy:

```powershell
dotnet publish src\FlightWatch.Web -c Release -o publish\web
Compress-Archive publish\web\* publish\web.zip -Force
az webapp deploy -g flightwatch-rg -n <unique-name> --src-path publish\web.zip --type zip
```

Change search defaults by editing `src\FlightWatch.Web\config.azure.json` and redeploying. Its destinations include South Korea (ICN, PUS) and Vietnam (HAN, SGN, DAD). Local searches use the destinations in `config.json`, which is shared with the worker. The F1 plan is free, but Key Vault operations are billed at small per-operation rates and higher plans cost more.

## What it searches

The example configuration searches for one adult in economy, round trip from Manila (MNL) to Tokyo (NRT/HND), Osaka (KIX), Taipei (TPE), or Shanghai (PVG/SHA). It looks for departures within the next six calendar months, a 3–14-calendar-day stay, at most one stop each way, and a fare of at most PHP 15,000. The return flight can be after the six-month window. Checked baggage is not required.

Travelpayouts supplies cached leads. SerpApi searches a few of those date pairs and, when possible, follows a departure token to find a return leg and a booking token to retrieve a price for both legs together. A checked offer is reported only when both legs, economy class, stay, stops, a together-booking price, and airports are present and match. Separate-ticket offers are not checked. The local date of arrival at the destination and the local date of departure from it determine stay length. Leads that cannot be checked are **unverified**, including their cabin and stay. A checked fare is still only an observation: it can disappear or change before booking. Checked baggage, separately charged Philippine travel taxes and other fees may increase the final price.

Discovery depends on what other users searched and can miss deals or return stale prices. SerpApi itself can cache responses for up to an hour. Provider availability, terms and coverage can change. Some API response shapes may lack enough detail to verify an offer; in that case the lead remains unverified. Only the first available departure token and first available booking token are followed per date pair, so even a checked search is not exhaustive.

## Before starting

1. Register for the [Travelpayouts data API](https://support.travelpayouts.com/hc/en-us/articles/203956163-Data-Access-API). Access to flight data may require approval. Confirm personal use, PHP support and free terms for your account.
2. Register for [SerpApi](https://serpapi.com/google-flights-api). This is a third-party Google Flights scraping service, not an official Google API. Confirm the current [free tier and billing terms](https://serpapi.com/pricing). A SerpApi key is optional; without one, the worker sends unverified cached leads and reports a warning.
3. Choose an SMTP-enabled email account. Check that the provider permits your intended authentication. Gmail may allow an [app password](https://support.google.com/accounts/answer/185833?hl=en) with 2-Step Verification; availability depends on the account. The worker supports SMTP over TLS or STARTTLS with a username and password, **not OAuth**. If your account requires OAuth, use another SMTP provider. For example, [Resend](https://resend.com/docs/dashboard/domains/introduction) offers SMTP but requires a verified sending domain for normal sending; check its current limits and terms.

Provider accounts and email credentials are not supplied with this project. The integration has offline tests but has not been tested with your live accounts.

## Configure

In PowerShell:

```powershell
Set-Location D:\source\FlightWatch
Copy-Item config.example.json config.json
notepad config.json
```

Set `smtp_host`, `smtp_port` and `smtp_security` (`starttls` or `ssl`) to the values supplied by your mail provider. Adjust search parameters if desired. Put your credentials directly in the following fields in `config.json`:

| Field | Value |
| --- | --- |
| `travelpayouts_token` | Travelpayouts token |
| `serpapi_key` | SerpApi key; optional |
| `smtp_username` | SMTP username |
| `smtp_password` | SMTP password or provider-issued app password |
| `email_from` | Sender address authorized by the SMTP provider |
| `email_to` | Recipient address |

For Gmail, use `smtp.gmail.com`, port `587`, `starttls`, and an app password, not your Google account password. Do not put credentials in the example file, source code, command history, scheduled-task command line or version control. **`config.json` stores credentials in plaintext**, so restrict file permissions to your Windows account and do not share or back it up insecurely. It and the default SQLite database are ignored by Git.

Existing C# configurations using `*_env` settings still work; a nonempty direct field takes precedence over its corresponding environment variable. Startup errors do not print the configured environment variable names or credential values.

Set `"development_mode": true` in `config.json` to bypass FlightWatch's local SerpApi daily, calendar-month and rolling 31-day limits. It defaults to `false` when omitted. **This does not bypass SerpApi's own quotas or billing and can incur charges.** Requests, including retries, are still recorded; when development mode is turned off, they count toward the normal limits.

The local database is resolved relative to `config.json` unless configured with an absolute path. Keep it across runs: it tracks quota usage, verification order and previous alerts. Deleting it resets those safeguards.

The email groups checked offers and unverified leads together by country, then departure date. The default airport-to-country mapping covers the example destinations; set `destination_countries` in `config.json` when adding other airports. A supplied mapping replaces the defaults, so include all airports you want labeled; airports without a mapping appear under “Other destinations.” Emails include both a styled HTML version and a plain-text alternative.

The C# worker creates a `logs` folder beside `config.json` and writes a separate `flightwatch_request_<UTC timestamp>.log` there for each provider request. It records status, search parameters, fares and itinerary details, including results that do not match your budget. SerpApi failures also produce a separate `serpapi_failure_<UTC timestamp>.log` for each failed attempt, with the request parameters and JSON response. Keys, tokens and URLs are redacted; non-JSON responses are omitted because they cannot be reliably sanitized. If no response was received, the failure log says so.

These logs are ignored by Git, but they can contain travel search history and provider error messages: restrict access and delete or rotate them when needed. They are not automatically deleted. A write failure stops the worker and is reported as an error. Existing logs are not automatically moved.

## Run and schedule

In Visual Studio, open `FlightWatch.sln`, set `FlightWatch` as the startup project, and run it. With no `--config` argument, the worker looks in the current working directory first, then in the FlightWatch solution folder containing `config.json`. An explicit `--config` path always takes precedence.

From the project directory:

```powershell
dotnet run --project src\FlightWatch\FlightWatch.csproj -- --config D:\source\FlightWatch\config.json
```

For Task Scheduler, publish the worker:

```powershell
dotnet publish src\FlightWatch\FlightWatch.csproj -c Release -o D:\source\FlightWatch\publish
```

Create a daily task in **Windows Task Scheduler** under the Windows account that can read `config.json`. Set **Program/script** to `D:\source\FlightWatch\publish\FlightWatch.exe`, **Add arguments** to `--config D:\source\FlightWatch\config.json`, and **Start in** to `D:\source\FlightWatch`. The published app requires the .NET 10 runtime. In task settings choose **Do not start a new instance** if the task is already running, and enable **Run task as soon as possible after a scheduled start is missed** if desired. Run the task manually once. The computer must be on and able to run the task; an off or sleeping computer cannot monitor fares.

The process exits with code 0 on a complete search and 1 on configuration, provider, quota or SMTP errors. Search warnings are included in email if email succeeds. When there are no new leads and no warnings, there is no email. Capture task output in your chosen local monitoring system if you need error details; Task Scheduler's last result alone is not a full log.

Flight-provider requests retry up to twice after network failures, timeouts, HTTP 408, 429 or 5xx responses, and SerpApi error responses. Retries wait one then two seconds, or longer if requested by `Retry-After` (up to 30 seconds; longer delays are left for a later run). Each SerpApi attempt consumes the local quota. Other HTTP errors and malformed responses are not retried. SMTP is not retried automatically because an interrupted send can already have been accepted; if SMTP reports failure, alerts are not marked sent.

## Quotas, duplicates and limitations

- The worker reserves each SerpApi request before sending, including follow-up requests and failed requests. With development mode off, safety limits default to 7 requests per local day and 200 per calendar month **and** rolling 31 days. Limits can be lowered in configuration but not raised above these defaults; development mode bypasses their enforcement.
- These are conservative local limits, not provider billing controls. Other applications sharing your account, different provider billing periods, multiple copies of the database, changed pricing or clock changes can affect actual usage. Keep the provider account on the free plan and monitor its own usage.
- Cached leads are not filtered by destination stay length because the cached response does not reliably supply arrival time. Clearly marked unverified leads can therefore turn out not to meet the 3–14-day requirement. Results missing currency are interpreted as PHP only because PHP was explicitly requested; results explicitly denominated in another currency are rejected.
- Notifications are deduplicated by route/date for cached leads and flight segments for checked offers. They repeat after seven days or a price drop of at least PHP 500 by default. Deduplication is recorded only after SMTP accepts the message; acceptance does not guarantee delivery.
- A warning or exhausted quota means the search was incomplete; it must not be interpreted as no available fares. Verification prioritizes Japan among candidates checked least recently, then price. The small free quota and first-token limit mean many results remain unverified.

## Test

```powershell
dotnet test tests-dotnet\FlightWatch.Tests\FlightWatch.Tests.csproj
```

Tests use fixture responses and a mocked email sender; they make no provider or SMTP requests. A live smoke test requires your own authorized provider and mail accounts.
