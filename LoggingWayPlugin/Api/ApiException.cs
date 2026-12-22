using System.Net;

namespace LoggingWayPlugin.Api;

public sealed class ApiException : Exception
{
    public HttpStatusCode? StatusCode { get; }

    // Retry-After of a 429 or 503
    public TimeSpan? RetryAfter { get; }

    public ApiException(HttpStatusCode? statusCode, string message, Exception? inner = null, TimeSpan? retryAfter = null) : base(message, inner)
    {
        StatusCode = statusCode;
        RetryAfter = retryAfter;
    }

    public bool IsUnauthorized => StatusCode is HttpStatusCode.Unauthorized;

    public bool IsRateLimited => StatusCode is HttpStatusCode.TooManyRequests;

    public bool IsTransient => StatusCode is null
        or HttpStatusCode.RequestTimeout
        or HttpStatusCode.TooManyRequests
        or >= HttpStatusCode.InternalServerError;

    public static ApiException NotAuthenticated() => new(HttpStatusCode.Unauthorized, "Not logged in.");
}
