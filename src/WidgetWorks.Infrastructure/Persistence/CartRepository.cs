using Dapper;
using Npgsql;
using WidgetWorks.Application.Abstractions;
using WidgetWorks.Domain.Carts;

namespace WidgetWorks.Infrastructure.Persistence;

public sealed class CartRepository(IDbConnectionFactory factory, TimeProvider clock) : ICartRepository
{
    private const string ItemColumns = "id, cart_id, widget_id, quantity, added_at";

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
        try
        {
            return await db.ExecuteAsync(
                @"insert into cart_items (id, cart_id, widget_id, quantity, added_at)
                  values (@Id, @cartId, @widgetId, least(@added, @available), @now)
                  on conflict (cart_id, widget_id) do update
                     set quantity = least(cart_items.quantity::bigint + @added, @available)
                   where least(cart_items.quantity::bigint + @added, @available) <= greatest(cart_items.quantity, @limit)",
                new { Id = Guid.NewGuid(), cartId, widgetId, added, available, limit, now }) == 1;
        }
        catch (PostgresException ex) when (ex is { SqlState: PostgresErrorCodes.ForeignKeyViolation, ConstraintName: "cart_items_cart_id_fkey" })
        {
            // The cart was merged or checked out since the caller read it. Nothing was added, which is
            // what false says. Names the constraint, so that a missing widget is still an error.
            return false;
        }
    }

    public async Task<CartMerge> TryMergeAsync(
        Guid guestCartId,
        Guid userId,
        Func<IReadOnlyList<CartItem>, IReadOnlyList<CartItem>, IReadOnlyDictionary<Guid, int>?> decide,
        DateTimeOffset now,
        CancellationToken ct)
    {
        using var db = await factory.OpenAsync(ct);

        // Every return before the commit leaves both carts as they were: disposing rolls back.
        using var tx = db.BeginTransaction();

        // The guest's row before the shopper's, always. A cart never changes from one kind to the other,
        // so two merges cannot each hold the row the other wants. "for update" also makes an insert into
        // the guest cart wait, because its foreign key needs this row, and then fail.
        var guestCart = await db.QuerySingleOrDefaultAsync<Guid?>(new CommandDefinition(
            "select id from carts where id = @guestCartId and user_id is null for update",
            new { guestCartId }, tx, cancellationToken: ct));
        if (guestCart is null)
        {
            return CartMerge.Changed;
        }

        // Finds or makes the shopper's cart and locks it either way. This lock is weaker: it makes other
        // merges and a checkout's delete wait, but not an insert into the cart. One that waited here for
        // the row, while the loop below waited for its line, would be a deadlock.
        var userCart = await db.QuerySingleAsync<Guid>(new CommandDefinition(
            @"insert into carts (id, user_id, created_at, updated_at) values (@Id, @userId, @now, @now)
              on conflict (user_id) where user_id is not null do update set updated_at = excluded.updated_at
              returning id",
            new { Id = Guid.NewGuid(), userId, now }, tx, cancellationToken: ct));

        // Asked only now that both rows are locked. Placing an order locks its cart too, so one that is
        // under way has either finished and is seen here, or finds its cart gone.
        if (await db.ExecuteScalarAsync<bool>(new CommandDefinition(
            "select exists (select 1 from orders where cart_id = any(@cartIds) and status = any(@Live))",
            new { cartIds = new[] { guestCartId, userCart }, OrderRows.Live }, tx, cancellationToken: ct)))
        {
            return CartMerge.OrderPending;
        }

        // The lines need locks of their own: changing the quantity of one does not touch its cart's row.
        var lines = (await db.QueryAsync<CartItem>(new CommandDefinition(
            $"select {ItemColumns} from cart_items where cart_id = any(@cartIds) order by added_at for update",
            new { cartIds = new[] { guestCartId, userCart } }, tx, cancellationToken: ct))).ToLookup(i => i.CartId);
        var userItems = lines[userCart].ToList();

        if (decide(lines[guestCartId].ToList(), userItems) is not { } quantities)
        {
            return CartMerge.Changed;
        }

        foreach (var (widgetId, quantity) in quantities)
        {
            // "seen" is null for a line the cart did not have. If one has been inserted since, it
            // matches nothing, so the quantity that was decided without it is not written over it.
            var seen = userItems.FirstOrDefault(i => i.WidgetId == widgetId)?.Quantity;
            var written = await db.ExecuteAsync(new CommandDefinition(
                @"insert into cart_items (id, cart_id, widget_id, quantity, added_at)
                  values (@Id, @userCart, @widgetId, @quantity, @now)
                  on conflict (cart_id, widget_id) do update set quantity = excluded.quantity
                  where cart_items.quantity = @seen",
                new { Id = Guid.NewGuid(), userCart, widgetId, quantity, seen, now }, tx, cancellationToken: ct));
            if (written == 0)
            {
                return CartMerge.Changed;
            }
        }

        await db.ExecuteAsync(new CommandDefinition(
            "delete from carts where id = @guestCartId", new { guestCartId }, tx, cancellationToken: ct));
        tx.Commit();
        return CartMerge.Merged;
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
            $"select {ItemColumns} from cart_items where cart_id = @cartId order by added_at",
            new { cartId = cart.Id }, cancellationToken: ct));
        cart.Items = items.ToList();
    }
}
