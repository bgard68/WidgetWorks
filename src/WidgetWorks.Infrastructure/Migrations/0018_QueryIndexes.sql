-- Indexes for queries that read a whole table once there are many orders.

-- A payment webhook finds its order by the provider's reference. Not unique: nothing has ever
-- promised that, and a repeat in the existing rows would stop the migration.
create index if not exists ix_orders_payment_reference
    on orders (payment_provider, payment_reference)
    where payment_reference is not null;

-- The newest orders first, for the admin list.
create index if not exists ix_orders_created_at on orders (created_at desc);

-- "Has this widget ever been ordered?", and the foreign key check when one is deleted.
create index if not exists ix_order_items_widget on order_items (widget_id);

-- The unique constraint on (cart_id, widget_id) already finds a cart's items by cart_id.
drop index if exists ix_cart_items_cart;
