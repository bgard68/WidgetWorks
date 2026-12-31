using WidgetWorks.Application.Abstractions;
using WidgetWorks.Domain.Carts;

namespace WidgetWorks.UnitTests.Fakes;

public sealed class InMemoryCartRepository : ICartRepository
{
    public readonly Dictionary<Guid, Cart> Store = new();

    /// <summary>What another request does after the handler has read the cart and before it adds or merges.</summary>
    public Action? BeforeWrite { get; set; }

    /// <summary>What another request does once a line has been written and before the cart is stamped.</summary>
    public Action? BeforeTouch { get; set; }

    /// <summary>Set by an <see cref="InMemoryOrderRepository"/> that shares this store: one database, two repositories.</summary>
    internal Func<Guid, bool> HasLiveOrder { get; set; } = _ => false;

    public Task<Cart?> GetAsync(Guid cartId, CancellationToken ct)
        => Task.FromResult(Store.TryGetValue(cartId, out var c) ? Clone(c) : null);

    public Task<Cart?> GetByUserAsync(Guid userId, CancellationToken ct)
        => Task.FromResult(Store.Values.Where(c => c.UserId == userId).Select(Clone).FirstOrDefault());

    public Task<Cart> CreateAsync(Guid? userId, CancellationToken ct)
    {
        var cart = new Cart { Id = Guid.NewGuid(), UserId = userId };
        Store[cart.Id] = cart;
        return Task.FromResult(Clone(cart));
    }

    public Task UpsertItemAsync(Guid cartId, Guid widgetId, int quantity, DateTimeOffset now, CancellationToken ct)
    {
        var cart = Store[cartId];
        var item = cart.Items.FirstOrDefault(i => i.WidgetId == widgetId);
        if (item is null)
        {
            cart.Items.Add(new CartItem { Id = Guid.NewGuid(), CartId = cartId, WidgetId = widgetId, Quantity = quantity, AddedAt = now });
        }
        else
        {
            item.Quantity = quantity;
        }

        return Task.CompletedTask;
    }

    public async Task<bool> TryAddToItemAsync(
        Guid cartId, Guid widgetId, int added, int available, int limit, DateTimeOffset now, CancellationToken ct)
    {
        BeforeWrite?.Invoke();
        if (!Store.TryGetValue(cartId, out var cart))
        {
            return false;
        }

        var current = cart.Items.FirstOrDefault(i => i.WidgetId == widgetId)?.Quantity;
        var total = (int)Math.Min((long)(current ?? 0) + added, available);
        if (current is { } held && total > Math.Max(held, limit))
        {
            return false;
        }

        await UpsertItemAsync(cartId, widgetId, total, now, ct);
        return true;
    }

    public async Task<CartMerge> TryMergeAsync(
        Guid guestCartId,
        Guid userId,
        Func<IReadOnlyList<CartItem>, IReadOnlyList<CartItem>, IReadOnlyDictionary<Guid, int>?> decide,
        DateTimeOffset now,
        CancellationToken ct)
    {
        BeforeWrite?.Invoke();
        if (!Store.TryGetValue(guestCartId, out var guest) || guest.UserId is not null)
        {
            return CartMerge.Changed;
        }

        var mine = await GetByUserAsync(userId, ct);
        if (HasLiveOrder(guestCartId) || (mine is not null && HasLiveOrder(mine.Id)))
        {
            return CartMerge.OrderPending;
        }

        if (decide(Clone(guest).Items, mine?.Items ?? []) is not { } quantities)
        {
            return CartMerge.Changed;
        }

        mine ??= await CreateAsync(userId, ct);
        foreach (var (widgetId, quantity) in quantities)
        {
            await UpsertItemAsync(mine.Id, widgetId, quantity, now, ct);
        }

        await TouchAsync(mine.Id, now, ct);
        await DeleteAsync(guestCartId, ct);
        return CartMerge.Merged;
    }

    public Task RemoveItemAsync(Guid cartId, Guid widgetId, CancellationToken ct)
    {
        if (Store.TryGetValue(cartId, out var cart))
        {
            cart.Items.RemoveAll(i => i.WidgetId == widgetId);
        }

        return Task.CompletedTask;
    }

    public Task DeleteAsync(Guid cartId, CancellationToken ct)
    {
        Store.Remove(cartId);
        return Task.CompletedTask;
    }

    public Task TouchAsync(Guid cartId, DateTimeOffset now, CancellationToken ct)
    {
        // Mirrors the real repository, which stamps updated_at -- a no-op here would let a handler
        // forget to touch the cart and still pass.
        BeforeTouch?.Invoke();
        if (Store.TryGetValue(cartId, out var cart))
        {
            cart.UpdatedAt = now;
        }

        return Task.CompletedTask;
    }

    private static Cart Clone(Cart c) => new()
    {
        Id = c.Id,
        UserId = c.UserId,
        CreatedAt = c.CreatedAt,
        UpdatedAt = c.UpdatedAt,
        Items = c.Items
            .Select(i => new CartItem { Id = i.Id, CartId = i.CartId, WidgetId = i.WidgetId, Quantity = i.Quantity, AddedAt = i.AddedAt })
            .ToList(),
    };
}
