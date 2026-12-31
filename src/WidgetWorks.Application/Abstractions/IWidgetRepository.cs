using WidgetWorks.Domain.Catalog;

namespace WidgetWorks.Application.Abstractions;

/// <summary>Filter/paging criteria for catalog listing and search.</summary>
/// <summary>
/// A catalogue listing request. Search and Category are independent narrowings combined with AND,
/// so "turbine" within Mega means both, not either.
/// </summary>
/// <param name="Sort">
/// One of <see cref="WidgetSort"/>. Never interpolated into SQL - the repository maps it through a
/// fixed set of order-by clauses, so an unrecognised value falls back to the default rather than
/// reaching the database.
/// </param>
public sealed record WidgetQuery(
    string? Search,
    bool ActiveOnly,
    int Page,
    int PageSize,
    string? Category = null,
    string? Sort = null)
{
    /// <summary>
    /// Rows to skip. Multiplied as long and capped: in int arithmetic a huge page number wraps
    /// negative, which PostgreSQL refuses, where a page past the end should simply be empty.
    /// </summary>
    public int Offset => (int)Math.Min((Math.Max(1, Page) - 1L) * PageSize, int.MaxValue);
}

/// <summary>The orderings the catalogue offers. Values are part of the API contract.</summary>
public static class WidgetSort
{
    public const string Featured = "featured";
    public const string PriceAscending = "price-asc";
    public const string PriceDescending = "price-desc";
    public const string Name = "name";
}

/// <summary>
/// The caller's key for one stock adjustment, as the idempotency ledger stores it.
/// <paramref name="RequestHash"/> tells a retry from a different change sent under the same key.
/// </summary>
public sealed record StockAdjustmentKey(string Scope, string Key, string RequestHash);

/// <summary>
/// What became of a stock adjustment sent with a key: <see cref="IdempotencyClaim.Claimed"/> when this
/// call decided it, <see cref="IdempotencyClaim.Replay"/> when an earlier one had, or
/// <see cref="IdempotencyClaim.PayloadMismatch"/>. Never in flight, because a copy waits for the first.
/// </summary>
/// <param name="Available">What is left to sell after the change, or null when stock was not changed.</param>
public sealed record KeyedStockAdjustment(IdempotencyClaim Claim, int? Available);

public interface IWidgetRepository
{
    Task<Widget?> GetByIdAsync(Guid id, CancellationToken ct);

    /// <summary>
    /// The widgets with these ids, in no particular order. Hidden and archived ones are included, as
    /// they are by <see cref="GetByIdAsync"/>; an id that matches nothing is left out.
    /// </summary>
    Task<IReadOnlyList<Widget>> GetByIdsAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct);

    /// <summary>Ignores case, because the index that keeps a SKU unique does.</summary>
    Task<Widget?> GetBySkuAsync(string normalizedSku, CancellationToken ct);

    Task<IReadOnlyList<Widget>> SearchAsync(WidgetQuery query, CancellationToken ct);

    Task<int> CountAsync(WidgetQuery query, CancellationToken ct);

    Task AddAsync(Widget widget, CancellationToken ct);

    /// <summary>Adds the widget unless its SKU is taken. False, changing nothing, when it is.</summary>
    Task<bool> TryAddAsync(Widget widget, CancellationToken ct);

    /// <summary>
    /// Saves the editable description of a widget: name, description, image, price and whether it
    /// is listed. Deliberately writes nothing about stock. The previous single writer put every
    /// column in the statement, so a caller that had read the row a moment earlier wrote its stale
    /// quantity_reserved back over a reservation taken in between - an oversell caused by an edit.
    ///
    /// False, changing nothing, when the widget is gone or archived by the time it runs. Otherwise an
    /// edit racing an archive would leave a retired widget listed.
    /// </summary>
    Task<bool> UpdateDetailsAsync(Widget widget, CancellationToken ct);

    /// <summary>
    /// Shows or hides a widget in the store and writes nothing else about it, so it cannot undo an edit
    /// made since the caller loaded the page. False, changing nothing, when the widget is gone or archived.
    /// </summary>
    Task<bool> SetVisibilityAsync(Guid id, bool isActive, DateTimeOffset now, CancellationToken ct);

    /// <summary>
    /// Applies a signed delta to on-hand stock and returns the resulting availability, or null when
    /// the row no longer satisfies the rules - archived, gone, or the delta would take on-hand below
    /// zero or below what is already reserved.
    ///
    /// The arithmetic and both guards run inside the statement rather than in the caller, so a
    /// reservation taken between reading and writing is accounted for instead of overwritten, and
    /// two concurrent adjustments both count.
    /// </summary>
    Task<int?> AdjustStockAsync(Guid id, int delta, DateTimeOffset now, CancellationToken ct);

    /// <summary>
    /// <see cref="AdjustStockAsync"/>, at most once per key. The key and the stock change commit
    /// together, so a key never exists without its change or the other way round: a copy of the request
    /// that arrives meanwhile waits for the first and is given its answer. A refused change leaves the
    /// key free.
    /// </summary>
    Task<KeyedStockAdjustment> AdjustStockOnceAsync(Guid id, int delta, StockAdjustmentKey key, DateTimeOffset now, CancellationToken ct);

    /// <summary>Retires a widget from sale, keeping the row so past orders still resolve.</summary>
    Task ArchiveAsync(Guid id, DateTimeOffset archivedAt, CancellationToken ct);

    /// <summary>How many order lines reference this widget — zero means it can be deleted outright.</summary>
    Task<int> CountOrderLinesAsync(Guid widgetId, CancellationToken ct);

    /// <summary>Permanently removes a widget. Only safe when it has no order history.</summary>
    Task DeleteAsync(Guid id, CancellationToken ct);
}
