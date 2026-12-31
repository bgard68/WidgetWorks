using Microsoft.Extensions.Logging;
using WidgetWorks.Application.Abstractions;
using WidgetWorks.Application.Carts;
using WidgetWorks.Application.Notifications;
using WidgetWorks.Application.Pricing;
using WidgetWorks.Domain.Common;
using WidgetWorks.Domain.Orders;
using WidgetWorks.Domain.Users;

namespace WidgetWorks.Application.Checkout.PlaceOrder;

public sealed record ShippingAddressInput(string Name, string Line1, string? Line2, string City, string State, string PostalCode, string? Country);

public sealed record CheckoutCommand(
    Guid CartId,
    Guid? UserId,
    string Email,
    ShippingAddressInput ShipTo,
    string? ShippingMethod,
    string? PaymentToken);

public sealed record CheckoutResult(
    string OrderNumber,
    Guid OrderId,
    string Status,
    decimal Total,
    string PaymentProvider,
    string PaymentReference,
    string? ClientSecret = null,
    string? NextActionUrl = null);

/// <summary>
/// What ties a checkout to its idempotency key. <paramref name="OrderId"/> is the same for every copy of
/// the request, so the orders table can hold only one of them. After <paramref name="PlaceBefore"/>
/// this copy must not start an order, because another may since have taken the key over.
/// </summary>
public sealed record CheckoutAttempt(Guid OrderId, DateTimeOffset PlaceBefore);

/// <summary>
/// Places an order: re-prices the cart server-side (never trusting client totals), reserves stock and
/// persists a pending order atomically, then authorizes payment. A synchronous success finalizes
/// immediately (clears the cart, emails a receipt); a decline releases the reservation; an asynchronous
/// authorization parks the order in AwaitingPayment until a provider webhook settles it.
/// </summary>
public sealed class CheckoutHandler(
    ICartRepository carts,
    IWidgetRepository widgets,
    IOrderRepository orders,
    OrderPricer pricer,
    IPaymentGateway payments,
    IEmailSender email,
    IReconciliationSignal reconciliation,
    TimeProvider clock,
    ILogger<CheckoutHandler> logger)
{
    /// <summary>Another copy of this request has the order, or may have. Nothing was placed or charged here.</summary>
    public const string StillRunning = "Another copy of this checkout is still being processed.";

    /// <summary>The order this key placed was for somebody else's request.</summary>
    public const string OrderIsNotTheirs = "This order was placed by a different request.";

    private readonly PaymentOutcomeRecorder _outcome = new(reconciliation, logger);

    /// <summary>
    /// The cart already has an order that is waiting for its payment, or has been paid. Its number is
    /// named because a guest has no other way to find it.
    /// </summary>
    public static string CartAlreadyOrdered(string orderNumber)
        => $"Order {orderNumber} was already placed from this cart, so we have not placed another one or charged you again. "
            + "You can check it under \"Track an order\" with that number and the email address you gave for that order. "
            + "It may take a few minutes to show whether the payment went through.";

    /// <summary>One answer for "no such cart" and "not yours", so that a cart id tells nobody whose it is.</summary>
    private const string CartNotFound = "Cart not found.";

    /// <summary>
    /// What became of the order an earlier copy of this request placed, or null when it placed none.
    /// Reads and tidies up only: it never places an order and never charges.
    /// </summary>
    public async Task<Result<CheckoutResult>?> FindEarlierAsync(Guid orderId, CheckoutCommand command, CancellationToken ct)
    {
        var order = await orders.GetByIdAsync(orderId, ct);
        if (order is null)
        {
            return null;
        }

        // Normally the key's stored fingerprint has settled this already. Once the key has been purged
        // there is none, and the order itself is all there is to compare with.
        if (order.UserId != command.UserId
            || !string.Equals(order.Email, command.Email?.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return Result<CheckoutResult>.Fail(OrderIsNotTheirs);
        }

        if (order.Status == OrderStatus.Pending)
        {
            // Nobody has recorded whether the card was charged. The sweep finds out and settles it.
            return Result<CheckoutResult>.Fail(StillRunning);
        }

        if (order.Status == OrderStatus.PaymentFailed)
        {
            return Result<CheckoutResult>.Fail("The payment for this order did not go through. Please try again.");
        }

        // The first attempt may have stopped before clearing the cart, and a basket that has been
        // bought must not be left there to buy again.
        await carts.DeleteAsync(command.CartId, ct);

        return Result<CheckoutResult>.Success(new CheckoutResult(
            order.OrderNumber, order.Id, order.Status, order.Total,
            order.PaymentProvider ?? string.Empty, order.PaymentReference ?? string.Empty));
    }

    public async Task<Result<CheckoutResult>> Handle(CheckoutCommand command, CancellationToken ct, CheckoutAttempt? attempt = null)
    {
        static Result<CheckoutResult> Fail(string error) => Result<CheckoutResult>.Fail(error);

        var normalizedEmail = (command.Email ?? string.Empty).Trim();
        if (!EmailAddressPolicy.IsValid(normalizedEmail))
        {
            return Fail(EmailAddressPolicy.InvalidMessage);
        }

        var ship = command.ShipTo;
        if (ship is null ||
            string.IsNullOrWhiteSpace(ship.Line1) ||
            string.IsNullOrWhiteSpace(ship.City) ||
            string.IsNullOrWhiteSpace(ship.State) ||
            string.IsNullOrWhiteSpace(ship.PostalCode))
        {
            return Fail("A complete shipping address is required.");
        }

        if (CheckoutValidation.Validate(ship, command.ShippingMethod, command.PaymentToken) is { } invalid)
        {
            return Fail(invalid);
        }

        if (!pricer.ShipsTo(ship.State))
        {
            return Fail(OrderPricer.UnknownStateMessage);
        }

        var cart = await carts.GetAsync(command.CartId, ct);
        if (cart is null)
        {
            // The cart goes once its order is paid, or may be. Someone who never saw the answer and tries
            // again needs the order's number, not the news that the cart has gone.
            return Fail(await orders.GetLiveOrderNumberAsync(command.CartId, ct) is { } ordered
                ? CartAlreadyOrdered(ordered)
                : CartNotFound);
        }

        if (!CartAccess.IsPermitted(cart, command.UserId))
        {
            // Checking out someone else's basket would disclose its contents in the resulting order.
            return Fail(CartNotFound);
        }

        var view = await CartAssembler.BuildAsync(cart, widgets, ct);
        if (view.ItemCount == 0)
        {
            return Fail("Your cart is empty.");
        }

        if (CartLimits.IsExceededBy(cart))
        {
            return Fail(CartLimits.Message);
        }

        // Re-price server-side; never trust client-supplied totals.
        var priced = pricer.Price(view, ship.State, command.ShippingMethod);

        var now = clock.GetUtcNow();
        var order = OrderDraft.Create(view, priced, ship, normalizedEmail, command.UserId, now, attempt?.OrderId ?? Guid.NewGuid(), Guid.NewGuid);

        // Named on the order before the charge, for the one case nothing below can cover: the process
        // dying in between. It tells the sweep there is a provider to ask before the stock is released.
        order.PaymentProvider = payments.KeepsChargeHistory ? payments.Name : null;

        // From here to the end the caller's token is deliberately not used. It is cancelled when the
        // shopper's connection drops, and stopping between reserving stock and recording the payment
        // leaves an order nobody settles, possibly over a charge that was taken. Each step still has
        // its own limit: the database command timeout and the payment client's.
        var settle = CancellationToken.None;

        if (attempt is not null && clock.GetUtcNow() >= attempt.PlaceBefore)
        {
            return Fail(StillRunning);
        }

        var placed = await orders.TryPlaceAsync(order, settle);
        if (!placed)
        {
            // Not placed because another copy of this request got there first: that copy charges, and
            // this one must not.
            if (attempt is not null && await orders.GetByIdAsync(order.Id, settle) is not null)
            {
                return Fail(StillRunning);
            }

            // Another attempt on the same cart, under another key or none: a reloaded page, usually. Its
            // charge may have gone through without our being able to record it, so this one must not charge.
            if (await orders.GetLiveOrderNumberAsync(cart.Id, settle) is { } live)
            {
                return Fail(CartAlreadyOrdered(live));
            }

            // Merged into the shopper's own cart by a sign-in, since it was read above.
            if (await carts.GetAsync(cart.Id, settle) is null)
            {
                return Fail(CartNotFound);
            }

            return Fail("One or more items are no longer available in the requested quantity.");
        }

        var payment = await payments.ChargeAsync(
            new PaymentRequest(order.OrderNumber, order.Total, "usd", order.Email, command.PaymentToken), settle);

        // Every status not named here is handled as unconfirmed, so one added later can never fall
        // through to the paid path at the bottom.
        if (payment.Status is not (PaymentStatus.Succeeded or PaymentStatus.Pending or PaymentStatus.Declined))
        {
            // The provider never said what happened, so the money may already be gone. Treating this
            // as a decline would release the reservation and tell the customer their payment failed —
            // the one mistake worth engineering around here. Park it instead: the reservation stays
            // put, the stale sweep leaves it alone, and reconciliation settles it from the provider's
            // own record. The cart goes with it: the order is the record now, and if reconciliation
            // finds that it failed, they add the items again.
            var parked = await _outcome.RecordAsync(order.OrderNumber, () => orders.MarkPaymentUnconfirmedAsync(order.Id, payment.Provider, clock.GetUtcNow(), settle));

            if (!parked)
            {
                return Fail("The payment could not be confirmed. Please check your orders before retrying.");
            }

            // Tell the reconciler now rather than leaving it to find out on its next sweep. This order
            // is holding stock over a charge that may have been taken, so minutes matter.
            reconciliation.Notify();

            order.Status = OrderStatus.AwaitingPayment;

            logger.LogError(
                "Order {OrderNumber} placed with an unconfirmed charge at {Provider}; awaiting reconciliation. {Error}",
                order.OrderNumber,
                payment.Provider,
                payment.Error);

            return Result<CheckoutResult>.Success(new CheckoutResult(
                order.OrderNumber, order.Id, OrderStatus.AwaitingPayment, order.Total,
                payment.Provider, string.Empty));
        }

        if (payment.Status == PaymentStatus.Declined)
        {
            // Discarded deliberately. False means that the order is already settled: an earlier try was
            // applied and only its reply was lost, or a webhook came first. The card was declined either way.
            _ = await _outcome.RecordAsync(order.OrderNumber, () => orders.MarkPaymentFailedAsync(order, payment.Error ?? "Payment failed.", clock.GetUtcNow(), settle));
            return Fail(payment.Error ?? "Payment failed.");
        }

        var reference = payment.Reference ?? string.Empty;

        if (payment.Status == PaymentStatus.Pending)
        {
            // Async settlement (redirect/BNPL): keep the reservation, park the order, and let the
            // provider webhook finalize it. The receipt email is sent on confirmation, not here.
            _ = await _outcome.RecordAsync(order.OrderNumber, () => orders.MarkAwaitingPaymentAsync(order.Id, payment.Provider, reference, clock.GetUtcNow(), settle));
            order.Status = OrderStatus.AwaitingPayment;
            await carts.DeleteAsync(cart.Id, settle);

            return Result<CheckoutResult>.Success(new CheckoutResult(
                order.OrderNumber, order.Id, OrderStatus.AwaitingPayment, order.Total,
                payment.Provider, reference, payment.ClientSecret, payment.NextActionUrl));
        }

        // Synchronous success. Marking the order paid takes the cart away with it.
        _ = await _outcome.RecordAsync(order.OrderNumber, () => orders.MarkPaidAsync(order.Id, payment.Provider, reference, clock.GetUtcNow(), settle));
        order.Status = OrderStatus.Paid;

        try
        {
            await email.SendAsync(EmailTemplates.OrderReceived(order), settle);
        }
        catch (Exception ex)
        {
            // The card was charged; a notification error must not turn that into a
            // failed checkout. Logged so a missing receipt can be chased.
            logger.LogWarning(
                ex,
                "Receipt email failed for paid order {OrderNumber}; the order stands.",
                order.OrderNumber);
        }

        return Result<CheckoutResult>.Success(new CheckoutResult(
            order.OrderNumber, order.Id, OrderStatus.Paid, order.Total, payment.Provider, reference));
    }
}
