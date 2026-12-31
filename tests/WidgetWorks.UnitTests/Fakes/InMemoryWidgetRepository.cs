using WidgetWorks.Application.Abstractions;
using WidgetWorks.Domain.Catalog;

namespace WidgetWorks.UnitTests.Fakes;

public sealed class InMemoryWidgetRepository : IWidgetRepository
{
    public readonly Dictionary<Guid, Widget> Store = new();

    /// <summary>Order lines per widget id — drives the delete-vs-archive decision.</summary>
    public readonly Dictionary<Guid, int> OrderLines = new();

    public Task<Widget?> GetByIdAsync(Guid id, CancellationToken ct)
        => Task.FromResult(Store.TryGetValue(id, out var w) ? w : null);

    public Task<Widget?> GetBySkuAsync(string normalizedSku, CancellationToken ct)
        => Task.FromResult(Store.Values.FirstOrDefault(w => string.Equals(w.Sku, normalizedSku, StringComparison.OrdinalIgnoreCase)));

    public Task<IReadOnlyList<Widget>> GetByIdsAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<Widget>>(Store.Values.Where(w => ids.Contains(w.Id)).ToList());

    public Task<IReadOnlyList<Widget>> SearchAsync(WidgetQuery query, CancellationToken ct)
    {
        var items = Filter(query)
            .OrderBy(w => w.Name, StringComparer.Ordinal)
            .Skip(query.Offset)
            .Take(query.PageSize)
            .ToList();
        return Task.FromResult<IReadOnlyList<Widget>>(items);
    }

    public Task<int> CountAsync(WidgetQuery query, CancellationToken ct)
        => Task.FromResult(Filter(query).Count());

    public Task AddAsync(Widget widget, CancellationToken ct)
    {
        Store[widget.Id] = widget;
        return Task.CompletedTask;
    }

    public async Task<bool> TryAddAsync(Widget widget, CancellationToken ct)
    {
        if (await GetBySkuAsync(widget.Sku, ct) is not null)
        {
            return false;
        }

        Store[widget.Id] = widget;
        return true;
    }

    /// <summary>Runs just before a widget is edited: what someone else did since the caller read it.</summary>
    public Action? BeforeUpdate { get; set; }

    /// <summary>The keyed adjustments that went through, as the idempotency ledger would hold them.</summary>
    public readonly Dictionary<(string Scope, string Key), (string RequestHash, int Available)> StockKeys = new();

    public Task<bool> UpdateDetailsAsync(Widget widget, CancellationToken ct)
    {
        BeforeUpdate?.Invoke();

        // Copies the editable fields onto the stored row rather than replacing it. Swapping the
        // whole object would reintroduce the defect this split exists to fix: the caller's copy
        // carries the stock it read earlier, which would overwrite a reservation taken since.
        if (!Store.TryGetValue(widget.Id, out var stored) || stored.IsArchived)
        {
            return Task.FromResult(false);
        }

        stored.Name = widget.Name;
        stored.Description = widget.Description;
        stored.ImageUrl = widget.ImageUrl;
        stored.Price = widget.Price;
        stored.IsActive = widget.IsActive;
        stored.UpdatedAt = widget.UpdatedAt;
        return Task.FromResult(true);
    }

    public Task<bool> SetVisibilityAsync(Guid id, bool isActive, DateTimeOffset now, CancellationToken ct)
    {
        if (!Store.TryGetValue(id, out var stored) || stored.IsArchived)
        {
            return Task.FromResult(false);
        }

        stored.IsActive = isActive;
        stored.UpdatedAt = now;
        return Task.FromResult(true);
    }

    public async Task<KeyedStockAdjustment> AdjustStockOnceAsync(Guid id, int delta, StockAdjustmentKey key, DateTimeOffset now, CancellationToken ct)
    {
        if (StockKeys.TryGetValue((key.Scope, key.Key), out var earlier))
        {
            return earlier.RequestHash == key.RequestHash
                ? new KeyedStockAdjustment(IdempotencyClaim.Replay, earlier.Available)
                : new KeyedStockAdjustment(IdempotencyClaim.PayloadMismatch, null);
        }

        var available = await AdjustStockAsync(id, delta, now, ct);
        if (available is { } left)
        {
            StockKeys[(key.Scope, key.Key)] = (key.RequestHash, left);
        }

        return new KeyedStockAdjustment(IdempotencyClaim.Claimed, available);
    }

    public Task<int?> AdjustStockAsync(Guid id, int delta, DateTimeOffset now, CancellationToken ct)
    {
        if (!Store.TryGetValue(id, out var stored) || stored.IsArchived)
        {
            return Task.FromResult<int?>(null);
        }

        var newOnHand = stored.QuantityOnHand + delta;
        if (newOnHand < 0 || newOnHand < stored.QuantityReserved)
        {
            return Task.FromResult<int?>(null);
        }

        stored.QuantityOnHand = newOnHand;
        stored.UpdatedAt = now;
        return Task.FromResult<int?>(stored.QuantityAvailable);
    }

    public Task ArchiveAsync(Guid id, DateTimeOffset archivedAt, CancellationToken ct)
    {
        if (Store.TryGetValue(id, out var stored))
        {
            stored.IsActive = false;
            stored.ArchivedAt = archivedAt;
            stored.UpdatedAt = archivedAt;
        }

        return Task.CompletedTask;
    }

    public Task<int> CountOrderLinesAsync(Guid widgetId, CancellationToken ct)
        => Task.FromResult(OrderLines.TryGetValue(widgetId, out var n) ? n : 0);

    public Task DeleteAsync(Guid id, CancellationToken ct)
    {
        Store.Remove(id);
        return Task.CompletedTask;
    }

    private IEnumerable<Widget> Filter(WidgetQuery query)
    {
        IEnumerable<Widget> q = Store.Values.Where(w => !w.IsArchived);
        if (query.ActiveOnly)
        {
            q = q.Where(w => w.IsActive);
        }

        if (query.Search is not null)
        {
            q = q.Where(w =>
                w.Name.Contains(query.Search, StringComparison.OrdinalIgnoreCase) ||
                w.Sku.Contains(query.Search, StringComparison.OrdinalIgnoreCase));
        }

        return q;
    }
}
