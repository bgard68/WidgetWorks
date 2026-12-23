using System.Text.Json.Serialization;
using WidgetWorks.Application.Abstractions;
using WidgetWorks.Domain.Catalog;
using WidgetWorks.Domain.Common;

namespace WidgetWorks.Application.Catalog.Create;

/// <summary>
/// Price and quantity must be in the request. Left out, each would otherwise read as zero: a free
/// widget, or one with nothing in stock.
/// </summary>
public sealed record CreateWidgetCommand(
    string Sku,
    string Name,
    string Description,
    string? ImageUrl,
    [property: JsonRequired] decimal Price,
    [property: JsonRequired] int QuantityOnHand);

public sealed class CreateWidgetHandler(IWidgetRepository widgets, TimeProvider clock)
{
    private const string DuplicateSku = "A widget with this SKU already exists.";

    public async Task<Result<Guid>> Handle(CreateWidgetCommand command, CancellationToken ct)
    {
        var error = CatalogValidation.ValidateNew(command.Sku, command.Name, command.Price, command.QuantityOnHand)
            ?? CatalogValidation.ValidateText(command.Name, command.Description, command.ImageUrl);
        if (error is not null)
        {
            return Result<Guid>.Fail(error);
        }

        var normalizedSku = command.Sku.Trim().ToUpperInvariant();
        if (await widgets.GetBySkuAsync(normalizedSku, ct) is not null)
        {
            return Result<Guid>.Fail(DuplicateSku);
        }

        var now = clock.GetUtcNow();
        var widget = new Widget
        {
            Id = Guid.NewGuid(),
            Sku = normalizedSku,
            Name = command.Name.Trim(),
            Description = command.Description?.Trim() ?? string.Empty,
            ImageUrl = string.IsNullOrWhiteSpace(command.ImageUrl) ? null : command.ImageUrl.Trim(),
            Price = command.Price,
            IsActive = true,
            QuantityOnHand = command.QuantityOnHand,
            QuantityReserved = 0,
            CreatedAt = now,
            UpdatedAt = now,
        };

        // Another request can have taken the SKU since the check above.
        return await widgets.TryAddAsync(widget, ct)
            ? Result<Guid>.Success(widget.Id)
            : Result<Guid>.Fail(DuplicateSku);
    }
}
