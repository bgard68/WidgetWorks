using System.Security.Claims;
using System.Text.Json.Serialization;
using WidgetWorks.Application.Carts.AddItem;
using WidgetWorks.Application.Carts.GetCart;
using WidgetWorks.Application.Carts.Merge;
using WidgetWorks.Application.Carts.RemoveItem;
using WidgetWorks.Application.Carts.UpdateItem;
using WidgetWorks.WebApi.Auth;
using WidgetWorks.WebApi.RateLimiting;

namespace WidgetWorks.WebApi.Carts;

public static class CartEndpoints
{
    public static void MapCartEndpoints(this IEndpointRouteBuilder routes)
    {
        var cart = routes.MapGroup("/cart").RequireRateLimiting(RateLimitPolicies.Browse);

        cart.MapGet("/{cartId:guid}", async (Guid cartId, ClaimsPrincipal principal, GetCartHandler handler, CancellationToken ct) =>
        {
            var result = await handler.Handle(new GetCartQuery(cartId, principal.UserId), ct);
            return result.IsSuccess ? Results.Ok(result.Value) : Results.NotFound(new { error = result.Error });
        });

        // Anonymous for guests; when a bearer token is present the cart is associated with the user.
        // Its own, smaller budget because a call without a cart id stores a new cart every time.
        cart.MapPost("/items", async (AddItemRequest body, ClaimsPrincipal principal, AddCartItemHandler handler, CancellationToken ct) =>
        {
            var result = await handler.Handle(new AddCartItemCommand(body.CartId, principal.UserId, body.WidgetId, body.Quantity), ct);
            return result.IsSuccess ? Results.Ok(result.Value) : Results.BadRequest(new { error = result.Error });
        }).RequireRateLimiting(RateLimitPolicies.CartAdd);

        cart.MapPut("/{cartId:guid}/items/{widgetId:guid}", async (Guid cartId, Guid widgetId, UpdateItemRequest body, ClaimsPrincipal principal, UpdateCartItemHandler handler, CancellationToken ct) =>
        {
            var result = await handler.Handle(new UpdateCartItemCommand(cartId, widgetId, body.Quantity, principal.UserId), ct);
            return result.IsSuccess ? Results.Ok(result.Value) : Results.BadRequest(new { error = result.Error });
        });

        cart.MapDelete("/{cartId:guid}/items/{widgetId:guid}", async (Guid cartId, Guid widgetId, ClaimsPrincipal principal, RemoveCartItemHandler handler, CancellationToken ct) =>
        {
            var result = await handler.Handle(new RemoveCartItemCommand(cartId, widgetId, principal.UserId), ct);
            return result.IsSuccess ? Results.Ok(result.Value) : Results.NotFound(new { error = result.Error });
        });

        // Merge a guest cart into the signed-in user's cart (called right after login).
        cart.MapPost("/merge", async (MergeRequest body, ClaimsPrincipal principal, MergeCartHandler handler, CancellationToken ct) =>
        {
            if (principal.UserId is not { } userId)
            {
                return Results.Unauthorized();
            }

            var result = await handler.Handle(new MergeCartCommand(userId, body.GuestCartId), ct);
            return result.IsSuccess ? Results.Ok(result.Value) : Results.BadRequest(new { error = result.Error });
        }).RequireAuthorization();
    }

    public sealed record AddItemRequest(Guid? CartId, Guid WidgetId, int Quantity);

    /// <summary>Required, because zero removes the line.</summary>
    public sealed record UpdateItemRequest([property: JsonRequired] int Quantity);

    public sealed record MergeRequest(Guid GuestCartId);
}
