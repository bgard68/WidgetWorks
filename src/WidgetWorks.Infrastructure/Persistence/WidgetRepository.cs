using System.Data;
using System.Globalization;
using Dapper;
using WidgetWorks.Application.Abstractions;
using WidgetWorks.Domain.Catalog;

namespace WidgetWorks.Infrastructure.Persistence;

public sealed class WidgetRepository(IDbConnectionFactory factory) : IWidgetRepository
{
    private const string Columns =
        "id, sku, name, description, image_url, price, is_active, quantity_on_hand, quantity_reserved, created_at, updated_at, archived_at";

    private const string InsertSql =
        @"insert into widgets (id, sku, name, description, image_url, price, is_active, quantity_on_hand, quantity_reserved, created_at, updated_at)
          values (@Id, @Sku, @Name, @Description, @ImageUrl, @Price, @IsActive, @QuantityOnHand, @QuantityReserved, @CreatedAt, @UpdatedAt)";

    // Archived widgets are excluded from every listing. GetByIdAsync deliberately
    // still returns them so order history and reporting can resolve a retired widget.
    private const string Filter =
        @"where archived_at is null
            and (@ActiveOnly = false or is_active = true)
            and (@Search is null or name ilike @Pattern or sku ilike @Pattern)
            and (@Category is null or name ilike @CategoryPattern or sku ilike @CategoryPattern)";

    /// <summary>
    /// Sort clauses, chosen by key rather than built from the caller's string - the only safe way to
    /// put user input near an order-by. An unknown key sorts by name, which is the catalogue default.
    /// Every clause ends with name so paging is stable when prices tie; without a total ordering the
    /// same row can appear on two pages.
    /// </summary>
    private static string OrderBy(string? sort) => sort switch
    {
        WidgetSort.PriceAscending => "order by price asc, name asc",
        WidgetSort.PriceDescending => "order by price desc, name asc",
        WidgetSort.Name => "order by name asc",

        // Featured leads with what can actually be bought and pushes sold-out items to the end.
        // This used to happen in the browser over one page, which quietly meant "in stock on this
        // page first"; done here it holds across the whole result set.
        _ => "order by ((quantity_on_hand - quantity_reserved) > 0) desc, name asc",
    };

    /// <summary>Parameters shared by the listing and its count, so the two can never diverge.</summary>
    private static object FilterParameters(WidgetQuery query) => new
    {
        query.ActiveOnly,
        query.Search,
        Pattern = query.Search is null ? null : $"%{query.Search}%",
        query.Category,
        CategoryPattern = query.Category is null ? null : $"%{query.Category}%",
        Limit = query.PageSize,
        query.Offset,
    };

    public async Task<Widget?> GetByIdAsync(Guid id, CancellationToken ct)
    {
        using var db = await factory.OpenAsync(ct);
        return await db.QuerySingleOrDefaultAsync<Widget>(new CommandDefinition(
            $"select {Columns} from widgets where id = @id",
            new { id }, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<Widget>> GetByIdsAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct)
    {
        if (ids.Count == 0)
        {
            return [];
        }

        using var db = await factory.OpenAsync(ct);
        var rows = await db.QueryAsync<Widget>(new CommandDefinition(
            $"select {Columns} from widgets where id = any(@ids)",
            new { ids = ids.ToArray() }, cancellationToken: ct));
        return rows.ToList();
    }

    public async Task<Widget?> GetBySkuAsync(string normalizedSku, CancellationToken ct)
    {
        using var db = await factory.OpenAsync(ct);

        // upper() on both sides, as ux_widgets_sku compares them, so this finds whatever would clash.
        return await db.QuerySingleOrDefaultAsync<Widget>(new CommandDefinition(
            $"select {Columns} from widgets where upper(sku) = upper(@normalizedSku)",
            new { normalizedSku }, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<Widget>> SearchAsync(WidgetQuery query, CancellationToken ct)
    {
        using var db = await factory.OpenAsync(ct);
        var rows = await db.QueryAsync<Widget>(new CommandDefinition(
            $@"select {Columns} from widgets
               {Filter}
               {OrderBy(query.Sort)}
               limit @Limit offset @Offset",
            FilterParameters(query),
            cancellationToken: ct));
        return rows.ToList();
    }

    public async Task<int> CountAsync(WidgetQuery query, CancellationToken ct)
    {
        using var db = await factory.OpenAsync(ct);
        return await db.ExecuteScalarAsync<int>(new CommandDefinition(
            $@"select count(*) from widgets
               {Filter}",
            FilterParameters(query),
            cancellationToken: ct));
    }

    public async Task AddAsync(Widget widget, CancellationToken ct)
    {
        using var db = await factory.OpenAsync(ct);
        await db.ExecuteAsync(InsertSql, widget);
    }

    public async Task<bool> TryAddAsync(Widget widget, CancellationToken ct)
    {
        using var db = await factory.OpenAsync(ct);

        // Names the index, so that any other violation is still an error.
        return await db.ExecuteAsync(InsertSql + " on conflict (upper(sku)) do nothing", widget) == 1;
    }

    public async Task<bool> UpdateDetailsAsync(Widget widget, CancellationToken ct)
    {
        using var db = await factory.OpenAsync(ct);
        return await db.ExecuteAsync(new CommandDefinition(
            @"update widgets set name = @Name, description = @Description, image_url = @ImageUrl,
                 price = @Price, is_active = @IsActive, updated_at = @UpdatedAt
              where id = @Id and archived_at is null",
            widget, cancellationToken: ct)) == 1;
    }

    public async Task<bool> SetVisibilityAsync(Guid id, bool isActive, DateTimeOffset now, CancellationToken ct)
    {
        using var db = await factory.OpenAsync(ct);
        return await db.ExecuteAsync(new CommandDefinition(
            @"update widgets set is_active = @IsActive, updated_at = @Now
              where id = @Id and archived_at is null",
            new { Id = id, IsActive = isActive, Now = now }, cancellationToken: ct)) == 1;
    }

    public async Task<int?> AdjustStockAsync(Guid id, int delta, DateTimeOffset now, CancellationToken ct)
    {
        using var db = await factory.OpenAsync(ct);
        return await AdjustStockAsync(db, null, id, delta, now, ct);
    }

    public async Task<KeyedStockAdjustment> AdjustStockOnceAsync(Guid id, int delta, StockAdjustmentKey key, DateTimeOffset now, CancellationToken ct)
    {
        using var db = await factory.OpenAsync(ct);
        using var tx = db.BeginTransaction();

        // A copy of the request waits here, on the primary key, until this transaction ends. Marked
        // completed from the start because nobody else can see the row before it is.
        var inserted = await db.ExecuteAsync(new CommandDefinition(
            IdempotencyStore.ClaimSql,
            new { key.Scope, key.Key, key.RequestHash, Status = IdempotencyStore.Completed, Now = now },
            tx, cancellationToken: ct));

        if (inserted == 0)
        {
            // Throws if a retention purge deleted the row since the insert found it, which takes a key a
            // day old. Nothing has changed then, and the same request can be sent again.
            var earlier = await db.QuerySingleAsync<IdempotencyStore.ClaimRow>(new CommandDefinition(
                IdempotencyStore.ReadSql, new { key.Scope, key.Key }, tx, cancellationToken: ct));

            return string.Equals(earlier.RequestHash, key.RequestHash, StringComparison.Ordinal)
                ? new KeyedStockAdjustment(IdempotencyClaim.Replay, int.Parse(earlier.ResponseBody!, CultureInfo.InvariantCulture))
                : new KeyedStockAdjustment(IdempotencyClaim.PayloadMismatch, null);
        }

        var available = await AdjustStockAsync(db, tx, id, delta, now, ct);
        if (available is null)
        {
            // Frees the key: a refusal is not remembered, so the same request can succeed later.
            tx.Rollback();
            return new KeyedStockAdjustment(IdempotencyClaim.Claimed, null);
        }

        await db.ExecuteAsync(new CommandDefinition(
            @"update idempotency_keys set response_body = @Response, completed_at = @Now
              where scope = @Scope and key = @Key",
            new { key.Scope, key.Key, Response = available.Value.ToString(CultureInfo.InvariantCulture), Now = now },
            tx, cancellationToken: ct));

        tx.Commit();
        return new KeyedStockAdjustment(IdempotencyClaim.Claimed, available);
    }

    private static Task<int?> AdjustStockAsync(IDbConnection db, IDbTransaction? tx, Guid id, int delta, DateTimeOffset now, CancellationToken ct)
        // The guards are predicates on the row's current value, not on a copy the caller read
        // earlier, so a reservation taken in between is respected rather than trampled. RETURNING
        // hands back the availability the change actually produced. They add up as bigint, because a
        // delta near the limit of an integer would otherwise be an error instead of a refusal.
        => db.ExecuteScalarAsync<int?>(new CommandDefinition(
            @"update widgets
                 set quantity_on_hand = quantity_on_hand + @Delta, updated_at = @Now
               where id = @Id
                 and archived_at is null
                 and quantity_on_hand::bigint + @Delta between 0 and 2147483647
                 and quantity_on_hand::bigint + @Delta >= quantity_reserved
               returning quantity_on_hand - quantity_reserved",
            new { Id = id, Delta = delta, Now = now }, tx, cancellationToken: ct));

    public async Task ArchiveAsync(Guid id, DateTimeOffset archivedAt, CancellationToken ct)
    {
        using var db = await factory.OpenAsync(ct);
        await db.ExecuteAsync(new CommandDefinition(
            @"update widgets set is_active = false, archived_at = @ArchivedAt, updated_at = @ArchivedAt
              where id = @Id",
            new { Id = id, ArchivedAt = archivedAt }, cancellationToken: ct));
    }

    public async Task<int> CountOrderLinesAsync(Guid widgetId, CancellationToken ct)
    {
        using var db = await factory.OpenAsync(ct);
        return await db.ExecuteScalarAsync<int>(new CommandDefinition(
            "select count(*) from order_items where widget_id = @widgetId",
            new { widgetId }, cancellationToken: ct));
    }

    public async Task DeleteAsync(Guid id, CancellationToken ct)
    {
        using var db = await factory.OpenAsync(ct);
        await db.ExecuteAsync("delete from widgets where id = @id", new { id });
    }
}
