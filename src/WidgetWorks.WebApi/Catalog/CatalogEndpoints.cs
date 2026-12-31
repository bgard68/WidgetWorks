using System.Text.Json.Serialization;
using WidgetWorks.Application.Catalog;
using WidgetWorks.Application.Catalog.Browse;
using WidgetWorks.Application.Catalog.Create;
using WidgetWorks.Application.Catalog.Delete;

using WidgetWorks.Application.Catalog.Detail;
using WidgetWorks.Application.Catalog.Inventory;
using WidgetWorks.Application.Catalog.Update;
using WidgetWorks.Application.Catalog.Visibility;
using WidgetWorks.Domain.Common;
using WidgetWorks.WebApi.Authorization;
using WidgetWorks.WebApi.RateLimiting;

namespace WidgetWorks.WebApi.Catalog;

public static class CatalogEndpoints
{
    /// <summary>Half the longest widget name allowed, and well past anything worth searching for.</summary>
    private const int MaxSearchLength = 100;

    public static void MapCatalogEndpoints(this IEndpointRouteBuilder routes)
    {
        // Public storefront: active widgets only.
        var catalog = routes.MapGroup("/catalog").RequireRateLimiting(RateLimitPolicies.Browse);

        catalog.MapGet("/widgets", async (string? search, string? category, string? sort, int? page, int? pageSize, BrowseWidgetsHandler handler, CancellationToken ct) =>
        {
            if (!IsSearchText(search) || !IsSearchText(category))
            {
                return InvalidSearch();
            }

            var result = await handler.Handle(new BrowseWidgetsQuery(search, IncludeInactive: false, page ?? 1, pageSize ?? 20, category, sort), ct);
            return Results.Ok(result);
        });

        catalog.MapGet("/widgets/{id:guid}", async (Guid id, GetWidgetHandler handler, CancellationToken ct) =>
        {
            var result = await handler.Handle(new GetWidgetQuery(id, IncludeInactive: false), ct);
            return result.IsSuccess ? Results.Ok(result.Value) : Results.NotFound(new { error = result.Error });
        });

        // Admin catalog management: Manager or Administrator (ManageCatalog policy).
        var admin = routes.MapGroup("/admin/catalog").RequireAuthorization(Policies.ManageCatalog).RequireRateLimiting(RateLimitPolicies.Browse);

        admin.MapGet("/widgets", async (string? search, int? page, int? pageSize, BrowseWidgetsHandler handler, CancellationToken ct) =>
        {
            if (!IsSearchText(search))
            {
                return InvalidSearch();
            }

            var result = await handler.Handle(new BrowseWidgetsQuery(search, IncludeInactive: true, page ?? 1, pageSize ?? 20), ct);
            return Results.Ok(result);
        });

        admin.MapGet("/widgets/{id:guid}", async (Guid id, GetWidgetHandler handler, CancellationToken ct) =>
        {
            var result = await handler.Handle(new GetWidgetQuery(id, IncludeInactive: true), ct);
            return result.IsSuccess ? Results.Ok(result.Value) : Results.NotFound(new { error = result.Error });
        });

        admin.MapPost("/widgets", async (CreateWidgetCommand command, CreateWidgetHandler handler, CancellationToken ct) =>
        {
            if (!WidgetImage.IsAllowed(command.ImageUrl))
            {
                return Results.BadRequest(new { error = WidgetImage.Error });
            }

            var result = await handler.Handle(command, ct);
            return result.IsSuccess
                ? Results.Created($"/catalog/widgets/{result.Value}", new { id = result.Value })
                : Results.BadRequest(new { error = result.Error });
        });

        admin.MapPut("/widgets/{id:guid}", async (Guid id, UpdateWidgetRequest body, UpdateWidgetHandler handler, CancellationToken ct) =>
        {
            if (!WidgetImage.IsAllowed(body.ImageUrl))
            {
                return Results.BadRequest(new { error = WidgetImage.Error });
            }

            var command = new UpdateWidgetCommand(id, body.Name, body.Description, body.ImageUrl, body.Price, body.IsActive);
            var result = await handler.Handle(command, ct);
            return result.IsSuccess ? Results.NoContent() : Results.BadRequest(new { error = result.Error });
        });

        // Shows or hides a widget and changes nothing else about it, so it cannot undo someone's edit.
        admin.MapPut("/widgets/{id:guid}/visibility", async (Guid id, SetVisibilityRequest body, SetWidgetVisibilityHandler handler, CancellationToken ct) =>
        {
            var result = await handler.Handle(new SetWidgetVisibilityCommand(id, body.IsActive), ct);
            return result.IsSuccess ? Results.NoContent() : Results.BadRequest(new { error = result.Error });
        });

        // Administrator only (DeleteCatalog), unlike the rest of this group: a widget
        // that has been ordered is archived rather than deleted so those orders stay
        // reportable. The response says which happened.
        admin.MapDelete("/widgets/{id:guid}", async (Guid id, DeleteWidgetHandler handler, CancellationToken ct) =>
        {
            var result = await handler.Handle(new DeleteWidgetCommand(id), ct);
            return result is { IsSuccess: true, Value: { } outcome }
                ? Results.Ok(new
                {
                    outcome = outcome.Outcome.ToString(),
                    orderLineCount = outcome.OrderLineCount,
                })
                : Results.BadRequest(new { error = result.Error });
        }).RequireAuthorization(Policies.DeleteCatalog);

        static bool IsSearchText(string? value) => InputText.IsAcceptable(value?.Trim(), MaxSearchLength);

        static IResult InvalidSearch() => Results.BadRequest(new
        {
            error = $"A search must be at most {MaxSearchLength} characters, with no line breaks or control characters.",
        });

        // Send an Idempotency-Key header to make the call retry-safe, as on POST /checkout: the same key
        // returns the first answer instead of moving the stock again.
        admin.MapPost("/widgets/{id:guid}/inventory", async (Guid id, AdjustInventoryRequest body, HttpRequest request, HttpResponse response, IdempotentInventoryAdjustment handler, CancellationToken ct) =>
        {
            var result = await handler.Handle(
                request.Headers["Idempotency-Key"].ToString(), new AdjustInventoryCommand(id, body.QuantityOnHandDelta), ct);

            if (result.Replayed)
            {
                response.Headers["Idempotent-Replay"] = "true";
            }

            if (result.ConflictCode is { } code)
            {
                return Results.Conflict(new { error = result.Available.Error, code });
            }

            return result.Available.IsSuccess
                ? Results.Ok(new { quantityAvailable = result.Available.Value })
                : Results.BadRequest(new { error = result.Available.Error });
        });
    }

    /// <summary>The price and the switch are required: left out, they would mean free and hidden.</summary>
    public sealed record UpdateWidgetRequest(
        string Name,
        string Description,
        string? ImageUrl,
        [property: JsonRequired] decimal Price,
        [property: JsonRequired] bool IsActive);

    /// <summary>Required for the same reason: left out, it would mean hidden.</summary>
    public sealed record SetVisibilityRequest([property: JsonRequired] bool IsActive);

    public sealed record AdjustInventoryRequest([property: JsonRequired] int QuantityOnHandDelta);
}
