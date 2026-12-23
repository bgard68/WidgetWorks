using WidgetWorks.Domain.Carts;

namespace WidgetWorks.Application.Abstractions;

public interface ICartRepository
{
    Task<Cart?> GetAsync(Guid cartId, CancellationToken ct);

    Task<Cart?> GetByUserAsync(Guid userId, CancellationToken ct);

    /// <summary>
    /// Creates an empty cart. A shopper can only have one, so when another request has just created
    /// theirs, this returns that one with whatever is already in it.
    /// </summary>
    Task<Cart> CreateAsync(Guid? userId, CancellationToken ct);

    /// <summary>Sets a line to <paramref name="quantity"/>, whatever it held before.</summary>
    Task UpsertItemAsync(Guid cartId, Guid widgetId, int quantity, DateTimeOffset now, CancellationToken ct);

    /// <summary>
    /// Adds to a line, trimming the total to <paramref name="available"/>. False, changing nothing, when
    /// that would raise an existing line past <paramref name="limit"/>; for a new line the caller has
    /// checked <paramref name="added"/> itself. One statement, so two adds at once both count, where
    /// setting a total worked out from an earlier read would lose one of them.
    /// </summary>
    Task<bool> TryAddToItemAsync(
        Guid cartId, Guid widgetId, int added, int available, int limit, DateTimeOffset now, CancellationToken ct);

    Task RemoveItemAsync(Guid cartId, Guid widgetId, CancellationToken ct);

    Task DeleteAsync(Guid cartId, CancellationToken ct);

    Task TouchAsync(Guid cartId, DateTimeOffset now, CancellationToken ct);
}
