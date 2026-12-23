using WidgetWorks.Application.Abstractions;
using WidgetWorks.Domain.Carts;
using WidgetWorks.Domain.Common;

namespace WidgetWorks.Application.Carts.Merge;

/// <summary>Merges a guest cart into the signed-in user's cart, then discards the guest cart.</summary>
public sealed record MergeCartCommand(Guid UserId, Guid GuestCartId);

public sealed class MergeCartHandler(ICartRepository carts, IWidgetRepository widgets, TimeProvider clock)
{
    public async Task<Result<CartView>> Handle(MergeCartCommand command, CancellationToken ct)
    {
        var guest = await carts.GetAsync(command.GuestCartId, ct);
        if (guest is null)
        {
            return Result<CartView>.Fail("Guest cart not found.");
        }

        // Never merge another registered user's cart.
        if (guest.UserId is { } owner && owner != command.UserId)
        {
            return Result<CartView>.Fail("Cart not found.");
        }

        var now = clock.GetUtcNow();
        var target = await carts.GetByUserAsync(command.UserId, ct) ?? await carts.CreateAsync(command.UserId, ct);

        // The user's cart as it will stand after each line, so every line is limited by the ones
        // merged before it. A copy, because the repositories own the lists they return.
        var merged = target.Items.ToList();

        var found = (await widgets.GetByIdsAsync(guest.Items.Select(i => i.WidgetId).ToList(), ct)).ToDictionary(w => w.Id);
        foreach (var item in guest.Items)
        {
            if (!found.TryGetValue(item.WidgetId, out var widget) || !widget.IsActive)
            {
                continue;
            }

            // Trimmed to the limit rather than refused, as it already was to the stock: this runs
            // while signing in, and a full basket is no reason for that to fail.
            var existing = merged.FirstOrDefault(i => i.WidgetId == item.WidgetId);
            var allowed = Math.Min(widget.QuantityAvailable, CartLimits.LargestQuantity(merged, item.WidgetId));
            var desired = (int)Math.Min((long)(existing?.Quantity ?? 0) + item.Quantity, allowed);
            if (desired <= 0)
            {
                continue;
            }

            // Sets the total rather than adding to it, on purpose: the same guest cart merged twice at
            // once (a sign-in sent twice) would otherwise be counted twice.
            await carts.UpsertItemAsync(target.Id, item.WidgetId, desired, now, ct);
            merged.RemoveAll(i => i.WidgetId == item.WidgetId);
            merged.Add(new CartItem { WidgetId = item.WidgetId, Quantity = desired });
        }

        if (guest.Id != target.Id)
        {
            await carts.DeleteAsync(guest.Id, ct);
        }

        await carts.TouchAsync(target.Id, now, ct);
        var updated = await carts.GetAsync(target.Id, ct);
        return Result<CartView>.Success(await CartAssembler.BuildAsync(updated!, widgets, ct));
    }
}
