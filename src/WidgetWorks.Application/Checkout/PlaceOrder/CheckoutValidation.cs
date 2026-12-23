using WidgetWorks.Domain.Common;

namespace WidgetWorks.Application.Checkout.PlaceOrder;

/// <summary>
/// Length and character limits for the text a shopper sends with an order. Generous for a real
/// address, and there because the columns behind them have no limit of their own.
/// </summary>
internal static class CheckoutValidation
{
    /// <summary>The reason the text does not fit, or null when all of it does.</summary>
    public static string? Validate(ShippingAddressInput ship, string? shippingMethod, string? paymentToken)
        => Check("Name", ship.Name, 100)
            ?? Check("Address line 1", ship.Line1, 200)
            ?? Check("Address line 2", ship.Line2, 200)
            ?? Check("City", ship.City, 100)
            ?? Check("Postal code", ship.PostalCode, 20)
            ?? Check("Country", ship.Country, 60)
            ?? ValidateShippingMethod(shippingMethod)
            ?? Check("Payment token", paymentToken, 255);

    public static string? ValidateShippingMethod(string? shippingMethod) => Check("Shipping method", shippingMethod, 50);

    // Trimmed because the order stores it trimmed, so a pasted trailing line break is harmless.
    private static string? Check(string label, string? value, int max)
        => InputText.IsAcceptable(value?.Trim(), max)
            ? null
            : $"{label} must be at most {max} characters, with no line breaks or control characters.";
}
