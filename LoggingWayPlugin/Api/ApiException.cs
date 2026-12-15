using System.Net;

namespace LoggingWayPlugin.Api;

public sealed class ApiException : Exception
{
    public HttpStatusCode? StatusCode { get; }

    public ApiException(HttpStatusCode? statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }

    public bool IsUnauthorized => StatusCode is HttpStatusCode.Unauthorized;

    public bool IsTransient => StatusCode is null
        or HttpStatusCode.RequestTimeout
        or HttpStatusCode.TooManyRequests
        or >= HttpStatusCode.InternalServerError;

    public static ApiException NotAuthenticated() => new(HttpStatusCode.Unauthorized, "Not logged in.");
}
