[← Handbook index](README.md) · [Project README](../../README.md)

# 9. Runbook — testing & going live (email, payments, Google)

Concrete steps to exercise each integration locally with **no external accounts**, and
exactly what changes to run it **for real**. All values follow the
[configuration & secrets rules](04-configuration-and-2fa.md): in dev set them with
`dotnet user-secrets` (or environment variables); in production use a secret store — never
`appsettings.json`.

**API base URL used below:** `http://localhost:8080` for the Docker stack, or
`http://localhost:5080` for [hybrid dev](03-setup-and-run.md). Adjust to your setup.
Setting a dev value looks like either of:

```bash
# from src/WidgetWorks.WebApi (Development environment) — persists across runs
dotnet user-secrets set "Payments:Provider" "Stripe"

# or an environment variable (loads in any environment) — the __ replaces the : separator
#   PowerShell:  $env:Payments__Provider = "Stripe"
#   bash:        export Payments__Provider=Stripe
```

Restart the API after changing config.

---

## Health probes — which one to point at what

Two endpoints answering two different questions. Wiring the wrong one is how a monitoring signal
ends up unable to report bad news.

| Endpoint | Answers | Touches the database | Point this at |
|---|---|---|---|
| `GET /health` | Did this process start correctly? | **No** | Keep-warm pings, first-boot provisioning checks |
| `GET /health/ready` | Can this instance serve a request right now? | **Yes** — `select 1` | Platform health probe, alerting, load-balancer rotation |

```bash
curl -i http://localhost:8080/health          # {"status":"ok","build":"...",...}
curl -i http://localhost:8080/health/ready    # {"status":"ready","database":"ok",...}
```

**Which version is running?** `/health` says so in `build`, whether it answers `200` or `503`. For a
deployed app it is `<commit>.<workflow run id>.<attempt>`, or `<commit>.manual.<time>.<id>` after a
deploy by hand. After a deploy, Azure lets the old version
answer for a while, so an `ok` on its own does not prove the new one started; check `build` too. A
`503` with no `build` came from Azure, not from the app. A Docker build has no git information and
says `unknown`.

**Why they are separate, and why it matters for the bill.** `/health` is pinged every few minutes to
hold a free-tier App Service instance loaded. If that ping woke the database each time it would hold
a metered resource awake around the clock — roughly 180 CU-hrs against Neon's 100 CU-hr monthly free
allowance. Warming the app while letting the database sleep is deliberate.

So: **never point a scheduled warm-up at `/health/ready`**, and never make `/health` query the
database. They look interchangeable and are not.

Both return only the failing exception's *type* with a `503`, `/health` in `detail` and
`/health/ready` in `reason` — never the message, because a connection error can carry a host name or
a user and the endpoints are anonymous. The app writes the reason to its log, without the connection
settings. On Azure that log is kept only if [application logging is on](#turning-the-application-log-on).

## Turning the application log on

Azure does not keep what the app writes unless it is told to, and then `az webapp log tail` has nothing
to show. The `audit_events` table and Azure's own activity log do not depend on this setting.

Keeping the log is free. It goes to the web app's own disk, within the storage the F1 plan includes, and
the CLI limits it to 100 MB and 3 days:

```bash
az webapp log config --name <app> --resource-group <rg> --docker-container-logging filesystem
az webapp log show --name <app> --resource-group <rg> --query httpLogs.fileSystem   # enabled: true
az webapp log tail --name <app> --resource-group <rg>
```

**Turn it on only for a build that has `RedactedEmailSender`.** Outside Development that class logs an
email's subject and a masked address. Earlier builds were not made for a log that is kept
([bug 67](08-bugs-and-lessons.md)). It arrived in the same change as this section, so check that `build`
in `/health` names that commit or a later one. `Provision.ps1` leaves logging alone for the same reason.

The log still holds order numbers, so treat it as private. To turn it off again, use
`--docker-container-logging off`.

## Tracing a failure a customer reports

Every response carries an `X-Correlation-Id` header, and a `500` repeats it in the body:

```json
{ "error": "Something went wrong on our side. Quote the reference below if you contact us.",
  "correlationId": "0HN7…" }
```

The same id is on the log line for that request, so a customer report becomes a lookup rather than a
search through everything that happened at that minute:

```bash
# Azure App Service log stream; empty until the application log is on, see above
az webapp log tail --name <app> --resource-group <rg> | grep 0HN7
```

If the caller supplied `X-Correlation-Id`, that value is kept so a trace spans several services —
sanitised first, because it reaches log messages and text carrying newlines could otherwise forge
whole entries.

## Email

### Test locally — Dev sender (default, zero setup)

`Email:Provider` defaults to **`Dev`**, which writes to the **API log (stdout)** instead of sending.
In the Development environment, which `docker compose` and `dotnet run` both use, it writes the whole
message. Anywhere else, production included, it writes one line with the subject and a masked
recipient (`j***@example.com`), and the email is not delivered.

1. In the store, use **Sign in → Forgot password** (or just place an order for a receipt).
2. Read the full email — including the password-reset link — in the API terminal (Development only).

So the reset link points at your SPA, set the public base URL (Docker SPA is `:3000`,
hybrid-dev Vite is `:5173`):

```bash
dotnet user-secrets set "App:BaseUrl" "http://localhost:5173"
```

### Test with a real inbox UI — Mailpit

A local SMTP catcher gives you a browser inbox — with the real HTML — without sending
anything externally. **`docker compose` already runs one**, so under Docker you only need to
point the app at it. In `.env`:

```
Email__Provider=Smtp
Email__Host=mailpit
Email__Port=1025
Email__UseStartTls=false
```

Running the API on the host instead (hybrid dev), the same settings go to user-secrets and
the host is `localhost`:

```bash
dotnet user-secrets set "Email:Provider" "Smtp"
dotnet user-secrets set "Email:Host" "localhost"
dotnet user-secrets set "Email:Port" "1025"
dotnet user-secrets set "Email:UseStartTls" "false"
```

**`UseStartTls` must be `false`** — port 1025 is plain SMTP, and leaving STARTTLS on makes
every send fail. Trigger an email and read it at **http://localhost:8025**.

### Go live — real SMTP

Point at any provider (SendGrid, Mailgun, SES, Postmark) via the **secret store**:

```
Email__Provider=Smtp
Email__Host=smtp.sendgrid.net
Email__Port=587
Email__Username=apikey
Email__Password=<real key>            # secret
Email__UseStartTls=true
Email__FromAddress=no-reply@yourdomain.com
Email__FromName=WidgetWorks
```

Provider-side, verify your sending domain (SPF/DKIM) or mail will land in spam. Sending is
best-effort — a failed email never rolls back a paid order or a status change.

---

## Payments

### Test locally — Mock gateway (default, no card, no charge)

`Payments:Provider` defaults to **`Mock`**. In the checkout UI:

- **Card** or **Google Pay** → order settles immediately to **Paid**.
- **Klarna — Pay later** → order becomes **AwaitingPayment**; on the confirmation page click
  **Approve payment** (or **Simulate decline**) to fire the webhook and settle it.
- **Test: declined card** → the decline path.

Or settle an async order by hand:

```bash
curl -X POST http://localhost:8080/webhooks/payments/mock \
  -H 'Content-Type: application/json' \
  -d '{"reference":"<paymentReference from checkout>","outcome":"succeeded"}'
```

### Test with Stripe test mode (real integration, still no money)

```bash
dotnet user-secrets set "Payments:Provider" "Stripe"
dotnet user-secrets set "Payments:Stripe:SecretKey" "sk_test_...."
```

> **Note:** the SPA's buttons send *demo* tokens that only the Mock gateway understands, so
> they won't work against Stripe (real card entry needs Stripe's Payment Element — the
> documented drop-in not yet wired into the SPA). To test **Stripe**, drive the API directly
> from the **Scalar UI** (`/scalar/v1`) or curl, sending a Stripe **test PaymentMethod** as
> the `paymentToken`:
>
> - `pm_card_visa` → succeeds
> - `pm_card_chargeDeclined` → declined

For the async/redirect webhook in test mode, forward events with the Stripe CLI (it prints a
signing secret):

```bash
stripe listen --forward-to localhost:8080/webhooks/payments/stripe
dotnet user-secrets set "Payments:Stripe:WebhookSecret" "whsec_...."
```

### Go live — real payments

Same integration, your **live** keys via the **secret store** only:

```
Payments__Provider=Stripe
Payments__Stripe__SecretKey=sk_live_....       # secret
Payments__Stripe__WebhookSecret=whsec_....     # secret
```

1. In the Stripe dashboard, register your production webhook endpoint
   `https://yourdomain/webhooks/payments/stripe` and use the signing secret it gives you.
2. Wire Stripe's **Payment Element** into the SPA checkout so real cards can be entered
   (the drop-in point; the current demo tokens are Mock-only).
3. `.gitleaks.toml` blocks committing `sk_live_*` — keys must come from secrets.

See [Payments](05-payments.md) for the full model (async settlement, webhooks, test cards).

---

### When a payment needs a person

Nearly everything settles itself. These are the three cases that do not, and all surface in one
place: **Admin → Orders**, above the order list. On a healthy day it shows nothing.

**An order paid after it had failed.** The customer has been charged, but the order had expired or its
payment had been refused, and its stock is back on sale. Open it and refund it: nothing else will. The
customer is emailed, no stock moves, and the order leaves the list once all of it is refunded. The audit
trail has it as `order.paid_late`.

If the API is ever rolled back to a version without this list, the refunds still owed are in the database:

```sql
select order_number, total, refunded_total, payment_reference
from orders where late_payment_at is not null and status = 'PaymentFailed';
```

That older version cannot refund a failed order, so refund it in the provider's dashboard, using the
`payment_reference`. Our database does not learn of that refund: once the newer API is back, the order is
still on the staff list, so check the dashboard before refunding anything from there.

Roll the website back with the API. The newer admin page tells staff that a stock change is safe to send again,
which is only true of an API that reads the `Idempotency-Key`.

**An order with an unconfirmed payment.** The provider never said whether the charge went through,
so the order sits in `AwaitingPayment` holding its stock, and it is deliberately exempt from the
sweep that expires abandoned reservations — failing a charge that may have succeeded is worse than
holding the stock. Reconciliation probes the provider within a minute of the order being placed and
again while any remain unresolved, so an entry here normally disappears on its own.

If one does not, the log says so, once per pass (in production, only with
[the application log on](#turning-the-application-log-on)):

```
N order(s) still have an unknown payment outcome after this pass and are holding stock.
```

and per order, after `Reconciliation:EscalateAfterHours` (4h):

```
Order WW-… has been unreconciled since … — … It still holds its stock reservation and needs a
human to check Stripe and settle it by hand.
```

That is the signal to look the order number up in the provider's dashboard (it is in the
PaymentIntent's `order_number` metadata). As soon as the provider gives a definite answer, the next pass
settles the order. The admin page has no button that marks an order paid or failed, and nothing automated
will decide it either: if neither we nor the provider can say what happened, a guess is how a paid
customer gets told they were not.

**If the provider has no PaymentIntent for that order number**, it never received the charge: the server
stopped, or lost its connection, just before. No answer will ever come, and the order holds its stock until
you fail it. Check that nothing was charged first, then run this against the database. It does what a failed
payment does, and changes nothing if the order has been settled in the meantime:

```sql
with failed as (
    update orders set status = 'PaymentFailed', payment_unconfirmed_at = null, updated_at = now()
    where order_number = 'WW-…' and status = 'AwaitingPayment' and payment_unconfirmed_at is not null
    returning id)
update widgets w set quantity_reserved = w.quantity_reserved - i.quantity, updated_at = now()
from order_items i join failed f on f.id = i.order_id
where w.id = i.widget_id;
```

A payment that stays in `processing` at the provider is different: it is still being decided. The order
leaves the list each time the provider says so, comes back when it expires again, and keeps its stock until
the provider settles it.

An order can also land here when the server or the database stopped in the middle of a checkout. The next
reconciliation pass picks it up once it is `Reconciliation:InterruptedAfterMinutes` (6) old. That pass
runs within minutes if checkout could still ask for it, and with the hourly sweep if not. An expired order
whose payment could not be cancelled lands here too. With the mock provider there is
nobody to ask, so the sweep fails the order and puts the stock back
([details](05-payments.md#orders-that-never-finish)).

**Orders that look like duplicates.** Same customer, same total, placed within ten minutes, neither
already failed or cancelled. A heuristic for a human — two identical orders minutes apart are
usually a mistake and occasionally a customer who meant it, and no query can tell those apart. Open
both and refund one if it was a mistake.

### A customer who has lost their second factor

There is no self-service way back: losing both the authenticator and the recovery codes means the
account is unreachable, because signing in needs a code only they have. Turning 2FA off needs one too,
even on a device that is still signed in.

Call `POST /admin/users/{id}/reset-2fa`; the web app has no page for it. It needs no code, and is refused
for your own account while your 2FA is on: turn that off with a code, like anyone else.
The demo's published administrator sign-in cannot do it, because everyone has that one. It takes an
administrator account of your own: register one, then set its `role` to `Administrator` in the database.
Administrator only — never Manager — because clearing a second factor is an account-takeover
primitive. Verify who you are talking to out of band first; the route assumes you already have.

It also ends every session the customer had. It lands in `audit_events` as `2fa.reset_by_admin`, naming both the customer and the
administrator who did it:

```sql
select created_at, action, detail, user_id
from audit_events
where action in ('2fa.reset_by_admin', '2fa.disabled')
order by created_at desc;
```

Large retailers answer the same problem with staffed identity verification, or sidestep it with
cloud-synced passkeys. This is the small-merchant version, and it is the honest limit of what a
single-operator store can offer.

### A customer who thinks someone else is in their account

`POST /admin/users/{id}/revoke-sessions` (Administrator only; the web app has no page for it) signs the
account out everywhere and lifts a lock. From the demo's published administrator sign-in it only signs
the account out, and a lock stays until it runs out. It does not change the password, so ask the customer to reset
that too, which also ends every session. A customer who can still sign in has the same action on the
account security page: **Sign out all devices**.

These entries show what happened:

| Action in `audit_events` | Means |
|---|---|
| `session.refresh_reuse` | A refresh token that had already been replaced came back, and the session was ended. A copied token looks like this |
| `login.lockout` | Too many wrong passwords or codes; the account locked itself |
| `login.locked` | A sign-in, or turning 2FA off, was refused because of that lock |
| `2fa.disable_refused` | Someone signed in to the account tried to turn 2FA off with a wrong code or none |
| `login.google_linked` | An existing account was linked to Google, and its old password and 2FA were removed |
| `account.secured` / `account.secured_by_admin` | Every session was ended by the customer / by an administrator |

### Putting the demo widgets back

Restart the API. That restores the details of the 75 original widgets, but not their stock. See
[Protecting the demo](06-database.md#protecting-the-demo).

### Finding an order

**Admin → Orders** lists the fifty most recent. For anything older, search by **order number or the
customer's email** — `GET /admin/orders/search?q=`. Before that existed, staff could reach only those
fifty or an order whose GUID they somehow had, which made every other staff action conditional on the
order being recent. The results show a masked address (`j***@example.com`), so search with the full
address the customer gives you.

A customer with no account can find their own order at **/track-order** with the order number and the
email they used. Both are required there, unlike the staff search: knowing an order number must not be
enough to read a stranger's address.

### Refunding

**Admin → Orders → open the order → Refund order.** Leave the amount blank for the whole remaining
balance, or type a plain figure such as `10.50` for a partial refund. Anything else, such as `$10` or
`10,50`, is refused and refunds nothing. A part-refunded order stays `Paid` (goods are still
owed) and only becomes `Refunded` once nothing is; stock returns to sale at that point.

Worth knowing before you click:

- **Only a paid order, one that was cancelled after it was paid, or a failed one that was paid late.** Once it has shipped, this
  refuses — the goods are in transit, and that is a returns conversation rather than a button.
- **Cancelling returns no money.** To give it back, open the cancelled order and refund it. The stock
  is already back on sale, so the refund does not release it again. A part refund leaves the order
  `Cancelled`, a full one makes it `Refunded`, and the customer is emailed each amount.
- **"This order is being changed by someone else"** means another refund or status change is in
  progress. Nothing was paid by your click. Reload the order before trying again.
- **"The refund could not be confirmed"** means exactly that. The order is left untouched on
  purpose. **Do not press it again** — check the provider first, because the money may already have
  gone and a second attempt would pay out twice. The attempt is in the audit trail as
  `order.refund_unconfirmed`.

Every refund, refusal and status change is written to `audit_events` with the staff member who did
it, so "who refunded this order" is a query rather than a search through logs:

```sql
select created_at, action, detail, user_id
from audit_events
where action like 'order.%' and detail like '%WW-20260501-ABC123%'
order by created_at;
```

A null `user_id` means the system did it — reconciliation settling a charge nobody pressed a button
for.

## Google sign-in (OAuth)

The sign-in button needs a real **OAuth 2.0 Client ID** — there's no offline stand-in.

### Create the client + test locally

1. Google Cloud Console → **APIs & Services → Credentials → Create OAuth client ID →
   Web application**.
2. Under **Authorized JavaScript origins**, add your SPA origin
   (`http://localhost:5173` for hybrid dev, or `http://localhost:3000` for Docker).
3. Set the client id (public, `…apps.googleusercontent.com`) in **both** the API and the web app:

```bash
# API (Development):
dotnet user-secrets set "Google:ClientId" "<id>.apps.googleusercontent.com"
```

```
# web/.env.local (git-ignored), then restart `npm run dev`:
VITE_API_BASE_URL=http://localhost:5080
VITE_GOOGLE_CLIENT_ID=<id>.apps.googleusercontent.com
```

Reload the store and use **Sign in with Google**. The browser gets an ID token and posts it
to `POST /auth/google`; the API validates it against Google's JWKS (issuer, audience = your
client id, signature, expiry) — **no client secret** is used in this flow.

### Go live

- Add your production origin (`https://yourdomain`) to Authorized JavaScript origins, and
  **publish** the OAuth consent screen (Google verifies it for external users).
- Supply the client id as `Google__ClientId` in the API's Azure App Service settings, and as the
  `VITE_GOOGLE_CLIENT_ID` GitHub Actions **Variable** for the web build.

See [Configuration → Google sign-in setup](04-configuration-and-2fa.md#google-sign-in-setup).

---

## Where values go — dev vs. live (summary)

| | Local dev | CI / build | Production |
|---|---|---|---|
| Non-secrets (provider flags, client id, `VITE_*`) | user-secrets / `.env.local` | GitHub Actions **Variables** | Azure App Service **Application settings** |
| Secrets (`sk_live_`, SMTP password, `whsec_`, DB password, JWT key) | user-secrets / git-ignored `.env` | GitHub Actions **Secrets** | Azure **Application settings** / **Key Vault** |

Never `appsettings.json`. Full precedence and the complete key table:
[Configuration, secrets, email & 2FA](04-configuration-and-2fa.md).
