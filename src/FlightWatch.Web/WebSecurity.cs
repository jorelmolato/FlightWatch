using System.Net;

namespace FlightWatch.Web;

public static class WebSecurity
{
    public static async Task InvokeAsync(HttpContext context, RequestDelegate next, bool azure)
    {
        if (!azure &&
            (!IPAddress.IsLoopback(context.Connection.RemoteIpAddress ?? IPAddress.None) ||
             context.Request.Host.Host is not ("localhost" or "127.0.0.1")))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers.ContentSecurityPolicy =
            "default-src 'none'; script-src 'self'; style-src 'unsafe-inline'; img-src 'self'; manifest-src 'self'; form-action 'self'; base-uri 'none'; frame-ancestors 'none'";
        context.Response.Headers.XContentTypeOptions = "nosniff";
        await next(context);
    }
}
