using WidgetWorks.Application.Abstractions;
using WidgetWorks.Domain.Carts;
using WidgetWorks.Domain.Catalog;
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

        if (guest.UserId is { } owner)
        {
            // Not a guest cart. The website keeps the cart id through sign-out, so signing back in sends
            // the shopper's own cart, and that is already the answer. Anyone else's is never merged.
            return owner == command.UserId
                ? Result<CartView>.Success(await CartAssembler.BuildAsync(guest, widgets, ct))
                : Result<CartView>.Fail("Cart not found.");
        }

        while (guest is not null)
        {
            var outcome = await TryMergeAsync(guest, command.UserId, ct);
            if (outcome == CartMerge.OrderPending)
            {
                return Result<CartView>.Fail("An order from one of these carts is still being confirmed, so they were not merged.");
            }

            if (outcome == CartMerge.Merged)
            {
                break;
            }

            // Either the guest cart is gone, or one of the two carts gained a line after it was read.
            guest = await carts.GetAsync(command.GuestCartId, ct);
        }

        // Also the answer when the guest cart went between being read and being locked: most likely the
        // same sign-in was sent twice and the other request has just merged it.
        return await carts.GetByUserAsync(command.UserId, ct) is { } current
            ? Result<CartView>.Success(await CartAssembler.BuildAsync(current, widgets, ct))
            : Result<CartView>.Fail("Guest cart not found.");
    }

    private async Task<CartMerge> TryMergeAsync(Cart guest, Guid userId, CancellationToken ct)
    {
        // Looked up before the merge rather than inside it, so that its transaction never waits for a
        // second database connection.
        var lookedUp = guest.Items.Select(i => i.WidgetId).ToHashSet();
        var found = (await widgets.GetByIdsAsync(lookedUp, ct)).ToDictionary(w => w.Id);

        return await carts.TryMergeAsync(
            guest.Id,
            userId,
            (guestItems, userItems) => guestItems.All(i => lookedUp.Contains(i.WidgetId))
                ? MergedQuantities(guestItems, userItems, found)
                : null,
            clock.GetUtcNow(),
            ct);
    }

    /// <summary>The quantity of each line of the user's cart that the guest's items change.</summary>
    private static Dictionary<Guid, int> MergedQuantities(
        IReadOnlyList<CartItem> guestItems, IReadOnlyList<CartItem> userItems, Dictionary<Guid, Widget> found)
    {
        var quantities = new Dictionary<Guid, int>();

        // The user's cart as it will stand after each line, so every line is limited by the ones
        // merged before it.
        var merged = userItems.ToList();
        foreach (var item in guestItems)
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

            quantities[item.WidgetId] = desired;
            merged.RemoveAll(i => i.WidgetId == item.WidgetId);
            merged.Add(new CartItem { WidgetId = item.WidgetId, Quantity = desired });
        }

        return quantities;
    }
}
