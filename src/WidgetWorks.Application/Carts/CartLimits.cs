using WidgetWorks.Domain.Carts;

namespace WidgetWorks.Application.Carts;

/// <summary>
/// How much one order may take, in one place for add, update, merge and checkout.
///
/// Stock used to be the only limit, so a single guest order could buy every unit of every widget and
/// leave the shop empty for everyone else. Checkout is the check that counts, because it is the one
/// that reserves stock; the cart operations apply the same rule so a shopper hears about it while
/// filling the cart rather than when paying.
///
/// Ten per line is what the product page already offers. The smallest stock in the demo catalogue is
/// 45, so no single order can sell a widget out.
/// </summary>
public static class CartLimits
{
    public const int MaxUnitsPerLine = 10;

    public const int MaxUnitsPerCart = 50;

    public const int MaxLinesPerCart = 20;

    public static string Message =>
        $"One order can hold up to {MaxUnitsPerLine} of each widget, {MaxLinesPerCart} different widgets and {MaxUnitsPerCart} items in total.";

    /// <summary>The largest quantity <paramref name="widgetId"/> may have, given the cart's other lines.</summary>
    public static int LargestQuantity(IReadOnlyCollection<CartItem> items, Guid widgetId)
    {
        var others = items.Where(i => i.WidgetId != widgetId).ToList();
        if (others.Count >= MaxLinesPerCart)
        {
            return 0;
        }

        // Summed as long: a cart filled before the limits existed can hold any quantity stock allowed.
        return (int)Math.Clamp(MaxUnitsPerCart - others.Sum(i => (long)i.Quantity), 0, MaxUnitsPerLine);
    }

    /// <summary>
    /// Whether setting a line to <paramref name="quantity"/> has to be refused. Taking units out is
    /// always allowed, so a cart already over the limit can be brought back under it one step at a time.
    /// </summary>
    public static bool Refuses(Cart cart, Guid widgetId, int quantity)
    {
        var current = cart.Items.FirstOrDefault(i => i.WidgetId == widgetId)?.Quantity ?? 0;
        return quantity > current && quantity > LargestQuantity(cart.Items, widgetId);
    }

    /// <summary>Whether the cart as a whole is too much for one order.</summary>
    public static bool IsExceededBy(Cart cart)
        => cart.Items.Any(i => i.Quantity > LargestQuantity(cart.Items, i.WidgetId));
}
