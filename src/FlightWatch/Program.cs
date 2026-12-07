using System.Text.Json;
using FlightWatch;
using MailKit;
using MailKit.Net.Smtp;
using Microsoft.Data.Sqlite;

if (args.Length == 1 && args[0] is "--help" or "-h")
{
    Console.WriteLine("Usage: FlightWatch [--config <config.json>]");
    return 0;
}
if (args.Length != 0 && (args.Length != 2 || args[0] != "--config"))
{
    Console.Error.WriteLine("Usage: FlightWatch [--config <config.json>]");
    return 1;
}

Credentials? credentials = null;
try
{
    string configPath = Configuration.ResolvePath(args.Length == 0 ? null : args[1],
        Directory.GetCurrentDirectory(), AppContext.BaseDirectory);
    var config = Configuration.Load(configPath);
    if (config.DevelopmentMode)
        Console.Error.WriteLine("WARNING: Development mode disables local SerpApi quota limits; provider charges may apply.");
    credentials = Secrets.FromConfiguration(config);
    string database = Path.IsPathRooted(config.Database)
        ? config.Database : Path.Combine(Path.GetDirectoryName(configPath)!, config.Database);
    using var state = new State(database);
    using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
    string logDirectory = Path.Combine(Path.GetDirectoryName(configPath)!, "logs");
    Directory.CreateDirectory(logDirectory);
    var worker = new Worker(config, state,
        new Providers(http, config, state, RequestLog.InDirectory(logDirectory),
            SerpApiFailureLog.InDirectory(logDirectory)), new SmtpEmailSender());
    return await worker.RunAsync(credentials, DateTimeOffset.Now);
}
catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or
    SqliteException or SmtpCommandException or SmtpProtocolException or
    ServiceNotConnectedException or ServiceNotAuthenticatedException or
    MailKit.Security.AuthenticationException or MailKit.Security.SslHandshakeException or
    System.Security.Authentication.AuthenticationException or System.Net.Sockets.SocketException or
    TimeoutException or OperationCanceledException or ArgumentException or FormatException)
{
    var message = ex is SmtpCommandException or SmtpProtocolException or MailKit.Security.AuthenticationException
        ? "SMTP operation failed; check the email configuration and provider."
        : Secrets.Redact(ex.Message, credentials);
    Console.Error.WriteLine($"FlightWatch failed: {ex.GetType().Name}: {message}");
    return 1;
}
