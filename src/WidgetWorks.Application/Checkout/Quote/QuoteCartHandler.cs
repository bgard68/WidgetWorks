using WidgetWorks.Application.Abstractions;
using WidgetWorks.Application.Carts;
using WidgetWorks.Application.Checkout.PlaceOrder;
using WidgetWorks.Application.Pricing;
using WidgetWorks.Domain.Common;

namespace WidgetWorks.Application.Checkout.Quote;

/// <param name="RequestedBy">The signed-in caller, or null for a guest. A cart that belongs to an
/// account is only quoted to that account.</param>
public sealed record QuoteCartCommand(Guid CartId, string? StateCode, string? ShippingMethod, Guid? RequestedBy = null);

/// <summary>Order total breakdown. TaxRate is a fraction (e.g. 0.0725 = 7.25%).</summary>
public sealed record OrderQuoteView(
    decimal Subtotal,
    string ShippingMethod,
    decimal Shipping,
    string StateCode,
    decimal TaxRate,
    decimal Tax,
    decimal Total,
    int ItemCount,
    bool IsEmpty);

public sealed class QuoteCartHandler(
    ICartRepository carts,
    IWidgetRepository widgets,
    OrderPricer pricer)
{
    public async Task<Result<OrderQuoteView>> Handle(QuoteCartCommand command, CancellationToken ct)
    {
        var cart = await carts.GetAsync(command.CartId, ct);
        if (cart is null || !CartAccess.IsPermitted(cart, command.RequestedBy))
        {
            // One answer for both, as at checkout: the totals would disclose what is in the basket.
            return Result<OrderQuoteView>.Fail("Cart not found.");
        }

        // No state yet is normal here - the shopper is still filling the form in - but a wrong one
        // would be quoted a tax-free total that checkout then refuses.
        if (!string.IsNullOrWhiteSpace(command.StateCode) && !pricer.ShipsTo(command.StateCode))
        {
            return Result<OrderQuoteView>.Fail(OrderPricer.UnknownStateMessage);
        }

        if (CheckoutValidation.ValidateShippingMethod(command.ShippingMethod) is { } invalid)
        {
            return Result<OrderQuoteView>.Fail(invalid);
        }

        var view = await CartAssembler.BuildAsync(cart, widgets, ct);
        var priced = pricer.Price(view, command.StateCode, command.ShippingMethod);

        return Result<OrderQuoteView>.Success(new OrderQuoteView(
            priced.Subtotal,
            priced.ShippingMethod,
            priced.Shipping,
            priced.StateCode,
            priced.TaxRate,
            priced.Tax,
            priced.Total,
            priced.ItemCount,
            priced.IsEmpty));
    }
}
