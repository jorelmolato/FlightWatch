# FlightWatch

A local, one-shot C# worker that looks for flight leads and emails a digest. It does not book flights. It targets .NET 10 and uses MailKit for SMTP and SQLite for local state.

The previous Python implementation remains in `flightwatch` and `tests` for reference. It requires the older environment-variable configuration; it cannot use the C# credential fields below. Both versions use the same SQLite schema. Do not run them concurrently or use separate databases for the same SerpApi account: that can bypass the local request limits.

Open `FlightWatch.sln` in Visual Studio to edit the worker and tests together.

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
