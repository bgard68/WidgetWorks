using System.Buffers;
using WidgetWorks.Application.Abstractions;
using WidgetWorks.Application.Checkout.ConfirmPayment;
using WidgetWorks.WebApi.RateLimiting;

namespace WidgetWorks.WebApi.Payments;

public static class PaymentWebhookEndpoints
{
    /// <summary>
    /// The most of a webhook body that is ever held in memory, in characters. The server's own default
    /// would admit thirty million, from anyone, before the signature has been looked at.
    /// </summary>
    private const int MaxPayloadLength = 64 * 1024;

    public static void MapPaymentWebhookEndpoints(this IEndpointRouteBuilder routes)
    {
        // Provider webhook -> normalized event -> order settlement. Public, but each provider's parser
        // verifies the payload's signature. Unknown provider -> 404; unverifiable/malformed -> 400;
        // oversized -> 413; otherwise 200 (acknowledged), with the resulting order status (or "ignored").
        //
        // A budget of its own: a provider sends everybody's events from a few addresses, so the small
        // ones meant for a single shopper would refuse genuine callbacks.
        routes.MapPost("/webhooks/payments/{provider}", async (
            string provider,
            HttpRequest request,
            IEnumerable<IPaymentWebhookParser> parsers,
            ConfirmPaymentHandler handler,
            CancellationToken ct) =>
        {
            var parser = parsers.FirstOrDefault(p => string.Equals(p.Provider, provider, StringComparison.OrdinalIgnoreCase));
            if (parser is null)
            {
                return Results.NotFound(new { error = $"No webhook handler for provider '{provider}'." });
            }

            var payload = await ReadPayloadAsync(request, ct);
            if (payload is null)
            {
                return Results.Json(new { error = "Webhook payload is too large." }, statusCode: StatusCodes.Status413PayloadTooLarge);
            }

            var signature = parser.SignatureHeaders
                .Select(name => FirstHeader(request, name))
                .FirstOrDefault(value => value is not null);

            if (!parser.TryParse(payload, signature, out var evt, out var error) || evt is null)
            {
                return Results.BadRequest(new { error = error ?? "Invalid webhook." });
            }

            var result = await handler.Handle(new ConfirmPaymentCommand(evt.Provider, evt.Type, evt.Reference), ct);
            return Results.Ok(new { status = result.IsSuccess ? result.Value : "ignored" });
        }).RequireRateLimiting(RateLimitPolicies.Webhook);

        static string? FirstHeader(HttpRequest request, string name)
            => request.Headers.TryGetValue(name, out var value) ? value.ToString() : null;
    }

    /// <summary>
    /// The whole body, or null once it proves longer than <see cref="MaxPayloadLength"/>. Bounded by
    /// reading rather than by trusting Content-Length, which a chunked request does not send.
    /// </summary>
    private static async Task<string?> ReadPayloadAsync(HttpRequest request, CancellationToken ct)
    {
        var buffer = ArrayPool<char>.Shared.Rent(MaxPayloadLength + 1);
        try
        {
            using var reader = new StreamReader(request.Body);

            // One more than the limit is asked for, so exactly the limit can be told from beyond it.
            var length = await reader.ReadBlockAsync(buffer.AsMemory(0, MaxPayloadLength + 1), ct);
            return length > MaxPayloadLength ? null : new string(buffer, 0, length);
        }
        catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            // The server's own limit, met before this one because the caller declared a length beyond
            // it. The answer is the same; unhandled it would be reported as a fault of ours, a 500.
            return null;
        }
        finally
        {
            ArrayPool<char>.Shared.Return(buffer);
        }
    }
}
