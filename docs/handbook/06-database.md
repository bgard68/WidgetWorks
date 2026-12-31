[← Handbook index](README.md) · [Project README](../../README.md)

# 6. Database & schema

## Why PostgreSQL (not SQLite or SQL Server)

### Why not SQLite

SQLite is great for single-user, embedded scenarios, but this app relies on things a
server database does well:

- **Real concurrency & transactions** — checkout **reserves inventory** with a conditional
  `UPDATE … WHERE (on_hand - reserved) >= qty` inside a transaction, with reuse-detection
  on refresh tokens. That needs true multi-writer MVCC and row locking; SQLite is
  single-writer.
- **Rich types** — `uuid` keys, `numeric(12,2)` money (exact, not float), `timestamptz`
  for correct UTC instants, and `boolean`.
- **Expression & partial indexes** — `unique (upper(sku))`, `unique (user_id) where user_id
  is not null` (one cart per registered user, unlimited guest carts), `index (lower(email))`.
- **Procedural guards** — a **PL/pgSQL trigger** enforces the protected demo accounts at the
  data layer (defense in depth), which SQLite can’t express. See
  [Protecting the demo](#protecting-the-demo).
- **Array parameters** — `where order_id = any(@ids)` for efficient batched loads via Npgsql.
- **Production parity** — the dev database matches what you’d run in production, so behavior
  (types, constraints, concurrency) is the same everywhere.

### Why not SQL Server

SQL Server was the other serious candidate, and it could have done the core job: transactions, row
locks, the conditional stock `UPDATE`, filtered unique indexes, triggers, and `uniqueidentifier` /
`decimal` / `datetimeoffset` types all exist there. The choice was about fit, not a missing feature:

- **Upserts are one statement.** The cart line and 2FA secret writes use
  `insert … on conflict (…) do update`. SQL Server needs `MERGE` (which needs `HOLDLOCK` to be safe
  under concurrency) or an update-then-insert pair.
- **Readers don't block writers by default.** Postgres reads use MVCC snapshots out of the box.
  Boxed SQL Server's default `READ COMMITTED` takes shared locks unless `READ_COMMITTED_SNAPSHOT` is
  switched on (Azure SQL Database turns it on for you), so stock checks and checkout could queue
  behind each other.
- **Less ceremony for the queries this app writes.** `upper(sku)` is indexed directly, where SQL
  Server needs a persisted computed column. `= any(@ids)` passes one array parameter with one cached
  plan; Dapper on SQL Server expands `in @ids` into one parameter per value (capped at 2,100) or needs
  a table-valued type. `update … returning` maps to SQL Server's `OUTPUT`, so that one is a wash.
- **A light dev container.** `postgres:16-alpine` (see `docker-compose.yml`) is small and starts in
  seconds; the SQL Server Linux image is over a gigabyte and needs at least 2 GB of RAM.
- **Free hosting that keeps the stack.** Azure has no free Postgres tier, but Neon's free plan runs
  the same Postgres. Azure SQL's free offer is real, but switching to it would mean porting every
  migration and repository — see [deploying on free tiers](10-deploy-azure-free.md).

SQL Server would have been a defensible choice; Postgres made the concurrency-sensitive paths simpler
to write and cost nothing to host.

Data access is **Dapper + Npgsql** — explicit SQL, no ORM. Snake_case columns map to
PascalCase properties automatically.

## Migrations

Schema is versioned as embedded `.sql` files run by **DbUp** on API startup, recorded in a
journal table so each runs once. Files live in
`src/WidgetWorks.Infrastructure/Migrations/`:

| # | Migration | Adds |
|---|---|---|
| 0001 | Users | `users` |
| 0002 | RefreshTokens | `refresh_tokens` |
| 0003 | AuditEvents | `audit_events` |
| 0004 | TwoFactor | `two_factor_secrets`, `recovery_codes` |
| 0005 | Widgets | `widgets` (+ check constraints, unique SKU) |
| 0006 | ProtectedAdminGuard | trigger protecting the seeded admin |
| 0007 | Carts | `carts`, `cart_items` |
| 0008 | Orders | `orders`, `order_items` |
| 0009 | OrderTracking | `orders.tracking_number` |
| 0010 | PasswordResetTokens | `password_reset_tokens` |
| 0011 | WidgetArchive | `widgets.archived_at` (+ partial index on the live set) |
| 0012 | RealignDemoCatalog | data only — realigns seeded demo widgets' names, descriptions and prices |
| 0013 | IdempotencyKeys | `idempotency_keys` (composite PK `(scope, key)`, index on `created_at`) |
| 0014 | PaymentReconciliation | `orders.payment_unconfirmed_at` (+ partial index on the unresolved set) |
| 0015 | RefundTotals | `orders.refunded_total` (+ check constraint keeping it within the order) |
| 0016 | DemoProtection | `orders.is_protected` (+ partial index); extends the protected-account trigger to block enabling 2FA |
| 0017 | UserDisplayName | `users.display_name` (nullable, blank-checked) |
| 0018 | QueryIndexes | indexes on `orders (payment_provider, payment_reference)`, `orders (created_at desc)` and `order_items (widget_id)`; drops `ix_cart_items_cart`, which the unique constraint already covers |
| 0019 | CartOrdersAndLatePayments | `orders.cart_id` (+ partial unique index: one live order per cart) and `orders.late_payment_at` (+ partial index) |

Two things that look as if they need a migration do not:

- **A changed name, description or price of a demo widget.** `0012` was needed when the seeder only
  inserted missing rows. Every start now [puts those columns back](#protecting-the-demo), so editing
  `DbSeeder` is enough. A new stock figure still reaches only databases that lack the widget.
- **Spent authenticator codes.** They share `recovery_codes`, as described under
  [Tables](#tables-key-columns).

## Schema overview

```mermaid
erDiagram
  users ||--o{ refresh_tokens : has
  users ||--o| two_factor_secrets : has
  users ||--o{ recovery_codes : has
  users ||--o{ password_reset_tokens : has
  users ||--o| carts : owns
  carts ||--o{ cart_items : contains
  widgets ||--o{ cart_items : referenced_by
  users ||--o{ orders : places
  orders ||--o{ order_items : contains
  widgets ||--o{ order_items : snapshotted_in
```

### Tables (key columns)

- **users** — `id`, `email`, `normalized_email`, `password_hash` (nullable for Google-only
  accounts), `role`, `security_stamp`, `is_protected_admin`, `two_factor_enabled`,
  `google_sub`, `display_name`, `failed_access_count`, `locked_until`, `created_at`.
  `display_name` is optional and registration never asks for it — a name is cosmetic, and making
  signup collect one would have meant changing the register flow, the seeder and the order
  snapshot. A check constraint keeps it from being blank, so "no name" is null rather than an
  empty string and the greeting can fall back cleanly.
- **refresh_tokens** — `id`, `user_id`, `token_hash` (SHA-256), `family_id`, `replaced_by`,
  `expires_at`, `revoked_at`, `created_at`. Reuse detection and signing out revoke a whole
  `family_id`.
- **two_factor_secrets** — `user_id`, `secret`, `is_confirmed`. **recovery_codes** —
  `id`, `user_id`, `code_hash`, `used_at` (single-use), `created_at`. This table also remembers
  authenticator codes that have been used, so that each signs in once. Such a row has
  `code_hash = 'totp:<code>'` and `used_at` already set. It can never be used as a recovery code: those
  must have an empty `used_at`, and their hashes are hexadecimal. Rows older than five minutes are
  deleted the next time the same person uses a code.
- **audit_events** — `id`, `user_id`, `action`, `detail`, `created_at` (login, lockout,
  2FA, Google link, password reset, a reused refresh token, refunds, order status changes, reconciliation outcomes). A null `user_id`
  marks a system action, such as reconciliation settling a charge nobody pressed a button for.
- **widgets** — `id`, `sku` (unique, upper), `name`, `description`, `image_url`, `price`
  `numeric(12,2)`, `is_active`, `quantity_on_hand`, `quantity_reserved`, `archived_at`,
  timestamps. Available = on_hand − reserved; `ck_widgets_reserved_range` keeps
  0 ≤ reserved ≤ on_hand, so it can never go negative.
  `archived_at` marks a retired widget: `order_items` references `widgets(id)` with no delete
  rule, so a widget that has been sold cannot be removed without breaking order history. It is
  archived instead — the row stays for reporting, and every listing filters on
  `archived_at is null`. Widgets that were never ordered are deleted outright.
- **carts / cart_items** — cart is nullable-`user_id` (guest = null); items unique per
  `(cart_id, widget_id)`, FK-cascade.
- **orders** — `id`, `order_number` (unique), `user_id` (nullable = guest), `email`,
  `ship_*` address, `subtotal`, `shipping_method`, `shipping`, `tax_state`, `tax_rate`,
  `tax`, `total`, `status`, `payment_provider`, `payment_reference`, `tracking_number`,
  `payment_unconfirmed_at`, `cart_id`, `late_payment_at`, timestamps. `status` includes **Refunded**, reached only through the
  refund use case. `refunded_total` is cumulative and constrained to `0 <= refunded_total <= total`,
  because the compare-and-set that stops two staff refunding at once relies on comparing against it.
  `payment_provider` is set before the charge when the provider can be asked about it later, so a
  `Pending` order that names a provider may have been paid. `is_protected` marks the
  [showcase orders](#protecting-the-demo).
  `payment_unconfirmed_at` marks an order whose charge outcome the provider never gave: it holds its stock reservation and is **excluded from the stale-reservation
  sweep**, because failing a charge that may have succeeded is worse than holding the stock. Settling
  the order — by webhook or by reconciliation — clears it. See
  [Payments](05-payments.md#reconciliation).
  `cart_id` is the cart the order was made from. It has no foreign key, because paying deletes the cart and
  the order outlives it. `ux_orders_live_cart` allows [one live order per
  cart](05-payments.md#one-cart-one-live-order); orders from before the column have null and are not
  affected. `late_payment_at` marks a failed order whose
  [payment arrived afterwards](05-payments.md#a-payment-that-arrives-too-late). **order_items** snapshot `sku`, `name`, `unit_price`, `quantity`,
  `line_subtotal` so history is stable even if a widget later changes.
- **password_reset_tokens** — `id`, `user_id`, `token_hash` (SHA-256), `expires_at`,
  `used_at` (single-use, 30-minute). One conditional `UPDATE` spends a link, and it applies only while
  `used_at is null` and the link has not expired, so two simultaneous uses cannot both succeed.
- **idempotency_keys** — `scope`, `key` (composite **primary key**), `request_hash`,
  `status`, `response_body`, `response_error`, `created_at`, `completed_at`. The retry ledger
  behind `POST /checkout`. Deliberately **not** related to `orders` or `carts`: a row is written
  before the order exists, and must outlive the cart that checkout deletes on success, so a
  retry arriving afterwards can still be answered. The primary key *is* the concurrency
  control — a claim is one `insert … on conflict do nothing`, so simultaneous arrivals get
  exactly one winner without a lock. `request_hash` is a SHA-256 of the command, not a copy
  of it: the ledger has no business holding a second copy of anyone's address. The order a key places
  has an id worked out from that key, so a retry can find it although no column links the two; see
  [When the server stops halfway](05-payments.md#when-the-server-stops-halfway). Rows are
  deleted after `Idempotency:RetentionHours` by the background sweep, which is what the
  `created_at` index is for. See [Payments](05-payments.md#retry-safety-on-checkout).

  Stock adjustments use the same table, with the scope `stock:{widget id}`, the amount as `request_hash`
  and the resulting availability as `response_body`. Their rows are never seen in progress: see
  [Locks and transactions](#locks-and-transactions).

## What is written where

`users` has no "save the whole row" statement. Each method writes only the columns it is about, so a
request that read the account a moment ago cannot put old values back:

| `IUserRepository` method | Columns it writes | Applies only if |
|---|---|---|
| `RecordFailedAccessAsync` | `failed_access_count`, `locked_until` | the account is not locked |
| `TryClearFailedAccessAsync` | the same two | the account is not locked |
| `SetDisplayNameAsync` | `display_name` | — |
| `TryChangePasswordAsync` | `password_hash`, `security_stamp` | the stamp is still the one that was read |
| `ResetPasswordAsync` | `password_hash`, `security_stamp`, and clears the lock | — |
| `SecureAsync` | `security_stamp`, and clears the lock | — |
| `EndSessionsAsync` | `security_stamp` | — |
| `LinkGoogleAsync` | `google_sub`, `password_hash` (to null), `two_factor_enabled` (to false), `security_stamp`, and `display_name` if it was empty | no other Google id is linked |
| `TryEnableTwoFactorAsync` | `two_factor_enabled`, `security_stamp` | the stamp and the 2FA secret are still the ones that were read |
| `DisableTwoFactorAsync` | the same two | 2FA is on |

Every method that writes `security_stamp` also revokes the account's refresh tokens in the same
transaction. `LinkGoogleAsync` also cancels unused reset links, and deletes the 2FA secret and recovery
codes. `TryEnableTwoFactorAsync` also marks the secret confirmed and replaces the recovery codes, all of
it or none. `ColumnCoverageTests` checks which columns each method changes.

`widgets` works the same way:

| `IWidgetRepository` method | Columns it writes | Applies only if |
|---|---|---|
| `UpdateDetailsAsync` | `name`, `description`, `image_url`, `price`, `is_active` | the widget is not archived |
| `SetVisibilityAsync` | `is_active` | the widget is not archived |
| `AdjustStockAsync`, `AdjustStockOnceAsync` | `quantity_on_hand` | the widget is not archived, and on-hand stays at or above zero and what is reserved |
| `ArchiveAsync` | `is_active` (to false), `archived_at` | — |

Each also sets `updated_at`.

## Locks and transactions

Most writes that can race are one conditional `UPDATE`: it names the state it expects, and the number of
rows it changed says who won. Where one statement is not enough:

- **An account's row is locked before its tokens.** Starting a session, refreshing, revoking sessions and
  spending an authenticator code all lock the `users` row first. One order everywhere means they wait for
  each other instead of deadlocking. The lock is `for no key update`, which does not block inserts that
  only refer to the account, such as an audit entry.
- **A refresh is one transaction.** It revokes the old token, only if it is not revoked yet, and inserts
  the new one. A session is stored only if the security stamp has not changed since sign-in began.
- **A duplicate insert is an answer, not an error.** Creating a first cart, an account or a widget uses
  `on conflict do nothing` and reports whether it inserted. The loser uses the row that won, or gets the
  same message as for any duplicate.
- **Adding to a cart line adds in the database**, trimmed to the stock, so two adds at once both count.
  The limit on the whole cart is still read first and checked after; checkout refuses a cart over it.
- **Merging a guest cart is one transaction.** It locks the guest cart's row, then the shopper's, then the
  lines of both, and deletes the guest cart in the same commit. A second merge of it therefore finds
  nothing to merge, and an item added to it meanwhile is either merged too or refused. The limits are
  worked out in C# from the locked lines. If a line appears that they did not cover, it all rolls back and
  starts again. Nothing is merged while either cart has a live order.
- **Placing an order locks its cart** (`for share`), so a merge waits for it and then sees the order. The
  lock comes after the order is inserted, because recording a payment locks the order first and then the
  cart. A checkout whose cart was merged away meanwhile places nothing.
- **Starting two-factor setup waits for a confirmation that is under way**, and writes nothing once
  two-factor is on. The confirmation checks the secret in a statement of its own, after it holds the user
  row: a condition inside the statement that waited for the lock would still see the old secret.
- **An order is held with an advisory lock** during a refund, shipment or cancellation
  (`pg_try_advisory_xact_lock`). It is not a row lock, because the refund is recorded on a different
  connection from the one that holds the order. It does not wait: the second caller is refused at once.
- **A stock adjustment sent with a key is one transaction**: it inserts the key, changes the stock and
  stores the answer. A copy of the request waits on the key's primary key until that transaction ends, then
  returns the stored answer. If the change is refused, everything is rolled back and the key is free again.
- **Stock rows are updated in widget-id order** when an order reserves, releases or ships, so two orders
  for the same widgets cannot deadlock.
- **Reserving stock** needs the widget to be active, not archived and in sufficient supply, all in the
  `where` of the update.

## Short column lists

A query reads only what its caller uses. This matters most for `orders`, which holds text that shoppers
typed:

| List in `OrderRepository` or `OrderRows` | Used for | Leaves out |
|---|---|---|
| `OrderColumns` | one order | nothing that the app reads |
| `ListColumns` | order lists, search, the review list, reconciliation | the address, `tax_state`, `shipping_method` |
| `StaleColumns`, `StaleItemColumns` | the hourly sweep | everything except what releasing stock needs |

A column missing from a list is not an error: Dapper leaves the property at its default. So code that
gets orders from a list must not read the address. If it starts to need a column, add it to the list.

## Protecting the demo

The demo publishes its credentials, so every visitor arrives with Administrator rights. Most of what
they can then do is harmless, can be put right from the admin screens, or is undone by a restart. The
things below could not be, and these are the guards for them.

**Restarting the API puts the original 75 widgets back** (`DbSeeder.RestoreDemoWidgetsAsync`). To do it
on the live site, open the App Service in the Azure portal and press **Restart**. There is no timer.

- **What comes back:** the name, description, price, picture (none) and visibility of the 75 widgets in
  `DbSeeder`, including any that were archived or are missing.
- **What does not:** stock, because orders and reservations depend on it. Correct it on the admin
  screen. Orders, accounts and the widgets visitors added are left as they are.
- **Your own edits to those 75 are reset too.** To change one for good, change it in `DbSeeder`.
- **It happens on every start**, not only when you press the button: after a deployment too, and when
  Azure starts the app again after an idle spell. A start that finds nothing to change writes nothing.
- **If the database refuses it, the API still starts.** It logs an error, "The demo widgets were not
  restored", and the next start tries again. An error in the rest of the seeding does stop the start.

**All three demo accounts are protected**, not just the administrator (`is_protected_admin`). The
trigger from `0006` makes a protected row's email, role and **password hash** immutable and the row
itself undeletable. The manager and customer had none of that before, which mattered most for the
password: the seeder is insert-if-absent, so it deliberately never overwrites one — a changed demo
password would have needed fixing by hand.

**Enabling 2FA on a protected account is refused**, at the handler and again in the trigger. It is the
only action a visitor can take that nothing recovers from: signing in afterwards needs a code only the
enroller holds, the recovery codes were shown only to them, and turning it off needs one of those codes
too. Turning 2FA *off* stays allowed, so this cannot wedge an account the other way, and
stamp rotation and lockout counters are untouched — they cost nothing permanent.

**The published administrator cannot remove a second factor or lift an account's lock.** Everyone has
that sign-in, so it proves nothing about who is asking. It can still end a user's sessions. An
administrator account that is not published can do all three ([runbook](09-runbook.md#a-customer-who-has-lost-their-second-factor)).

**Linking Google to a protected account is refused** (`GoogleLoginHandler`), because linking removes the
password that every visitor signs in with.

**`orders.is_protected` marks the showcase orders**, and refunding or cancelling one is refused.
Nothing re-seeds orders, so either action would remove an exhibit for good. The flag is set by the
seeder on every boot, by **owner** rather than by anything the seeder wrote — these orders were placed
through the app, so they are found by belonging to a demo account. Running every boot is what
retro-fits the flag onto a database that already holds them.

Shipping and delivering a protected order stays allowed: fulfilment is a headline feature, and
refusing every transition would mean nobody could try it on the orders already there.

**The seeded widgets cannot be deleted** (`DemoProtection.IsSeededWidget`, told by SKU). One that had
been ordered would be archived instead, and the API neither edits an archived widget nor reuses its SKU,
so the shop would be without it until the next restart. Widgets that visitors add can still be deleted.

**A widget's picture must be one of the store's own** (`/products/<name>.svg`), or blank. Anything else
is a 400, so nobody can choose what other visitors' browsers load.

**Shoppers' email addresses are masked** (`j***@example.com`) in every staff order answer: the lists,
search, review list, a single order and the action responses. The order history of the published
accounts is masked too. Searching by a full address still finds its orders.

### What a restart leaves to you

A restart covers the seeded widgets' details only. Stock and the widgets that visitors add are put right
by hand, on the admin screens. An account lock ends by itself. The general answer to the rest would be
resetting the whole database to a known baseline, which nothing here does.
