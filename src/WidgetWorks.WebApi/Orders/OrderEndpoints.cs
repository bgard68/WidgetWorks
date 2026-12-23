using System.Security.Claims;
using WidgetWorks.Application.Abstractions;
using WidgetWorks.Application.Orders;
using WidgetWorks.Application.Orders.Admin;
using WidgetWorks.Application.Orders.GetMine;
using WidgetWorks.Application.Orders.ListMine;
using WidgetWorks.Application.Orders.ListRecent;

using WidgetWorks.Application.Orders.Lookup;
using WidgetWorks.Application.Orders.Refund;
using WidgetWorks.Application.Orders.UpdateStatus;
using WidgetWorks.Domain.Common;
using WidgetWorks.Domain.Users;
using WidgetWorks.WebApi.Authorization;
using WidgetWorks.WebApi.RateLimiting;

namespace WidgetWorks.WebApi.Orders;

public static class OrderEndpoints
{
    public static void MapOrderEndpoints(this IEndpointRouteBuilder routes)
    {
        // Guest order tracking by order number + email (anonymous).
        routes.MapGet("/orders/lookup", async (string number, string email, GuestOrderLookupHandler handler, CancellationToken ct) =>
        {
            // Checked here because every failure of the handler is a 404, and a malformed question is
            // a different answer from an order that does not exist. Order numbers are 22 characters.
            if (!InputText.IsAcceptable(number.Trim(), 40) || !EmailAddressPolicy.IsValid(email.Trim()))
            {
                return Results.BadRequest(new { error = "Enter an order number and a valid email address." });
            }

            var result = await handler.Handle(new GuestOrderLookupQuery(number, email), ct);
            return result.IsSuccess ? Results.Ok(result.Value) : Results.NotFound(new { error = result.Error });
        }).RequireRateLimiting(RateLimitPolicies.Lookup);

        var mine = routes.MapGroup("/orders").RequireAuthorization().RequireRateLimiting(RateLimitPolicies.Browse);

        mine.MapGet("", async (ClaimsPrincipal principal, ListMyOrdersHandler handler, IUserRepository users, IConfiguration config, CancellationToken ct) =>
        {
            if (UserId(principal) is not { } userId)
            {
                return Results.Unauthorized();
            }

            var list = await handler.Handle(new ListMyOrdersQuery(userId), ct);
            return Results.Ok(await PublishedLogin.IsPublishedAsync(userId, users, DemoEmails(config), ct) ? Masked(list) : list);
        });

        mine.MapGet("/{id:guid}", async (Guid id, ClaimsPrincipal principal, GetMyOrderHandler handler, IUserRepository users, IConfiguration config, CancellationToken ct) =>
        {
            if (UserId(principal) is not { } userId)
            {
                return Results.Unauthorized();
            }

            var result = await handler.Handle(new GetMyOrderQuery(userId, id), ct);
            if (result is not { IsSuccess: true, Value: { } order })
            {
                return Results.NotFound(new { error = result.Error });
            }

            return Results.Ok(await PublishedLogin.IsPublishedAsync(userId, users, DemoEmails(config), ct) ? order.WithMaskedEmail() : order);
        });

        // Admin/manager order management (ManageCatalog covers widgets, inventory, and orders).
        //
        // The demo publishes its staff sign-ins, so anyone can read these responses. The shopper's
        // address is masked at this boundary rather than in the handlers because the order itself still
        // needs the real one, to send the shopper their mail.
        var admin = routes.MapGroup("/admin/orders").RequireAuthorization(Policies.ManageCatalog).RequireRateLimiting(RateLimitPolicies.Browse);

        // Staff order list. Summary rows only — open one to load its items.
        admin.MapGet("/", async (int? limit, ListRecentOrdersHandler handler, CancellationToken ct) =>
        {
            var result = await handler.Handle(new ListRecentOrdersQuery(limit ?? 50), ct);
            return Results.Ok(Masked(result));
        });

        // Search by order number or customer email. Registered before the {id} route, like the
        // other literal segments, so it is not swallowed by it.
        //
        // Staff-only and deliberately not the same thing as the public /orders/lookup: that one
        // demands the email alongside the number because it answers anonymous callers, and knowing
        // an order number must not be enough to read a stranger's address.
        admin.MapGet("/search", async (string? q, int? limit, SearchOrdersHandler handler, CancellationToken ct) =>
            InputText.IsAcceptable(q?.Trim(), EmailAddressPolicy.MaxLength)
                ? Results.Ok(Masked(await handler.Handle(new SearchOrdersQuery(q ?? string.Empty, limit ?? 0), ct)))
                : Results.BadRequest(new { error = "Search by an order number or an email address." }));

        // Everything on the payment path that needs a person: charges the provider never confirmed, and
        // orders that look like the same purchase twice. Registered before the {id} route so the
        // literal segment is not swallowed by it.
        admin.MapGet("/payment-exceptions", async (ListPaymentExceptionsHandler handler, CancellationToken ct) =>
        {
            var exceptions = await handler.Handle(ct);
            return Results.Ok(new PaymentExceptionsView(Masked(exceptions.Unconfirmed), Masked(exceptions.PossibleDuplicates)));
        });

        admin.MapGet("/{id:guid}", async (Guid id, GetOrderByIdHandler handler, CancellationToken ct) =>
        {
            var result = await handler.Handle(new GetOrderByIdQuery(id), ct);
            return result.IsSuccess ? Results.Ok(result.Value!.WithMaskedEmail()) : Results.NotFound(new { error = result.Error });
        });

        admin.MapPost("/{id:guid}/status", async (Guid id, UpdateStatusRequest body, ClaimsPrincipal principal, UpdateOrderStatusHandler handler, CancellationToken ct) =>
        {
            // The actor travels with the command so the audit trail can answer "who moved this order".
            var result = await handler.Handle(new UpdateOrderStatusCommand(id, body.Status, body.TrackingNumber, UserId(principal)), ct);
            return result.IsSuccess ? Results.Ok(result.Value!.WithMaskedEmail()) : Results.BadRequest(new { error = result.Error });
        });

        // Refunding moves money, so it is its own route rather than a value on the status endpoint —
        // which cannot issue a refund and must not be able to claim one happened.
        admin.MapPost("/{id:guid}/refund", async (Guid id, RefundRequest? body, ClaimsPrincipal principal, RefundOrderHandler handler, CancellationToken ct) =>
        {
            // No body, or no amount in it, means the whole remaining balance — the common case, and the
            // one a staff member clicking a button expects.
            var result = await handler.Handle(new RefundOrderCommand(id, UserId(principal), body?.Amount), ct);
            return result.IsSuccess ? Results.Ok(result.Value!.WithMaskedEmail()) : Results.BadRequest(new { error = result.Error });
        });

        static Guid? UserId(ClaimsPrincipal principal)
            => Guid.TryParse(principal.FindFirst("sub")?.Value, out var id) ? id : null;

        static List<OrderSummary> Masked(IReadOnlyList<OrderSummary> orders)
            => orders.Select(o => o.WithMaskedEmail()).ToList();
    }

    private static string?[] DemoEmails(IConfiguration config)
        => [config["Seed:DemoAdminEmail"], config["Seed:DemoManagerEmail"], config["Seed:DemoCustomerEmail"]];

    public sealed record UpdateStatusRequest(string Status, string? TrackingNumber);

    /// <summary>Omit the amount to refund everything still owed.</summary>
    public sealed record RefundRequest(decimal? Amount);
}
