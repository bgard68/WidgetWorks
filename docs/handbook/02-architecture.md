[← Handbook index](README.md) · [Project README](../../README.md)

# 2. Architecture

## Onion / Clean layering

Dependencies point **inward** only. The Domain knows nothing about the outside world;
the outside world depends on abstractions the inner layers define.

```mermaid
flowchart LR
  Web[WebApi\nMinimal API] --> App[Application\nhandlers + ports]
  Infra[Infrastructure\nDapper, security, payments, email] --> App
  App --> Dom[Domain\nentities + rules]
  Infra --> Dom
  Web --> Infra
```

- **Domain** — entities (`User`, `Widget`, `Cart`, `Order`, …), the `Result`/`Result<T>`
  type, and rules like `ProtectedAdminGuard`, `EmailAddressPolicy` and `InputText`. No framework
  dependencies.
- **Application** — one class per use case (no MediatR), plus **ports** (interfaces) it
  needs: `IUserRepository`, `IPaymentGateway`, `ITaxCalculator`, `IEmailSender`, etc.
- **Infrastructure** — adapters that implement the ports: Dapper repositories, the JWT/
  TOTP/BCrypt security services, payment gateways, email senders, DbUp migrations, seeder.
- **WebApi** — thin Minimal-API endpoints that bind requests, call a handler, and map
  `Result` to HTTP; plus DI and authentication/authorization wiring.

Why this shape: business logic is isolated and unit-testable without a database or web
host, and infrastructure choices (DB, payment provider, email) are swappable behind ports.

## Key conventions

- **No MediatR** — handlers are plain classes registered in DI and invoked directly.
- **Dapper, not EF Core** — explicit SQL, `snake_case` ↔ PascalCase mapping, and
  transactions passed via `CommandDefinition`. No ORM magic.
- **`Result` type** — expected failures are returned, not thrown; endpoints map failures
  to 400/401/404.
- **`TimeProvider`** — injected everywhere; tests use `FakeTimeProvider` to make
  lockouts, token expiry, and TOTP deterministic.

## Request lifecycle (example: place order)

1. `POST /checkout` → endpoint binds the request and calls `IdempotentCheckout`. An email address
   that belongs to a demo account is refused here unless that account is the one signed in.
2. If the caller sent an **`Idempotency-Key`**, it is claimed in `idempotency_keys` *before any
   work starts*. A repeat of the request replays the stored response instead of placing a second
   order; a copy still in flight gets `409`. Without a key the call passes straight through, and
   only the one-live-order rule (step 4) stops a second order: a repeat is refused with the first
   order's number, not replayed.
3. `CheckoutHandler` checks the input (email, address, state, text lengths) and the
   [order limits](05-payments.md#what-one-order-may-hold), then **re-prices server-side** (never
   trusts client totals): loads the cart, computes shipping + per-state tax, and builds the order.
4. `IOrderRepository.TryPlaceAsync` inserts the order and **reserves inventory atomically**
   (a Dapper transaction; conditional stock UPDATE, rolls back if short or if a widget is no longer
   on sale). A cart can have only [one live order](05-payments.md#one-cart-one-live-order), so a
   second checkout of it is refused before anything is charged. From this step on, a shopper who
   disconnects no longer stops the work: the order is finished and its outcome is recorded.
5. `IPaymentGateway.ChargeAsync` charges (Mock or Stripe), under its own provider-level
   idempotency key so a retried call cannot become a second charge.
6. Four outcomes, and the fourth is the subtle one:
   - **Succeeded** → mark Paid, clear cart, send the receipt (best-effort).
   - **Declined** → release the reservation, mark PaymentFailed.
   - **Pending** (BNPL/redirect) → park in **AwaitingPayment** until a provider webhook settles it.
   - **Indeterminate** — the provider never said — → park in AwaitingPayment, **keep the
     reservation**, exempt the order from the expiry sweep, and let reconciliation settle it from
     the provider's own record. "We don't know" is never treated as "no".

   See [Payments](05-payments.md) for all four, for a checkout the server did not finish, and for
   refunds and the staff review list.

## Sign-in and session flows

```mermaid
flowchart TD
  P[POST /auth/login\npassword] --> L{locked, or\nwrong password?}
  L -- yes --> R[refused, failure counted]
  L -- no --> T{2FA on?}
  T -- no --> C[clear failure count]
  T -- yes --> CH[challenge token\ncarries the security stamp]
  CH --> V[POST /auth/2fa\nor /auth/2fa/recovery]
  V --> K{stamp unchanged,\nnot locked, code unused\nand right?}
  K -- no --> R
  K -- yes --> C
  G[POST /auth/google\nverified ID token] --> S
  C --> S[ISessionIssuer\naccess + refresh token]
```

**Password.** A wrong password, authenticator code or recovery code goes through one class,
`FailedSignIn`, so all three count towards the same lock (five failures, fifteen minutes by default).
The count is cleared only when the whole sign-in succeeds. A right password that still needs a code
does not clear it. An address with no password to check still costs one password hash, so the response
time does not tell whether the account exists.

**Two-factor.** The challenge token is valid only while the account's security stamp is the one it was
issued with. A password reset or "secure my account" therefore ends a sign-in that is waiting for its
code. It is not an access token: it carries a `purpose` claim, and the API refuses any bearer token that
has one. An authenticator code signs in once
([how it is remembered](06-database.md#what-is-written-where)). Setting 2FA up again while it is on is
refused, because there is one secret per account and a new one would replace it. Turning it off takes a
code as well. That and both ways of signing in with a code use one class, `SecondFactorCheck`, so the
lock and the once-only rule are the same for all three.

**Google.** The account is found by its Google id, then by email. The first link to an account that
already existed removes its password, 2FA, unused reset links and sessions, in one transaction. A
demo account, a locked account, or one linked to a different Google id is refused and left unchanged.
See [ADR-024](../architecture/adr-024-google-oidc.md).

**Refresh.** `POST /auth/refresh` spends the old token and stores its replacement in one transaction, so
one of two simultaneous uses wins. The loser is treated as reuse: the whole session ends, and
`session.refresh_reuse` is written to the audit log. In the browser, tabs share one refresh token, so
they take turns through a browser lock (`web/src/api/client.ts`). Only a `401` signs the visitor out in
the browser. Any other error, or no answer, keeps the session and asks them to try again.

**Sign-out.** `POST /auth/logout` ends the whole token family, not only the token that was sent. If
another tab has rotated the token since, its successor ends too. The web app clears itself at once and
tells the server in the background.

**Password reset.** `POST /auth/forgot-password` answers the same for every address. Only the hash of
the link's token is stored, and it works once, for 30 minutes. `POST /auth/reset-password` spends the
link **before** it writes the password, so of two simultaneous uses one succeeds. The new password, a
new security stamp, the lifted lock and the end of every session are one transaction.

## The account area

One entry point in the header, shaped after what three large retailers actually do rather than from
memory — all three were examined directly while this was built. They are referred to below as
Company A (a general marketplace), Company B (a big-box retailer) and Company C (a telecoms
provider).

- **The slot keeps its identity.** "Hello, sign in / Account" becomes "Hello, Jane / Account" in the
  same position. Before this, signing in replaced the only account affordance with a shortcut to
  orders, so there was no way into an account area at all once you had one.
- **Sign in and create account are never siblings.** The menu leads with a Sign in button and demotes
  "create an account" to small print beneath it. None of the three present them as equal choices, and
  the footer no longer does either.
- **The menu is short.** Four items. Company A lists eighteen because it runs eighteen businesses;
  copying that here would be a menu of mostly empty promises.
- **`/account` lands on recent orders**, with a persistent sidebar — Company B's shape. Finding an
  order is overwhelmingly why anyone opens an account page. Company A uses a tile grid instead, which
  works with nine destinations and would read as unfinished with two.
- **There is no profile page.** The display name lives on Login and security. That is the one thing
  Company A and Company B agree on: neither has a standalone profile destination — one folds the name
  into its security page, the other into account settings.
- **The name is taken wherever it is already known, and asked for nowhere twice.** Google sign-in
  reads it from the profile it already validated; registration offers one optional field; the demo
  accounts are seeded with theirs. Linking Google to an existing account fills a blank name but never
  replaces one that was set, so using the Google button once cannot rename you. What is deliberately
  *not* done is deriving a name from the email local part: it yields greetings like "Hello, jsmith91",
  which is worse than the neutral fallback and is not something any of the three do.

One rule, `DisplayNamePolicy`, covers all three paths — trim, blank means no name, sixty characters —
with one asymmetry that is the whole point of it being shared. A name someone **typed** that is too
long is refused and says so. A name **supplied by a provider** is truncated instead, because there is
no form in front of that person to fix it on and refusing a sign-in over the length of a greeting
would be absurd.

Login stays one step, deliberately. All three big stores ask for an identifier first and the password
second, which solves "do I already have an account?" — but it does so by telling the caller whether an
email is registered, and this codebase goes out of its way not to leak that
(`RegisterHandler` and `RequestPasswordResetHandler` both answer identically either way). The menu
gives the same shape without the trade. A two-step flow that always asks for a password, regardless,
would be the way to have both.

**Email is read-only.** Changing it safely means confirming to the *new* address before switching,
which is a token flow of its own; done naively it is an account-takeover step rather than a profile
edit.

## Security model

- **Access tokens** — short-lived JWTs carrying `sub`, a role claim (`ClaimTypes.Role`), and a
  per-user `stamp` claim, signed with a key identified by a `kid` header.
- **Refresh tokens** — opaque, SHA-256 **hashed at rest**, single-use with **rotation +
  reuse detection** (a reused token revokes the whole family).
- **One place starts a session.** `ISessionIssuer` mints the access token, mints and stores the
  refresh token, and returns the pair. Five handlers used to do it themselves in fourteen identical
  lines — password login, Google login, the 2FA step, recovery-code login, and changing a password.
  That is not a tidiness concern: issuing a session is the security boundary, so spreading it across
  five files means every change to it (device binding, a shorter refresh lifetime, recording where a
  login came from) must be made five times, and missing one produces no compile error — just one
  sign-in route behaving differently from the rest. Refresh **rotation** deliberately stays in
  `RefreshHandler`: continuing an existing family carries reuse detection and revokes the token being
  replaced, which is a decision about an existing session rather than the creation of a new one.
- **Security stamp** — every token validation checks the token’s `stamp` against the
  user’s current stamp. Rotating the stamp (password reset or change, “secure my account,” turning
  2FA on or off, the first Google link) **instantly invalidates all existing access tokens** for
  that user. The refresh tokens are revoked in the same transaction.
- **No “save this user”.** `IUserRepository` has no whole-row update. Each method writes only the
  columns it is about, so a slow request cannot put back an old password or stamp it read earlier.
  [Chapter 6](06-database.md#what-is-written-where) lists which statement writes which columns.
- **`kid` key rotation** — a signing-key ring signs with the active key and still validates
  tokens signed by previous, non-revoked keys; unknown/revoked `kid` → rejected.
- **2FA** — TOTP (authenticator app) with single-use codes and single-use, hashed recovery codes.
- **One password policy, three callers.** `PasswordPolicy` (domain) holds the rules — 10 characters,
  upper, lower, a number, a symbol — and `RegisterHandler`, `ResetPasswordHandler` and
  `ChangePasswordHandler` defer to it. They did not before: reset only checked length, which made it the way to get a weak password
  onto an account. The refusal names the unmet rules rather than restating the policy, and the web
  client mirrors the same list to tick requirements off as someone types. That mirror is a
  convenience; the server is the authority, so a client that skips the checklist gains nothing.

  These are composition rules, and the honest summary is that they stop the careless password, not
  the determined attacker — lockout, rate limiting and the security stamp handle that. Length-plus-
  breach-list would be the better policy, but it needs a breach corpus this project has no business
  shipping.
- **The order owns its fulfilment rules.** `OrderStatus.AllowedNext`/`CanTransition` hold the
  transition table and `Order.TransitionTo` applies it, so the invariant travels with the
  entity instead of living in whichever handler happens to call it. `UpdateOrderStatusHandler`
  asks permission first and reports a refusal as a `Result` — a rejected transition is an
  expected outcome at an API boundary, not an exception.
- **One pricer, two callers.** `OrderPricer` is the single calculation behind both
  `POST /checkout/quote` and checkout itself, so the total a shopper is shown and the total
  they are charged cannot drift apart. `OrderDraft` builds the order row, leaving
  `CheckoutHandler` sequencing steps rather than performing them.
- **RBAC** — policy-based: `ManageCatalog` (Manager or Administrator) guards catalog/orders;
  `DeleteCatalog` is Administrator-only, and so is user administration
  (`/admin/users/{id}/reset-2fa` through the `ManageUsers` policy, `/admin/users/{id}/revoke-sessions`
  by naming the role). `EndpointAccessTests` fails when an endpoint has neither an access rule nor a
  place on the list of public ones. Removing a widget is deliberately
  narrower than editing one: a Manager can create, edit, restock and hide, but not retire.
- **Hiding a widget** — `PUT /admin/catalog/widgets/{id}/visibility` changes only the switch. The admin
  page uses it instead of the full `PUT`, which would send back every other field as the page had loaded
  it and so undo a colleague's edit. Neither changes a widget that is already archived.
- **Adjusting stock** — `POST /admin/catalog/widgets/{id}/inventory` takes a signed amount, so sent twice
  it counts twice. An optional `Idempotency-Key` header prevents that, with the same rules as
  [on checkout](05-payments.md#retry-safety-on-checkout): a repeat gets the first answer with
  `Idempotent-Replay: true`, and the same key with another amount gets a 409 `idempotency_key_reused`.
  Two things differ. A copy that arrives early waits for the first instead of getting a 409, and a
  refusal is not remembered. The admin page keeps its key until the server has either made the change or
  refused it, and says that trying again is safe when it could not tell.
- **Retiring a widget** — `DELETE /admin/catalog/widgets/{id}` refuses the store's original widgets
  (`DemoProtection.IsSeededWidget`). Any other is deleted outright only when it has no order
  history. Once it appears on an order it is **archived** instead (`archived_at` set, `is_active` cleared): `order_items` still references the row, so past
  orders stay reportable, while every listing, the product page and add-to-cart drop it. The
  response says which of the two happened.
- **Immutable admin** — the seeded administrator’s identity can’t change or be deleted,
  enforced at the **domain** layer (`ProtectedAdminGuard`) **and** the **database** layer
  (a trigger) — defense in depth.

## Where input is checked

Each rule lives in one class, in the layer that owns it:

| Rule | Class | Layer |
|---|---|---|
| One line of free text: a maximum length, no control characters or line separators | `InputText` | Domain |
| One plain email address, at most 254 characters | `EmailAddressPolicy` | Domain |
| Address, shipping method and payment token on an order | `CheckoutValidation` | Application |
| Units and lines one order may hold | `CartLimits` | Application |
| Widget SKU, name, description and image text | `CatalogValidation` | Application |
| A widget's picture is one of the store's own | `WidgetImage` | Application |
| An `Idempotency-Key` header: a maximum length, and only characters that are safe in a log | `IdempotencyKey` | Application |
| Size of a webhook body | `PaymentWebhookEndpoints` | WebApi |

Three more keep text safe on its way out. `EmailMask` (Application) shortens a shopper's address in
every staff order answer. `EmailLogText` (Infrastructure) does it for the email senders' log lines. `LogSafe`
(WebApi) strips anything that could start a new log line.

## Request limits and the caller's address

Endpoints name the budget they draw on, in `RateLimitPolicies`:

| Budget | Covers |
|---|---|
| `Auth` | everything under `/auth`, and `POST /account/password` |
| `Password` (hourly) | sign-in, password reset and password change, on top of `Auth` |
| `Register` (hourly) and `RegisterTotal` (hourly, shared by everybody) | registration, on top of `Auth` |
| `Account` | reading and changing the profile, and setting up or removing 2FA |
| `Checkout` | placing an order |
| `Lookup` | guest order lookup |
| `Browse` | the public catalogue, reading or changing a cart, quotes, shipping and tax information, a customer's orders, and everything under `/admin` |
| `CartAdd` | adding to a cart |
| `Webhook` | payment provider callbacks |

Only `/health` and `/health/ready` have no budget, and a test fails if another route is added without one.

The hourly budgets per caller are attached with the `PasswordHashing` marker, because an endpoint can
name only one policy. They are charged after the `Auth` minute, so a request the minute refuses does
not use up the hour. `RegisterTotal` is charged inside registration, just before the password is
hashed (`RegistrationCeiling`), so requests that are refused earlier leave it alone. The numbers are in [chapter 10](10-deploy-azure-free.md#every-configuration-key-the-app-reads).

Budgets are counted per caller, so the address has to be right. `ClientAddress` is the only reader of
`X-Forwarded-For`. ASP.NET Core has its own forwarded-headers middleware, which Azure's image switches
on, and the app takes that one header away from it. An IPv6 caller is counted by its /64 network.
[Chapter 4](04-configuration-and-2fa.md#throttling-and-the-one-setting-that-can-cause-an-outage) has
the settings.

## Startup and background work

On every start, in `Program.cs`:

1. **Migrations** (`MigrationRunner.TryRun`, four attempts). If they fail, the API still starts, but
   `/health` answers `503` and steps 2 and 3 are skipped.
2. **Seed** (`DbSeeder.SeedAsync`): inserts missing demo accounts and widgets, and marks the showcase
   orders as protected.
3. **Restore** (`DbSeeder.RestoreDemoWidgetsAsync`): puts the original widgets' details back. See
   [Protecting the demo](06-database.md#protecting-the-demo).

If step 2 fails, the app does not start. If the database refuses step 3, the app logs an error and starts
anyway, and the next start tries again.

A failed connection never repeats a connection setting. `ConnectionFailure` replaces such a message
before it reaches a log, and `/health` gives only the exception type.

Two workers run after that. `ReservationSweeper` runs every hour: it reconciles unconfirmed payments,
releases stale orders and forgets old idempotency keys, in that order. `PaymentReconciliationSweeper`
wakes when checkout reports an unconfirmed charge. In both, one order that fails is logged and
skipped, so it cannot hold up the ones behind it.

## Ports & adapters (swappable seams)

| Port (Application) | Default adapter (Infrastructure) | Swap for… |
|---|---|---|
| `IPaymentGateway` (+ `IPaymentWebhookParser`) | `MockPaymentGateway` | `StripePaymentGateway` (test) / real PSP |
| `ITaxCalculator` + `ITaxRateProvider` | state-level rate table | Avalara / TaxJar / Stripe Tax |
| `IShippingCalculator` | tiered flat-rate | carrier-rate API |
| `IEmailSender` | `DevEmailSender` (whole message to stdout) in Development, `RedactedEmailSender` (subject and masked recipient) anywhere else | SMTP (SendGrid/Mailgun/SES/Mailpit) |
| `IGoogleTokenValidator` | Google JWKS validation | — |

Each swap is a DI/config change with **no impact on checkout or handlers**.
