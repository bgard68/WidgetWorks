using WidgetWorks.Domain.Carts;

namespace WidgetWorks.Application.Abstractions;

/// <summary>What became of an attempt to merge a guest cart.</summary>
public enum CartMerge
{
    /// <summary>Done, and the guest cart is gone.</summary>
    Merged,

    /// <summary>Nothing changed, because a cart was not as expected. If the guest cart is still there, read it again and retry.</summary>
    Changed,

    /// <summary>Nothing changed, because one of the carts has an order that may still be paid.</summary>
    OrderPending,
}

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
    /// setting a total worked out from an earlier read would lose one of them. Also false when the cart
    /// no longer exists.
    /// </summary>
    Task<bool> TryAddToItemAsync(
        Guid cartId, Guid widgetId, int added, int available, int limit, DateTimeOffset now, CancellationToken ct);

    /// <summary>
    /// Moves a guest cart into the shopper's cart, creating theirs if they have none, and deletes the
    /// guest cart: all of it or nothing.
    ///
    /// <paramref name="decide"/> is given the guest's lines and then the shopper's, both as they are
    /// while no other request can change them, and returns the quantity each line of the shopper's cart
    /// is to be set to, or null not to merge. It runs inside the transaction, so it must only compute.
    ///
    /// <see cref="CartMerge.Changed"/> when the guest cart is gone, when <paramref name="decide"/> returned
    /// null, or when a line it did not see reached the shopper's cart first.
    /// <see cref="CartMerge.OrderPending"/> when either cart has a live order. The guest's items may have
    /// been bought already, and under another cart's id could be bought again. The shopper's cart goes
    /// when its order is paid, and would take the guest's items with it.
    /// </summary>
    Task<CartMerge> TryMergeAsync(
        Guid guestCartId,
        Guid userId,
        Func<IReadOnlyList<CartItem>, IReadOnlyList<CartItem>, IReadOnlyDictionary<Guid, int>?> decide,
        DateTimeOffset now,
        CancellationToken ct);

    Task RemoveItemAsync(Guid cartId, Guid widgetId, CancellationToken ct);

    Task DeleteAsync(Guid cartId, CancellationToken ct);

    Task TouchAsync(Guid cartId, DateTimeOffset now, CancellationToken ct);
}
