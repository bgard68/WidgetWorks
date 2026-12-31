using System.Globalization;
using WidgetWorks.Application.Abstractions;
using WidgetWorks.Application.Idempotency;
using WidgetWorks.Domain.Common;

namespace WidgetWorks.Application.Catalog.Inventory;

/// <summary>
/// The answer to a stock adjustment: what is left to sell, or why it was refused.
/// </summary>
/// <param name="Replayed">True when an earlier copy of the request made the change and this one only read its answer.</param>
/// <param name="ConflictCode">Set when the key, not the change, is the problem.</param>
public sealed record InventoryAdjustmentResult(Result<int> Available, bool Replayed = false, string? ConflictCode = null);

/// <summary>
/// Makes a stock adjustment safe to send twice.
///
/// A delta is not repeatable: sent again because the answer was lost, +10 becomes +20. With a key, the
/// repeat is recognised and answered with what the first one did. Unlike checkout, nothing outside the
/// database is involved, so the key and the change commit together and no key is ever left in progress.
///
/// Without a key the adjustment runs as it always has.
/// </summary>
public sealed class IdempotentInventoryAdjustment(
    AdjustInventoryHandler inner,
    IWidgetRepository widgets,
    IdempotencyOptions options,
    TimeProvider clock)
{
    public async Task<InventoryAdjustmentResult> Handle(string? idempotencyKey, AdjustInventoryCommand command, CancellationToken ct)
    {
        var key = IdempotencyKey.Normalize(idempotencyKey);
        if (key is null)
        {
            return new InventoryAdjustmentResult(await inner.Handle(command, ct));
        }

        if (IdempotencyKey.Validate(key, options.MaxKeyLength) is { } invalid)
        {
            return new InventoryAdjustmentResult(Result<int>.Fail(invalid));
        }

        // The delta is the whole request besides the widget, which the scope names. It is a number and
        // not anyone's personal data, so it is stored as it is rather than hashed.
        var ledgerKey = new StockAdjustmentKey(
            $"stock:{command.Id:N}",
            key,
            command.QuantityOnHandDelta.ToString(CultureInfo.InvariantCulture));

        var adjustment = await widgets.AdjustStockOnceAsync(
            command.Id, command.QuantityOnHandDelta, ledgerKey, clock.GetUtcNow(), ct);

        if (adjustment.Claim == IdempotencyClaim.PayloadMismatch)
        {
            return new InventoryAdjustmentResult(
                Result<int>.Fail(IdempotencyKey.ReusedMessage), ConflictCode: IdempotencyKey.ReusedCode);
        }

        if (adjustment.Available is { } available)
        {
            return new InventoryAdjustmentResult(
                Result<int>.Success(available), Replayed: adjustment.Claim == IdempotencyClaim.Replay);
        }

        // The reason is looked up only now, not before the change as without a key: a retry of a change
        // that emptied the shelf would otherwise be told there is too little stock to repeat it.
        var widget = await widgets.GetByIdAsync(command.Id, ct);
        return new InventoryAdjustmentResult(Result<int>.Fail(
            AdjustInventoryHandler.WhyRefused(widget, command.QuantityOnHandDelta) ?? AdjustInventoryHandler.BelowReserved));
    }
}
