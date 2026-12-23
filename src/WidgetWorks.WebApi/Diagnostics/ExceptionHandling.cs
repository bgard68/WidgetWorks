using Microsoft.AspNetCore.Diagnostics;

namespace WidgetWorks.WebApi.Diagnostics;

public static class ExceptionHandling
{
    /// <summary>
    /// Makes a request that cannot be read throw in every environment, so that the handler below
    /// answers it. The framework only does that in Development; elsewhere it sends an empty 400.
    /// </summary>
    public static void AddWidgetWorksExceptionHandler(this IServiceCollection services)
        => services.Configure<RouteHandlerOptions>(options => options.ThrowOnBadRequest = true);

    /// <summary>
    /// Turns an unhandled exception into a supportable answer.
    ///
    /// The previous behaviour was safe but opaque: no handler meant a bare 500 with an empty body,
    /// and while that leaks nothing — the developer exception page is Development-only — it left
    /// nothing connecting what the customer saw to what the logs recorded.
    ///
    /// The response now carries a correlation id and the same id is on the log line, so a report
    /// becomes a lookup. The body still says nothing about the failure itself: an exception message
    /// can name a host, a column, or a connection string, and this reaches anonymous callers.
    ///
    /// A request the caller got wrong takes the same route with its own 4xx status, and is not logged
    /// as an error, because nothing here is broken.
    /// </summary>
    public static void UseWidgetWorksExceptionHandler(this WebApplication app)
    {
        app.UseExceptionHandler(new ExceptionHandlerOptions
        {
            ExceptionHandler = context => AnswerAsync(app.Logger, context),

            // The middleware logs every exception as an error of its own unless told otherwise.
            SuppressDiagnosticsCallback = context => ClientMistakeStatus(context.Exception) is not null,
        });

        // Echoed on every response, not only failures, so a caller can correlate a slow or wrong
        // answer as readily as a failed one — and so a support conversation can start before anyone
        // has looked at a log.
        app.Use(async (context, next) =>
        {
            var correlationId = CorrelationId.Resolve(context);
            context.Response.OnStarting(() =>
            {
                context.Response.Headers[CorrelationId.HeaderName] = correlationId;
                return Task.CompletedTask;
            });

            await next(context);

            // The framework answers these two with a status and no body, and never throws, so the
            // handler above does not see them.
            if (context.Response is
                {
                    HasStarted: false,
                    ContentType: null,
                    StatusCode: StatusCodes.Status413PayloadTooLarge or StatusCodes.Status415UnsupportedMediaType,
                })
            {
                await RefuseAsync(app.Logger, context, context.Response.StatusCode, correlationId);
            }
        });
    }

    private static async Task AnswerAsync(ILogger logger, HttpContext context)
    {
        var correlationId = CorrelationId.Resolve(context);
        var error = context.Features.Get<IExceptionHandlerFeature>()?.Error;

        if (ClientMistakeStatus(error) is { } status)
        {
            await RefuseAsync(logger, context, status, correlationId);
            return;
        }

        // The correlation id is already clean by construction; the method comes from the server's
        // own parser.
        logger.LogError(
            error,
            "Unhandled exception for {Method} {Path} (correlation {CorrelationId}).",
            LogSafe.Text(context.Request.Method, maxLength: 16),
            PathForLog(context),
            correlationId);

        await WriteAsync(context, StatusCodes.Status500InternalServerError, correlationId);
    }

    private static Task RefuseAsync(ILogger logger, HttpContext context, int status, string correlationId)
    {
        // Without the exception, whose message can repeat what was sent.
        logger.LogInformation(
            "Refused a request with {Status} for {Method} {Path} (correlation {CorrelationId}).",
            status,
            LogSafe.Text(context.Request.Method, maxLength: 16),
            PathForLog(context),
            correlationId);

        return WriteAsync(context, status, correlationId);
    }

    /// <summary>
    /// The address with its ids left out, because one of them can be a guest's cart id, and that is all
    /// it takes to open the cart. TryParse is what the routes match an id with, so both agree on what
    /// counts as one.
    ///
    /// Sanitised because Request.Path.Value is the *decoded* path: a URL containing %0A arrives as a real
    /// newline, which would end this log entry and begin one the caller wrote (CWE-117).
    /// </summary>
    private static string PathForLog(HttpContext context)
    {
        var segments = (context.Request.Path.Value ?? string.Empty).Split('/');
        return LogSafe.Text(string.Join('/', segments.Select(s => Guid.TryParse(s, out _) ? "{id}" : s)));
    }

    /// <summary>The status for an error the caller caused, or null when the fault is ours.</summary>
    private static int? ClientMistakeStatus(Exception? error)
        => error is BadHttpRequestException { StatusCode: >= 400 and < 500 } bad ? bad.StatusCode : null;

    private static async Task WriteAsync(HttpContext context, int status, string correlationId)
    {
        context.Response.StatusCode = status;
        context.Response.Headers[CorrelationId.HeaderName] = correlationId;

        await context.Response.WriteAsJsonAsync(new
        {
            error = status switch
            {
                StatusCodes.Status413PayloadTooLarge => "The request is too large.",
                StatusCodes.Status415UnsupportedMediaType => "The request must be sent as JSON.",
                < 500 => "The request is incomplete or not in the expected format.",
                _ => "Something went wrong on our side. Quote the reference below if you contact us.",
            },
            correlationId,
        });
    }
}
