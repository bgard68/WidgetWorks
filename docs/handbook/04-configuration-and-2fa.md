[← Handbook index](README.md) · [Project README](../../README.md)

# 4. Configuration, secrets, email & 2FA

## The one rule

**No secret, token, key, connection string, or client id is ever committed.** `appsettings.json`
holds only **non-secret defaults and structure** (log levels, JWT issuer/audience/`kid`, token
lifetimes, demo seed *emails*). The only tracked config *files* with placeholder-ish values are
`.env.example` and `web/.env.example` (scanned like any other file; `.gitleaks.toml` allows the placeholders). `.gitignore` blocks `.env`, `secrets.json`,
keys/certs; gitleaks scans every push to `main` and every pull request.

## Configuration precedence

ASP.NET Core layers configuration sources; **later wins**:

```
appsettings.json                         non-secret defaults & structure ONLY
   ↓ overridden by
.NET user-secrets (Development only)      LOCAL DEV — stored in your OS profile, never in the repo
   ↓ overridden by
environment variables                     the source of truth for real values, from:
                                            • GitHub Actions Variables / Secrets   (CI & build)
                                            • Azure App Service "Application settings"
                                              / Key Vault references                (production)
                                            • plain env vars, or a git-ignored .env  (Docker Compose)
```

So the intended flow for **anything sensitive or environment-specific** is: pull it from an
**environment source first** (GitHub, Azure, env vars); fall back to **user-secrets** for local
`dotnet run`; and put it in `appsettings.json` **only if it is a non-secret default**. Nothing
sensitive is hard-coded.

Keys map to env vars with the double-underscore convention that stands in for the `:` section
separator: `Jwt:SigningKey` → `Jwt__SigningKey`, `ConnectionStrings:WidgetWorks` →
`ConnectionStrings__WidgetWorks`, `Payments:Stripe:SecretKey` → `Payments__Stripe__SecretKey`.
(Azure App Service and GitHub both let you set these `__` names directly.)

The **web** app follows the same rule with Vite's `VITE_*` build-time variables: injected from
**GitHub Actions Variables** in CI or a git-ignored **`web/.env.local`** in dev — never committed.
The Google *client id* is public (it ships in the browser bundle) but is still kept out of source
by policy.

## What goes where — and why

| Setting (config key) | What it is | Where it lives | Why |
|---|---|---|---|
| `Jwt:SigningKey` | HMAC key for signing JWTs | env / GitHub Secret / Azure setting / Key Vault; user-secrets in dev | Secret; long-lived signing material. |
| `ConnectionStrings:WidgetWorks` or `Postgres:*` | DB connection / password | env / Azure setting / Key Vault; user-secrets or `.env` in dev | Secret; the DB password. |
| `Seed:DemoAdminPassword`, `Seed:DemoManagerPassword`, `Seed:DemoCustomerPassword` | Demo seed passwords | env / `.env` / user-secrets | Throwaway, documented — the sanctioned exception. |
| `Google:ClientId` | Google OAuth **client id** | env / GitHub Variable / Azure setting | **Public** (ships in the browser too); kept out of source by policy, not because it's secret. |
| `Payments:Provider` | `Mock` (default) or `Stripe` | env / appsettings | Not secret. |
| `Payments:Stripe:SecretKey` | Stripe secret key (`sk_test_`/`sk_live_`) | env / GitHub Secret / Azure setting / Key Vault | Secret; never committed. |
| `Payments:Stripe:WebhookSecret` | Stripe webhook signing secret (`whsec_`) | env / secret store | Secret. |
| `Email:Provider` | `Dev` (log) or `Smtp` | env / appsettings | Not secret. |
| `Email:Host/Port/Username/Password/...` | SMTP settings | env / secret store; user-secrets in dev | Password is secret. |
| `Cors:AllowedOrigins` | Browser origins allowed to call the API | env / appsettings | Not secret. |
| `App:BaseUrl` | Public SPA URL (used in email links) | env / appsettings | Not secret. |
| `RateLimiting:TrustForwardedFor` | Whether `X-Forwarded-For` may be believed | env / appsettings | Not secret, but **load-bearing** — see below. |
| `RateLimiting:TrustedProxyHops` | How many proxies in front append to that header | env / appsettings | Not secret, but **load-bearing** — see below. |
| `RateLimiting:Auth\|Checkout\|Lookup\|Register\|RegisterTotal\|Password\|Account\|Browse\|CartAdd\|Webhook` | Throttling budgets, all per caller except `RegisterTotal` | env / appsettings | Not secret; tune during an incident without a redeploy. |
| `Reservations:*` | Stale-reservation sweep window, interval, batch, on/off | env / appsettings | Not secret. |
| `VITE_API_BASE_URL`, `VITE_GOOGLE_CLIENT_ID` | Web build-time config | GitHub Actions **Variables** (CI) / `web/.env.local` (dev) | Public; injected at build time, never committed. |

**Why user-secrets vs `.env`:** user-secrets is read by the .NET app when you run it directly
(`dotnet run`, Development environment) — it lives in your OS profile, outside the repo. A
container can't read your host user-secrets, so the Docker path uses a git-ignored `.env` for
Compose variable substitution. In CI/prod, use **GitHub Actions Secrets** and **Azure App Service
settings / Key Vault**. See [`docs/local-development.md`](../local-development.md).

## Throttling, and the one setting that can cause an outage

Every route except the two health checks is rate limited. Budgets live in `appsettings.json` so they
can be tightened during an incident without a redeploy:

```json
"RateLimiting": {
  "TrustForwardedFor": false,
  "TrustedProxyHops": 1,
  "Auth":     { "PermitLimit": 20, "WindowSeconds": 60 },
  "Checkout": { "PermitLimit":  8, "WindowSeconds": 60 },
  "Lookup":   { "PermitLimit": 10, "WindowSeconds": 60 },
  "Register":      { "PermitLimit":  20, "WindowSeconds": 3600 },
  "RegisterTotal": { "PermitLimit":  60, "WindowSeconds": 3600 },
  "Password":      { "PermitLimit":  60, "WindowSeconds": 3600 },
  "Account":  { "PermitLimit": 60,  "WindowSeconds": 60 },
  "Browse":   { "PermitLimit": 300, "WindowSeconds": 60 },
  "CartAdd":  { "PermitLimit": 30,  "WindowSeconds": 60 },
  "Webhook":  { "PermitLimit": 300, "WindowSeconds": 60 }
}
```

The three hourly budgets protect the host, not an account. Hashing a password is slow on purpose, and
the free tier has a daily CPU allowance. `Register` covers new accounts.
`Password` covers sign-in, password reset and password change. Both apply on top of `Auth`.
`RegisterTotal` is the only budget everybody shares. Sign-in has no such ceiling, because whoever
filled it would lock every customer out. It counts only registrations that get as far as hashing a
password, not ones refused for a bad address, a weak password or an email already in use. When
it is full, sign-in, Google sign-in and guest checkout carry on.

`Browse` covers the catalogue, the cart, quotes, a customer's orders and the staff pages. `Account`
covers the profile and 2FA setup. `Webhook` is wide because a payment provider sends everybody's
events from a few addresses.

**`TrustForwardedFor` decides whether throttling works at all behind a proxy.** The limiter
partitions by caller. Behind a reverse proxy every request arrives carrying the *proxy's* address,
so with this left `false` every caller in the world collapses into one partition and the limiter
becomes a global cap that the first busy minute trips for everybody — a self-inflicted outage with
nothing in the logs to explain it.

The inverse is the security mistake: set `true` with no proxy in front and a caller can forge the
header, minting a fresh partition per request and opting out of throttling entirely.

| Deployment | Setting |
|---|---|
| Behind App Service, a load balancer, Cloudflare, any reverse proxy | `true` |
| Direct to the app, local development, container with no proxy | `false` |

### `TrustedProxyHops` decides *which* entry is believed, and that is the security half

Turning `TrustForwardedFor` on is necessary but not sufficient. A proxy **appends** to
`X-Forwarded-For`; it does not replace what arrived. A caller sending `X-Forwarded-For: 9.9.9.9`
reaches the app as `9.9.9.9, <their real address>`, so the *leftmost* entry — the intuitive reading,
and the one this app shipped with — is a value the caller chose. Change it per request and you mint
a fresh partition every time: throttling defeated, with `TrustForwardedFor` correctly set to `true`.

The entry a trusted hop wrote is found by counting from the **right**. With `h` proxies in front,
the client sits at `count - h`, and everything to its left is caller-supplied and ignored.

| Deployment | `TrustedProxyHops` |
|---|---|
| App Service, or any single reverse proxy | `1` |
| CDN or WAF in front of App Service | `2` |

Set it too high and the count runs off the front of every chain, each request falls back to the
proxy's own address, and you are back to the global cap above with a setting that reads as correct.

Entries are normalised to a bare address before use, which matters on App Service specifically: it
appends the client as `ip:port`, and the source port is ephemeral. Left in the key, throttling would
partition per *connection* rather than per caller — the same hole by a different route.

An IPv6 caller is counted by its /64 network, because one subscriber can use any address in it.

**`ASPNETCORE_FORWARDEDHEADERS_ENABLED` does not change any of this.** Azure's .NET image sets it to
`true`, which adds the framework's own middleware in front of the app. The app stops that middleware
from touching `X-Forwarded-For`, so the two settings above work the same with the variable on, off or
missing. Do not add `UseForwardedHeaders()` for the client address:
there must be one reader of that header.

The app watches real traffic and logs a warning **once** when configuration and traffic disagree —
header present but untrusted, trusted but no header, or a hop count higher than the chain arriving.
If you see any of those warnings, the setting is wrong — it is not advisory.

There is deliberately **no budget for the whole API**: a busy catalogue would use up everybody's
sign-in. Each endpoint draws on the budgets named for it.

### The counters are per-instance, and that is a deployment constraint

Throttling state lives in the serving process's memory. That is exactly right on the **F1 tier**,
which runs a single instance — there is one counter table and it is the whole picture.

It stops being right the moment a second instance exists. Each one keeps its own counters and
enforces the configured budget separately, so two instances allow **twice** the configured limit,
four allow four times. Nothing errors and nothing is logged; the numbers in `appsettings.json`
simply stop being the numbers in effect.

`ScaleOutCheck` warns once at startup when `WEBSITE_SKU` names a tier that *can* run more than one
instance (anything other than `Free` or `Shared`). It reports capability rather than actual instance
count, because no instance can see how many siblings it has — and on an autoscaling plan the second
one can arrive at any moment, by which time the limits are already wrong.

Before scaling out, move the counters to a store the instances share. `Azure Cache for Redis` is the
usual choice; note it has no free tier, which is why this application does not use one today. The
database is **not** a substitute: counters are written on every request, including rejected ones, so
a serverless database would be billed for compute in proportion to the abuse the limiter exists to
absorb.

## Reclaiming stock from unfinished payments

An order whose payment settles asynchronously holds its stock while it waits for a provider webhook.
If that webhook never arrives — provider outage, dropped delivery, a shopper closing the tab at the
bank's redirect — the stock would be held forever. A background sweep returns it:

```json
"Reservations": {
  "Enabled": true,
  "ExpireAfterMinutes": 90,
  "SweepIntervalMinutes": 60,
  "BatchSize": 100
}
```

`ExpireAfterMinutes` is a trade, not a tuning knob. Too short and a slow but honest bank redirect
loses a customer's basket; too long and abandoned or abusive orders hold the catalogue hostage.
Ninety minutes is longer than any interactive redirect and stays longer than the sweep interval.
The sweep runs **hourly** so Neon's serverless compute can suspend between passes — a more frequent
timer would keep the database awake around the clock. A store with scarce stock should shorten both
together, keeping `SweepIntervalMinutes` below `ExpireAfterMinutes`.

`BatchSize` caps one pass, so a backlog is worked through over several sweeps rather than one long
transaction. `Enabled: false` turns the sweep off for a host that should not run background work.

The sweep also picks up orders left in **Pending**. Checkout finishes even when the shopper
disconnects, so an order that old means the server itself stopped partway. With the mock gateway it is
released; with a gateway that keeps a record of charges it is handed to reconciliation instead,
because the money may have been taken.

Releasing reuses the same transactional path as a reported payment failure, so a webhook landing
during a sweep cannot double-release: whichever writes first wins and the other is declined.

## Email setup

`IEmailSender` has two adapters, chosen by `Email:Provider`:

- **`Dev`** (default) — writes each message to **stdout** (the API container log). Great for
  local dev with no mail server; you'll see the password-reset link right in the logs. That needs
  `ASPNETCORE_ENVIRONMENT=Development`, which both `docker compose` and `dotnet run` set. In any
  other environment only the subject and a masked recipient (`j***@example.com`) are logged,
  because a reset link in a production log lets anyone who can read the log take over the account.
- **`Smtp`** — real delivery via any SMTP host. Configure and it just works:

```
Email__Provider=Smtp
Email__Host=smtp.your-provider.com
Email__Port=587
Email__Username=apikey-or-user
Email__Password=<secret>          # env / secret store / user-secrets only
Email__UseStartTls=true
Email__FromAddress=no-reply@yourdomain.com
Email__FromName=WidgetWorks
```

Works with SendGrid, Mailgun, Postmark, or a **local mail catcher**.

### Reading real mail locally (Mailpit)

`docker compose` ships a **Mailpit** service so you can exercise the true `Smtp` path — and
see the **HTML** bodies, which the `Dev` sender never shows — without an account or a
credential. Put this in `.env` and `docker compose up -d`:

```
Email__Provider=Smtp
Email__Host=mailpit
Email__Port=1025
Email__UseStartTls=false
```

`Email__UseStartTls=false` is the one that catches people: it defaults to **true**, but
Mailpit's 1025 is plain SMTP, so leaving it on makes every send fail. Read the captured mail
at **http://localhost:8025**.

Sending is **best-effort** at call sites: a failed email never rolls back a paid order or a
status change. Because callers swallow the error, `SmtpEmailSender` logs
`[email] FAILED …` before throwing — otherwise a misconfigured host is invisible. The line gives the
subject, a masked recipient, the exception types and the SMTP status code, for example
`SmtpException GeneralFailure (-1), caused by SocketException ConnectionRefused`. The server's own
reply is left out because it usually quotes the address; look it up in the mail provider's log.
Production upgrade path (MailKit) is documented in
[ADR-023](../architecture/adr-023-transactional-email.md).

## Google sign-in setup

1. In Google Cloud Console, create an **OAuth 2.0 Client ID** (Web application) and add
   your web origin (e.g., `http://localhost:3000`) to authorized JavaScript origins.
2. Put the **client id** in two places (it's public):
   - API: `Google__ClientId=<id>.apps.googleusercontent.com`
   - Web: `VITE_GOOGLE_CLIENT_ID=<id>.apps.googleusercontent.com`
3. The browser uses Google Identity Services to get an **ID token** and POSTs it to
   `POST /auth/google`; the API validates it against Google's JWKS (issuer, audience =
   your client id, signature, expiry), then finds/links/creates the user and issues our
   own tokens. **No client secret** is used in this flow. See
   [ADR-024](../architecture/adr-024-google-oidc.md).

**The first Google sign-in to an existing account clears it.** The password, 2FA and its recovery
codes, unused reset links and every session are removed, because Google proves who owns the address
and registering does not. To use a password as well, choose a new one through "Forgot password", then
turn 2FA on again. An account already linked to a different Google account is refused, and so are the
shared demo accounts.

## How to set up 2FA (TOTP)

2FA is real TOTP (authenticator apps like Google Authenticator, Authy, 1Password). A
signed-in user enables it like this:

1. **Start enrollment** — `POST /2fa/enroll` (authenticated). Returns:
   - `secretBase32` — the shared secret, and
   - `otpAuthUri` — an `otpauth://totp/…` URI you can render as a **QR code** or paste into
     the authenticator app.

   This is refused while 2FA is already on. To move to a new authenticator, disable 2FA first.
2. **Add it to your authenticator** — scan the QR / enter the secret. The app now shows a
   rotating 6-digit code (SHA-1, 30-second period).
3. **Confirm** — `POST /2fa/enroll/confirm` with `{ "code": "<current 6 digits>" }`. On
   success it returns **10 single-use recovery codes** (store them safely) and enables 2FA.
   Enabling 2FA signs you out everywhere, this device included. Sign in again with a code.
4. **From now on, login is two-step** — `POST /auth/login` returns
   `{ twoFactorRequired: true, challengeToken }`; submit the current code to
   `POST /auth/2fa` with `{ challengeToken, code }` to get tokens. Lost your device?
   Use a recovery code at `POST /auth/2fa/recovery`. Each authenticator code signs in once, and
   wrong codes count towards the same lock as wrong passwords. A password reset or "secure my
   account" ends a sign-in that is still waiting for its code.
5. **Disable** — `POST /2fa/disable` (authenticated) with `{ "code": "<current 6 digits>" }` or
   `{ "recoveryCode": "<an unused one>" }`, or use **Login and security** on the website. Being signed
   in is not enough. The rules are those of signing in: a code works once, so wait for the next one if
   you have just used it, and a wrong or missing code is refused with a 400 and counts towards the lock.
   This also signs you out everywhere. While 2FA is off, the request needs no code and signs nobody out.

   Lost both the authenticator and the recovery codes? An administrator can
   [reset it](09-runbook.md#a-customer-who-has-lost-their-second-factor), for any account but their own.

The end-to-end smoke test (`scripts/smoke-test.ps1`) performs this whole flow
programmatically — it computes real TOTP codes, enrolls, confirms, and completes a
challenge login — so you can see it working. Underlying design:
[ADR / arch §6.4](../architecture/02-Architecture-and-Technical-Design.md).
