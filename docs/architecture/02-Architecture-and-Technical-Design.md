# WidgetWorks — Architecture & Technical Design

**Companion to:** `01-Product-Requirements-Document.md`
**Document type:** Architecture proposal & technical design (ADR‑flavored)
**Prepared by:** Product Owner / acting Solution Architect
**Date:** August 7, 2026
**Status:** Draft v0.1 — for review

> **This is the original design, kept as a record.** Notes marked *As built* were added later. Where this
> document and the [handbook](../handbook/README.md) differ, the handbook describes the app as it is.

---

## 1. Design goals (what the architecture must earn)

1. **Production‑shaped, not enterprise‑bloated.** Clean seams a senior reviewer recognizes, without ceremony that a small store doesn't need.
2. **Dapper, no EF Core; no MediatR.** Explicit SQL, explicit dependencies, explicit wiring — see §4 for how we stay clean without MediatR.
3. **Security is structural.** Token rotation, 2FA, and the immutable admin are enforced in the domain/data layers, not the UI.
4. **Time is injected everywhere** via `TimeProvider`, so security timing is testable.
5. **Everything demoable in one command.**

---

## 2. Recommended stack — ✅ APPROVED (Aug 7, 2026)

| Concern | Recommendation | Why | Alt. considered |
|---|---|---|---|
| Runtime | **.NET 10 (LTS), C# 14** | Current LTS (shipped Nov 2025) | .NET 8 LTS (also fine; `TimeProvider` since 8) |
| API | **ASP.NET Core Minimal APIs** | Clean, fast, first‑class OpenAPI | MVC controllers |
| Data access | **Dapper** over ADO.NET | Explicit SQL, "close to production," fast | EF Core (excluded per your direction) |
| Database | **PostgreSQL 16** in Docker | Strong concurrency primitives for stock/idempotency | ✅ Confirmed over SQLite & SQL Server |
| Migrations | **DbUp** | Plain‑SQL, versioned migrations without EF | FluentMigrator |
| Front end | **React + TypeScript (Vite)** | Most production‑common for a JWT SPA | ✅ Confirmed over Blazor / Razor Pages |
| AuthN tokens | **JWT** access + opaque **refresh** tokens | Enables rotation & key rotation | Cookie/session |
| 2FA | **TOTP** via `Otp.NET` (+ QR) | Authenticator‑app standard; offline | Email/SMS OTP |
| Social login | **Google OIDC** (`Microsoft.AspNetCore.Authentication.Google`) | Funnels into our own JWT session | Microsoft/GitHub |
| Password hashing | **ASP.NET Core `PasswordHasher<T>`** or **BCrypt.Net** | Salted, adaptive | Argon2 |
| Validation | **FluentValidation** | Testable, no MediatR pipeline | DataAnnotations |
| Logging | **Serilog** (structured) | Great DX, sinks | Built‑in `ILogger` |
| Testing | **xUnit** + **`FakeTimeProvider`** + **Testcontainers** | Deterministic time; real DB in integration tests | In‑memory fakes |
| Docs | **OpenAPI/Swagger UI** | Explorable API | — |
| Orchestration | **Docker Compose** (api + db + web) | One‑command run | .NET Aspire |

**One‑line proposal:** *React+TS SPA → ASP.NET Core Minimal API (JWT) → Dapper → PostgreSQL, no MediatR/EF, time via `TimeProvider`, all in Docker Compose.*

---

## 3. High‑level architecture

```mermaid
flowchart LR
  subgraph Client
    SPA[React + TS SPA<br/>access token in memory<br/>refresh via httpOnly cookie]
  end
  subgraph API[ASP.NET Core Web API]
    MW[AuthN/AuthZ middleware<br/>JWT validation + security stamp check]
    F[Feature slices<br/>Catalog / Cart / Checkout / Identity / Admin]
    DOM[Domain services & rules<br/>immutable-admin guard, order state machine]
    PORTS[Ports: IPaymentGateway,<br/>IShippingCalculator, IEmailSender, TimeProvider]
    REPO[Repositories - Dapper]
  end
  subgraph Infra
    DB[(PostgreSQL)]
    PAY[[MockPaymentGateway]]
    MAIL[[Preview email sink]]
  end
  SPA -->|HTTPS/JSON| MW --> F --> DOM --> REPO --> DB
  F --> PORTS
  PORTS --> PAY
  PORTS --> MAIL
```

**Layering (inside the API):**

- **Endpoints** (Minimal API handlers) — HTTP concerns only: bind, validate, map result → status code.
- **Feature/application services** — orchestrate a use case (e.g., `PlaceOrderHandler`). Plain classes, injected directly. *No mediator.*
- **Domain** — entities + invariants (order state machine, immutable‑admin guard, stock rules).
- **Ports (interfaces)** — `IPaymentGateway`, `IShippingCalculator`, `IEmailSender`, `ITokenService`, `TimeProvider`, repositories.
- **Adapters/Infrastructure** — Dapper repositories, mock payment, preview email, JWT token service.

---

## 4. How we stay clean **without** MediatR

MediatR's value is decoupling a request from its handler via an in‑process bus. We get the same separation with **plain handler classes registered in DI** — no bus, no reflection, easier to read stack traces.

**Solution layout — Onion / Clean Architecture, matching your `ToDoApp` conventions** (four projects; feature folders inside `Application`; no MediatR):

```
WidgetWorks.sln
src/
  WidgetWorks.Domain/          # entities, value objects, invariants, state machines (no deps)
  WidgetWorks.Application/     # use cases as plain handlers + port interfaces (depends on Domain)
    Auth/                      #   Register/ Login/ Refresh/ Logout/ ResetPassword/ Google/
    TwoFactor/                 #   Enroll/ Challenge/ Disable/ Recovery/
    Security/                  #   SecureMyAccount/  (rotates security stamp -> global invalidation)
    Catalog/                   #   BrowseWidgets/ GetWidget/ Search/
    Cart/                      #   AddItem/ UpdateItem/ RemoveItem/ GetCart/
    Checkout/                  #   PlaceOrder/ (handler + validator)
    Admin/                     #   Widgets/ Inventory/ Orders/
    Common/                    #   Result<T>, error types, abstractions
    DependencyInjection.cs
  WidgetWorks.Infrastructure/  # Dapper repos, JWT service, payment adapters, email sink, DbUp migrations
  WidgetWorks.WebApi/          # Minimal API endpoints, middleware/filters, composition root
tests/
  WidgetWorks.UnitTests/
  WidgetWorks.IntegrationTests/
docs/                          # PRD + architecture doc live here (mirrors ToDoApp/docs)
```

Same onion layering as `ToDoApp` (`Domain → Application → Infrastructure → WebApi`, dependencies point inward). The one deliberate difference from a MediatR codebase: each feature folder holds a **plain handler class** the endpoint calls directly, instead of a request routed through a bus.

**A slice, end to end (sketch):**

```csharp
// Endpoint: HTTP only
app.MapPost("/api/checkout", async (PlaceOrderRequest req, PlaceOrderHandler handler, CancellationToken ct) =>
{
    var result = await handler.Handle(req, ct);
    return result.IsSuccess ? Results.Ok(result.Value) : result.ToProblem();
}).RequireAuthorization();

// Handler: the use case. Plain class, constructor-injected deps. No MediatR.
public sealed class PlaceOrderHandler(
    ICartRepository carts,
    IOrderRepository orders,
    IShippingCalculator shipping,
    IPaymentGateway payments,
    TimeProvider clock,
    IUnitOfWork uow)
{
    public async Task<Result<OrderConfirmation>> Handle(PlaceOrderRequest req, CancellationToken ct)
    {
        // 1) load cart, 2) calc shipping, 3) reserve stock (atomic),
        // 4) charge via gateway (idempotent), 5) persist order, 6) clear cart.
        // All timestamps from `clock.GetUtcNow()`.
    }
}
```

Registration is explicit (`services.AddScoped<PlaceOrderHandler>()`), or a tiny convention scan — either way, no bus.

**Cross‑cutting concerns** that MediatR pipelines would handle become ordinary ASP.NET Core **middleware / filters**: validation (FluentValidation endpoint filter), exception→ProblemDetails mapping, request logging, and auth.

**Error handling:** a lightweight **`Result<T>`** type instead of throwing for expected failures (declined payment, out of stock, invalid transition). Maps cleanly to HTTP `ProblemDetails`.

---

## 5. Data model (initial)

```mermaid
erDiagram
  USERS ||--o{ REFRESH_TOKENS : has
  USERS ||--o{ ORDERS : places
  USERS ||--o| TWO_FACTOR_SECRETS : may_have
  USERS ||--o{ RECOVERY_CODES : has
  USERS ||--o{ AUDIT_EVENTS : generates
  CATEGORIES ||--o{ WIDGETS : contains
  WIDGETS ||--o{ ORDER_ITEMS : sold_as
  WIDGETS ||--o| INVENTORY : tracked_by
  ORDERS ||--o{ ORDER_ITEMS : contains
  USERS ||--o| CARTS : owns
  CARTS ||--o{ CART_ITEMS : contains

  USERS {
    guid id PK
    text email
    text password_hash
    text role
    guid security_stamp
    bool is_protected_admin
    bool two_factor_enabled
    text google_sub
    int  failed_access_count
    timestamptz locked_until
    timestamptz created_at
  }
  WIDGETS {
    guid id PK
    text name
    text description
    numeric price
    numeric weight_kg
    guid category_id FK
    text image_url
    bool is_active
  }
  INVENTORY {
    guid widget_id PK
    int  quantity_on_hand
    int  quantity_reserved
    int  version
  }
  ORDERS {
    guid id PK
    guid user_id FK
    text status
    numeric subtotal
    numeric shipping_cost
    numeric tax
    numeric total
    text payment_ref
    text card_last4
    timestamptz created_at
  }
```

Notes:
- `security_stamp` is the linchpin of §6.3 (global invalidation).
- `refresh_tokens` stores a **hash** of the token, plus `family_id`/`replaced_by` for **rotation + reuse detection**.
- `inventory` splits `quantity_on_hand` and `quantity_reserved`; `available = on_hand − reserved`. `version` (or `SELECT ... FOR UPDATE`) enforces no‑oversell concurrency (§8).
- Checkout idempotency lives in its own `idempotency_keys` table keyed on `(scope, key)`, **not** a column on `orders` → duplicate checkout submits collapse to one order (§8).
- `users.google_sub` links a Google identity to the local account (nullable, unique).
- Card data: **only** `card_last4` and a mock `payment_ref`. Never the PAN.

---

## 6. Authentication & the security model (the headline)

### 6.1 Token shape

- **Access token — JWT**, short‑lived (~10–15 min). Claims: `sub`, `role`, and a **`stamp`** claim = a snapshot of the user's `security_stamp`. Header carries a **`kid`** (key id).
- **Refresh token — opaque random** (not a JWT), long‑lived. Stored **hashed** server‑side, delivered to the SPA as an **httpOnly, Secure, SameSite** cookie so JS can't read it (mitigates XSS token theft).

**Where a session is created.** One collaborator, `ISessionIssuer`, mints the access token, mints and stores the refresh token, and returns the pair. Every path that finishes authenticating someone goes through it — password login, Google login, the 2FA step, recovery‑code login, and changing a password — and each gets a **fresh `family_id`**, because whatever sessions existed before are unrelated to this one. Keeping it in one place is a security property rather than a style preference: a change to how sessions are issued must land everywhere at once, and five copies make a partial change silent.

### 6.2 Refresh rotation + reuse detection

Rotation is deliberately **not** part of session creation above: continuing an existing family carries reuse detection and revokes the token being replaced, which is a decision about an existing session rather than the minting of a new one. `RefreshHandler` owns it.

Every refresh **rotates** the token: the old one is revoked and a new one issued in the same `family_id`. If a **revoked** refresh token is ever presented again (classic stolen‑token replay), we revoke the whole family — the thief and the victim both get logged out, which is the safe outcome.

*As built (December 22, 2026):* spending the old token and storing the new one is one transaction, so of two simultaneous uses one wins and the other counts as reuse. Ending a live session this way is written to `audit_events` as `session.refresh_reuse`. Signing out revokes the whole family too.

### 6.3 "Secure my account" — global, instant invalidation (two‑level rotation)

This is the "**should any account be compromised, rotate the token**" requirement. Two independent rotation levers:

**(a) Per‑user security stamp — the fast, targeted lever.**
Each access JWT carries the user's `security_stamp` as a claim. On **every** request, auth middleware compares the token's `stamp` claim to the current `security_stamp` in the DB (cached briefly). "Secure my account," password reset, and 2FA changes **rotate the stamp** → every previously issued access token instantly fails validation, and all that user's refresh tokens are revoked. No waiting for expiry.

**(b) Global signing‑key rotation — the platform lever.**
Signing keys live in a small key‑ring keyed by `kid`. Newly issued tokens use the **current** key; tokens signed by a **still‑trusted previous** key keep validating until they expire (rolling rotation, no mass logout). A **compromised key** is moved to a revoked set → every token with that `kid` is rejected immediately.

Together: (a) handles "this user was compromised," (b) handles "our signing key leaked."

### 6.4 Two‑factor (TOTP)

**How TOTP works (RFC 6238):** at enrollment the server generates a random **shared secret** and gives it to the user's authenticator app once (via QR). Both sides derive the same 6‑digit code by taking `counter = floor(unixTime / 30s)`, computing `HMAC‑SHA1(secret, counter)`, and truncating to 6 digits — so the code rotates every 30 seconds. Library: **Otp.NET**.

- **Enrollment:** issues a secret + QR; the user must confirm one working code before 2FA turns on (a mis‑scan can't lock them out). Recovery codes are shown once, stored hashed, single‑use.
- **Login challenge:** a valid password yields a limited‑scope **challenge token** (authorizes only the 2FA step, never catalog/checkout); submitting a valid TOTP code within the ±1‑step drift window yields full access + refresh tokens.
- **Recovery fallback:** a valid, unused recovery code authenticates and is consumed.
- **`TimeProvider` integration:** Otp.NET's `VerifyTotp` takes an explicit timestamp, so we pass `clock.GetUtcNow().UtcDateTime` — making 2FA deterministically testable.
- Failed 2FA/recovery attempts feed the **lockout** counter. Secrets and recovery codes are never logged.

*As built (December 22, 2026):* an authenticator code signs in once, even within its time window. The challenge token carries the security stamp, so a password reset ends a sign-in that is waiting for its code. The lockout count is cleared only when the whole sign-in succeeds. Turning 2FA on or off ends every session, and turning it off takes a code, checked by the same rules as signing in.

### 6.5 Immutable administrator

Enforced in **three** places (defense in depth), not just hidden buttons:

1. **Seeding:** on first migration, insert one admin with `is_protected_admin = true` and documented demo credentials.
2. **Domain/service guard:** any update/delete/role‑change/disable path checks `if (user.IsProtectedAdmin) return Result.Fail(...)` — rejecting the change **even if requested by that admin**.
3. **Data layer:** repository write methods refuse to mutate or delete the protected row (and/or a DB rule/trigger as a backstop).

A dedicated test *attempts* each mutation and asserts rejection. The protected admin is also **exempt from lockout/removal**, so the demo can always log in.

### 6.6 External identity — "Sign in with Google" (OIDC)

Google login is an *additional* front door, not a replacement: local email/password and Google both funnel into the **same** account and the **same** token model, so JWT rotation, the security stamp, and "secure my account" behave identically no matter how a user signed in.

- **Authorization‑code flow with PKCE** (OIDC). The API validates Google's ID‑token signature against Google's published JWKS and checks `iss`/`aud`/`exp` before trusting it.
- **Account linking:** a first Google login for a known email links to the existing local account (configurable); a new email creates a `Customer`. Stored via `users.google_sub`.
- After validating Google we mint **our own** access + refresh tokens — Google is only the authentication step.
- **2FA interplay:** Google users get their second factor from Google; our TOTP 2FA covers local‑password accounts.
- **The immutable admin stays local‑password only** — never dependent on Google — so the demo always works offline.
- Config: Google client ID/secret + redirect URI live in configuration/user‑secrets, **never committed**.

*As built:* the browser gets an ID token from Google and posts it to the API, so there is no client secret and no redirect. The first link to an existing account removes its password, 2FA and sessions. See [ADR-024](adr-024-google-oidc.md).

---

## 7. Time abstraction — `TimeProvider`

- Register the framework clock once: `services.AddSingleton(TimeProvider.System);`
- **Inject `TimeProvider`** into anything time‑dependent: token issuance/expiry, refresh rotation windows, TOTP validation, lockout windows, order timestamps.
- **Ban `DateTime.Now` / `DateTime.UtcNow`** in application code (review rule; optionally a banned‑symbols analyzer). Always `clock.GetUtcNow()`.
- In tests, use **`FakeTimeProvider`**: set an instant, advance it, and assert token expiry boundaries, lockout release, and TOTP step validity. This is the concrete payoff of the abstraction.

---

## 8. Checkout: concurrency, atomicity & idempotency

The trickiest correctness area; five guarantees:

1. **No overselling.** Stock decrement happens inside a DB transaction using optimistic concurrency (`inventory.version`) or pessimistic `SELECT ... FOR UPDATE`. If requested quantity exceeds available at commit time, the transaction fails and no order is created.
2. **Atomic order creation.** Reserve stock → create order → clear cart in **one** transaction (`IUnitOfWork` wrapping a Dapper `IDbTransaction`). Only an **approved** payment commits.
3. **Idempotency.** The client sends an `Idempotency-Key` header (a GUID per checkout attempt) and a duplicate submit returns the **original** order instead of charging/creating twice.

   As built this is a separate `idempotency_keys` ledger rather than the unique column on `orders` first sketched here, for two reasons the column could not cover. The key must be claimed **before** the order exists, or a crash between creating the order and recording the key leaves a paid order no retry can recognise; and the ledger stores the **response**, so a client whose connection dropped can recover its order number — a unique column can only reject the duplicate, never answer it. The claim itself is one `insert ... on conflict do nothing` on the primary key, which is the atomic check-and-create; concurrent arrivals that lose it get `409` while the first is in flight, and a replay of the stored response once it finishes. See [Payments](../handbook/05-payments.md#retry-safety-on-checkout).
4. **Idempotency at the provider too.** The ledger above protects the *order*; it is blind to a retry of the outbound call, so the Stripe PaymentIntent create carries its own `Idempotency-Key` (the order number). That is what makes the adapter's bounded retry of an unanswered charge safe, rather than a second charge.
5. **"We don't know" is not "no".** A charge the provider never resolves is `Indeterminate`, not declined: the order parks in AwaitingPayment holding its reservation, exempt from the stale-reservation sweep, and reconciliation later settles it from the provider's own record — a search, never a replayed create, because the order being probed may never have been charged. Nothing moves on anything but a definite answer. See [Payments](../handbook/05-payments.md#reconciliation).

*As built (December 22, 2026):* four more. One order has a [size limit](../handbook/05-payments.md#what-one-order-may-hold). A shopper who disconnects does not stop a checkout that has reserved stock. A checkout cut off by a server stop is [picked up by the sweep](../handbook/05-payments.md#orders-that-never-finish), and checked with the provider first when that provider keeps a record of charges. And a refund [holds the order](../handbook/05-payments.md#refunds) while the provider is asked, so it cannot be shipped or refunded twice meanwhile.

*As built (December 30, 2026):* three more. A cart can have only [one live order](../handbook/05-payments.md#one-cart-one-live-order), enforced by a unique index on `orders.cart_id`, because a page that is reloaded sends a new key. If the outcome of a charge [cannot be written down](../handbook/05-payments.md#when-the-outcome-cannot-be-written-down), the write is tried again and then left to reconciliation. And a payment that [arrives after its order failed](../handbook/05-payments.md#a-payment-that-arrives-too-late) is recorded and shown to staff, who refund it.

---

## 9. Payment — mock behind a production‑shaped port

Ports & Adapters, so a real gateway drops in later with zero changes to the use case.

```csharp
public interface IPaymentGateway
{
    Task<PaymentResult> AuthorizeAsync(PaymentRequest request, CancellationToken ct);
}
```

**`MockPaymentGateway`** returns **deterministic** results driven by the test card number (documented in the README), e.g. `4242 4242 4242 4242` → approved, `4000 0000 0000 0002` → declined, `4000 0000 0000 9995` → insufficient funds. It validates Luhn + expiry (via `TimeProvider`), never stores the PAN, and returns a mock `payment_ref` and `last4`.

✅ **Q6 RESOLVED — both (Aug 7, 2026):** ship the pure `MockPaymentGateway` as the **default** (zero‑setup, deterministic demo) **and** a `StripePaymentGateway` implementing the *same* `IPaymentGateway` against **Stripe test mode**, selectable by configuration. The `PlaceOrderHandler` use case is byte‑for‑byte unchanged; only the registered adapter differs. Stripe test mode uses published test cards + test keys (nothing real is charged) and adds `PaymentIntent` + **webhook** handling. The README documents the small extra setup (test API keys + webhook signing secret).

---

## 10. Shipping — pluggable strategy

```csharp
public interface IShippingCalculator
{
    ShippingQuote Quote(Cart cart, Address destination, ShippingMethod method);
}
```

Recommended default: a **composite** of small strategies so the calculation is visibly real: **weight‑based** (sum of `weight_kg × quantity` → tiered price), **zone‑based** (destination region → multiplier/fee), **method** (Standard/Express changes rate and estimated delivery window from `clock.GetUtcNow()`), and a **free‑shipping threshold**. Strategies are registered and selected by config.

---

## 11. Migrations without EF

- **DbUp** runs ordered, embedded **`.sql`** scripts on startup, tracking applied scripts in a journal table. Plain SQL keeps us "close to production" and reviewable.
- Seed data ships as idempotent scripts including **three demo accounts** documented in the README: (1) an **immutable admin** (`admin@widgetworks.demo`) managing widgets/inventory/orders, (2) a **manager** (`manager@widgetworks.demo`) with catalog and order-fulfilment rights but no delete or user management, and (3) a **demo customer** (`demo@widgetworks.demo`). Plus categories and sample **widgets**, each with a name, description, product image, price, weight, and opening quantity on hand (`quantity_reserved = 0`).
- Alternative: **FluentMigrator** for C#‑authored migrations with up/down.

---

## 12. Testing strategy

| Layer | Tooling | What we prove |
|---|---|---|
| **Unit** | xUnit + `FakeTimeProvider` | Token expiry/rotation edges, TOTP window, lockout release, order state machine, shipping math, immutable‑admin guard |
| **Integration** | xUnit + **Testcontainers (PostgreSQL)** | Real Dapper SQL: refresh rotation + reuse detection, atomic stock decrement / no oversell, idempotent checkout |
| **API/contract** | `WebApplicationFactory` | End‑to‑end auth flow: register → login → 2FA → refresh → secure‑my‑account invalidation |
| **Concurrency** | parallel integration test | Two buyers, one unit left → exactly one succeeds |

---

## 13. Cross‑cutting concerns

- **Validation:** FluentValidation as a Minimal‑API endpoint filter → `400` problem document.
- **Error mapping:** central handler → RFC 7807 `ProblemDetails`; expected failures flow through `Result<T>`.
- **Logging:** Serilog structured logs; **never** log secrets, tokens, PANs, TOTP secrets, or recovery codes.
- **Rate limiting:** ASP.NET Core rate limiter on `/auth/*`. *As built:* also on the catalogue, cart, checkout, order lookup, profile and webhooks, each with [its own budget](../handbook/02-architecture.md#request-limits-and-the-callers-address).
- **CORS:** locked to the SPA origin.
- **Secrets/config:** `appsettings` + env vars + user‑secrets in dev; nothing sensitive committed.
- **Audit:** security events → `audit_events` with actor, action, `TimeProvider` timestamp, source metadata.

---

## 14. Deployment & "run in one command"

**Docker Compose** with three services: `db` (postgres:16 with healthcheck + volume), `api` (.NET; runs DbUp migrations+seed on startup, waits for db healthy), `web` (the SPA). The README documents the demo admin credentials, test card numbers, and a short "exercise the security features" script. **Q9 (open):** optional cloud deploy for a live URL vs. clone‑and‑run only.

---

## 15. Architecture Decision Records (summary)

> **Tech stack approved by Burt on Aug 7, 2026** — statuses below are Accepted. Remaining open items are *scope* decisions (Q1, Q3–Q5, Q8, Q9), not stack.

| ADR | Decision | Status | Rationale (short) |
|---|---|---|---|
| ADR‑001 | Target **.NET 10 LTS** | ✅ Accepted | Current LTS; `TimeProvider` available |
| ADR‑002 | **Dapper**, not EF Core | ✅ Accepted | Explicit SQL, production‑close |
| ADR‑003 | **No MediatR**; plain handlers | ✅ Accepted | Same decoupling, less magic |
| ADR‑004 | **JWT access + rotating opaque refresh** | ✅ Accepted | Meets rotation/compromise brief |
| ADR‑005 | **Security stamp** for global invalidation | ✅ Accepted | Instant compromise response |
| ADR‑006 | **`kid`‑based signing‑key rotation** | ✅ Accepted | Retire leaked keys w/o mass logout |
| ADR‑007 | **TOTP** 2FA + recovery codes (Otp.NET) | ✅ Accepted | Offline, standard, no sender |
| ADR‑008 | **Immutable admin** enforced in domain+data | ✅ Accepted | Demo never breaks |
| ADR‑009 | **`TimeProvider`** everywhere | ✅ Accepted | Deterministic security tests |
| ADR‑010 | **Mock payment** + **Stripe test mode** behind `IPaymentGateway` | ✅ Accepted | Zero‑setup demo default; Stripe adapter proves the seam |
| ADR‑011 | **PostgreSQL 16** | ✅ Accepted | Free, prod‑common, concurrency |
| ADR‑012 | **React + TS SPA** | ✅ Accepted | Best JWT demo |
| ADR‑013 | **DbUp** SQL migrations | ✅ Accepted | No‑EF, versioned, reviewable |
| ADR‑014 | **Idempotency‑Key + atomic stock** on checkout | ✅ Accepted | No double charge / oversell |
| ADR‑015 | **Provider-level idempotency + reconciliation** for unconfirmed charges | ✅ Accepted | An unknown outcome is never treated as a refusal |
| ADR‑015 | **Google sign‑in (OIDC)** → our own JWTs | ✅ Accepted | Social login without ceding our session model |
| ADR‑016 | **Onion/Clean Architecture**, matching `ToDoApp` | ✅ Accepted | Consistency with your existing repo |
| ADR‑017 | **Inventory split** on_hand + reserved → available | ✅ Accepted | Reserve‑at‑checkout prevents oversell |

---

## 16. Decision log & what's left

**✅ Resolved:** Q2 Front end → React + TypeScript SPA; Q7 Database → PostgreSQL 16; Q6 Payment → Mock + Stripe test mode; full stack per §2 and ADRs 001–017.

**⏳ Still open (scope/product, not stack):**
1. **Q1 Roles** — add an editable "Manager" role, or just Customer + immutable super‑admin?
2. **Q3 Tax** — omit, a configurable flat rate, or a small zone table?
3. **Q5 Guest checkout** — allow buying without an account, or require registration?
4. **Q4 Coupons / promotions** — include as a stretch goal or leave out?
5. **Q8 Email** — preview inbox (mail catcher) vs. just logging rendered emails?
6. **Q9 Cloud deploy** — live hosted demo URL, or clone‑and‑run only?

*End of architecture proposal.*
