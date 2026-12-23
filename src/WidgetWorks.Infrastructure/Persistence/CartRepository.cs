using Dapper;
using WidgetWorks.Application.Abstractions;
using WidgetWorks.Domain.Carts;

namespace WidgetWorks.Infrastructure.Persistence;

public sealed class CartRepository(IDbConnectionFactory factory, TimeProvider clock) : ICartRepository
{
    public async Task<Cart?> GetAsync(Guid cartId, CancellationToken ct)
    {
        using var db = await factory.OpenAsync(ct);
        var cart = await db.QuerySingleOrDefaultAsync<Cart>(new CommandDefinition(
            "select id, user_id, created_at, updated_at from carts where id = @cartId",
            new { cartId }, cancellationToken: ct));
        if (cart is null)
        {
            return null;
        }

        await LoadItemsAsync(db, cart, ct);
        return cart;
    }

    public async Task<Cart?> GetByUserAsync(Guid userId, CancellationToken ct)
    {
        using var db = await factory.OpenAsync(ct);
        return await FindByUserAsync(db, userId, ct);
    }

    public async Task<Cart> CreateAsync(Guid? userId, CancellationToken ct)
    {
        using var db = await factory.OpenAsync(ct);
        var now = clock.GetUtcNow();
        var cart = new Cart { Id = Guid.NewGuid(), UserId = userId, CreatedAt = now, UpdatedAt = now };

        while (true)
        {
            // Names the index, so that any other violation is still an error.
            var inserted = await db.ExecuteAsync(
                @"insert into carts (id, user_id, created_at, updated_at) values (@Id, @UserId, @CreatedAt, @UpdatedAt)
                  on conflict (user_id) where user_id is not null do nothing",
                cart);
            if (inserted == 1)
            {
                return cart;
            }

            // Another request made this shopper's cart first, so that is the cart. It can only be
            // missing if it was deleted in between, and then the insert is free to succeed.
            if (await FindByUserAsync(db, userId!.Value, ct) is { } winner)
            {
                return winner;
            }
        }
    }

    public async Task UpsertItemAsync(Guid cartId, Guid widgetId, int quantity, DateTimeOffset now, CancellationToken ct)
    {
        using var db = await factory.OpenAsync(ct);
        await db.ExecuteAsync(
            @"insert into cart_items (id, cart_id, widget_id, quantity, added_at)
              values (@Id, @cartId, @widgetId, @quantity, @now)
              on conflict (cart_id, widget_id) do update set quantity = excluded.quantity",
            new { Id = Guid.NewGuid(), cartId, widgetId, quantity, now });
    }

    public async Task<bool> TryAddToItemAsync(
        Guid cartId, Guid widgetId, int added, int available, int limit, DateTimeOffset now, CancellationToken ct)
    {
        using var db = await factory.OpenAsync(ct);

        // cart_items.quantity is the row's value under the update's own lock, so nobody's add is lost.
        // The where clause is CartLimits.Refuses: a line may not grow past the limit, but one that is
        // already over it may stay or shrink. bigint, because the sum can be more than an int holds.
        return await db.ExecuteAsync(
            @"insert into cart_items (id, cart_id, widget_id, quantity, added_at)
              values (@Id, @cartId, @widgetId, least(@added, @available), @now)
              on conflict (cart_id, widget_id) do update
                 set quantity = least(cart_items.quantity::bigint + @added, @available)
               where least(cart_items.quantity::bigint + @added, @available) <= greatest(cart_items.quantity, @limit)",
            new { Id = Guid.NewGuid(), cartId, widgetId, added, available, limit, now }) == 1;
    }

    public async Task RemoveItemAsync(Guid cartId, Guid widgetId, CancellationToken ct)
    {
        using var db = await factory.OpenAsync(ct);
        await db.ExecuteAsync(
            "delete from cart_items where cart_id = @cartId and widget_id = @widgetId",
            new { cartId, widgetId });
    }

    public async Task DeleteAsync(Guid cartId, CancellationToken ct)
    {
        using var db = await factory.OpenAsync(ct);
        await db.ExecuteAsync("delete from carts where id = @cartId", new { cartId });
    }

    public async Task TouchAsync(Guid cartId, DateTimeOffset now, CancellationToken ct)
    {
        using var db = await factory.OpenAsync(ct);
        await db.ExecuteAsync("update carts set updated_at = @now where id = @cartId", new { cartId, now });
    }

    private static async Task<Cart?> FindByUserAsync(System.Data.IDbConnection db, Guid userId, CancellationToken ct)
    {
        var cart = await db.QuerySingleOrDefaultAsync<Cart>(new CommandDefinition(
            "select id, user_id, created_at, updated_at from carts where user_id = @userId",
            new { userId }, cancellationToken: ct));
        if (cart is null)
        {
            return null;
        }

        await LoadItemsAsync(db, cart, ct);
        return cart;
    }

    private static async Task LoadItemsAsync(System.Data.IDbConnection db, Cart cart, CancellationToken ct)
    {
        var items = await db.QueryAsync<CartItem>(new CommandDefinition(
            "select id, cart_id, widget_id, quantity, added_at from cart_items where cart_id = @cartId order by added_at",
            new { cartId = cart.Id }, cancellationToken: ct));
        cart.Items = items.ToList();
    }
}
