---
name: verify
description: How to get a running WidgetWorks and drive it — launch recipes, the ports that matter, demo sign-ins, and the flows worth exercising. Read this before verifying a change at runtime; it is the handle, not a command to run.
---

# Getting a handle on WidgetWorks

This is the launch-and-drive recipe, kept here so a verification session does not have to cold
start. It is **not** a gate runner — for the CI checks (format, build, tests, coverage, types) use
`/gates`.

## The trap: two ports, and the SPA picks one at build time

`web/src/lib/env.ts` defaults `API_BASE_URL` to **`http://localhost:5080`** when
`VITE_API_BASE_URL` is unset. So starting the Vite dev server on its own gives you a storefront
whose static pages render perfectly and whose every API call goes nowhere. The hero page looks
fine; the catalog is empty. Check an API-backed page, not the landing page, before believing the
app is up.

## Recipe A — full stack, closest to production

```bash
cp .env.example .env     # first time only
docker compose up -d --build
```

| service | URL |
|---|---|
| SPA | http://localhost:3000 |
| API | http://localhost:8080 |
| Mailpit (sent mail) | see `docker-compose.yml` |

Use this when the change touches the API, checkout, or anything that writes to the database.

## Recipe B — fast frontend loop

Two processes, and you need both:

```bash
docker compose up -d db                                  # Postgres on 5432
dotnet run --project src/WidgetWorks.WebApi              # API on 5080 (Development profile)
```

then `preview_start` with the `web` config from `.claude/launch.json` — Vite on **5173**, which is
the port the SPA's default API base already expects.

`dotnet run` is pinned to Development and port 5080 by `Properties/launchSettings.json`. Without
that profile it would start in Production, skip user-secrets, and bind 5000 instead.

## Signing in

Three seeded accounts, all protected (their passwords and roles cannot be changed, and they cannot
be deleted). Passwords are the documented throwaway defaults in
`docs/handbook/03-setup-and-run.md`:

| role | email |
|---|---|
| Customer | `demo@widgetworks.demo` |
| Manager | `manager@widgetworks.demo` |
| Administrator | `admin@widgetworks.demo` |

Do **not** delete the existing demo orders — they are what make the order list, admin screens and
tracking pages show anything.

## Flows worth driving

- **Checkout** — catalog → add to cart → checkout. Exercises stock reservation, server-side tax and
  shipping, the mock payment gateway, and order creation. No card details are ever collected.
- **Order lookup as a guest** — `/track` with an order number plus the matching email. Both are
  required by design; the failure message is identical whether the order is missing or the email
  does not match, so it cannot be used to probe.
- **Admin order search** — needs a Manager or Administrator sign-in; minimum search term is 3
  characters.
- **Account area** — the header menu keeps its position signed in and out. Signed in with no name
  set it reads "Hello, there"; with one, the name.

## Checking without a browser

The API answers directly, which is often faster than driving the SPA:

```bash
curl -s localhost:8080/health
curl -s "localhost:8080/catalog/widgets?page=1&pageSize=3"
curl -s -X POST localhost:8080/auth/login -H 'Content-Type: application/json' \
  -d '{"email":"demo@widgetworks.demo","password":"<from the handbook>"}'
```

Scalar's interactive API reference is at `/scalar/v1` in Development.

## Gotchas observed

- **Docker stopping mid-session** fails ~260 integration and API tests in under a second. That is a
  connection error, not a regression — check `docker ps` before believing it.
- **`preview_start` resolves `.claude/launch.json` only against this repo**, never an additional
  working directory.
