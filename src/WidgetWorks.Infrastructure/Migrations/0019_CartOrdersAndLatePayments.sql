-- Which cart an order was made from, so one cart can never have two live orders.
--
-- An idempotency key stops a repeat of the same request. It cannot stop a shopper who reloads the page
-- after an error, because the reloaded page makes a new key, and the first attempt may already have
-- charged the card. The cart is what the two attempts still have in common.
--
-- No foreign key: paying deletes the cart, and the order has to outlive it. Orders from before this
-- column have null here and are left alone.
alter table orders add column if not exists cart_id uuid;

-- Only the statuses in which money may be, or has been, taken for the cart. A failed payment frees it,
-- so the shopper can try again. Later statuses are left out on purpose: they are only reached from
-- these, and a failed order whose late payment is refunded must be able to become Refunded while a
-- second, successful order from the same cart exists.
create unique index if not exists ux_orders_live_cart
    on orders (cart_id)
    where cart_id is not null and status in ('Pending', 'AwaitingPayment', 'Paid');

-- When the provider reported a payment for an order that had already failed. The money is the
-- customer's, the goods may have been sold to somebody else, and only a person can decide what happens.
alter table orders add column if not exists late_payment_at timestamptz;

create index if not exists ix_orders_late_payment
    on orders (late_payment_at)
    where late_payment_at is not null;
