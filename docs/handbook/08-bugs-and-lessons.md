[← Handbook index](README.md) · [Project README](../../README.md)

# 8. Bugs & lessons learned

Real issues hit while building this, how each was found, fixed, and prevented. The ones that are known
and not fixed yet are in [chapter 11](11-known-gaps.md).

Two phases shaped the list. Early on the build environment could not install the .NET SDK,
so **code was authored without a local compiler and CI acted as the compiler** — which makes
the discipline below load-bearing rather than optional. Later, with a local toolchain and a
real deployment, the failures shifted: shells mangling arguments, a platform restarting a
crashing container, an identity provider presenting a subject nobody documented. A third pass
went after test coverage, and turned up a different class again: global state that only
misbehaves outside the DI container, and two gates that reported success while doing nothing.
Entries 1–11 are from the first phase, 12–32 from the second, and 33–39 from the third.
A fourth pass — a security and operability review of the whole application — produced
40–45, and those have a common shape worth noticing: most are places where a value was
read, reasoned about, and written back, while something else changed it in between.
Entry 46 came later still, from re-reading code that had already shipped: a defect held
in place by a passing test that stated the misconception out loud. Entry 47 is not code
at all — a configuration file silently rejected for three weeks, during which every fix
written into it did nothing. Entry 48 came from comparing a running storefront against the
code that seeded it. Entry 51 is entry 47's sibling — the same configuration file,
failing a second way, and again found by its output rather than by being read.
Entry 52 completes that set: a gate that reported success while reading none of
the code it was pointed at. Entries 53 and 54 are one outage: the API was
down from 2026-11-23 to 2026-12-23 (UTC), behind a deploy that had gone green. Entry 55 did not
cause it, but turned up while fixing it, and blocked the fix from being deployed. Entry 56 turned
up the same way. Entries 57 to 70 come from a security review of the whole application on
2026-12-22, and were fixed together. The review tested on local copies, never on the live
site. These entries name the kind of flaw and what it could lead to, and leave out how to
reproduce it. Entry 71 turned up while those were being fixed, and entries 72 and 73 when the
fixes were reviewed. Entry 75 is a follow-up to the same review. Entries 88 to 93 come from going through
checkout, payments, carts and stock on 2026-12-30 and asking of each write what happens if it is lost,
repeated or late. Entry 94 turned up when those fixes were merged: a test failed on main, as it had
once in November, and the page was wrong, not the test.

## Bugs

Each entry below is one defect: what went wrong, how it surfaced, why it happened, what
fixed it, and what it taught. These were a six-column table until the prose outgrew it —
the rightmost column, the lesson, was falling off the edge of the page, which is exactly
the column worth reading.

### 1 · `dotnet restore` failed: NU1903

**Found by** CI (restore step)

**Cause** Transitive `Microsoft.OpenApi 2.0.0` had advisory GHSA-v5pm-xwqc-g5wc

**Fix** Pin `Microsoft.OpenApi 2.7.5` in WebApi.csproj

**Lesson** Warnings-as-errors + Dependabot + dependency-review surface vulnerable transitives early

### 2 · Build failed after adding `kid` rotation

**Found by** CI (build step)

**Cause** Changed `JwtTokenService` constructor but a unit test still called the old 2-arg ctor

**Fix** Update the test to build the new `JwtKeyRing`

**Lesson** When you change a ctor/signature, update all call sites; CI compiles tests too, so it caught it

### 3 · A pricing test failed

**Found by** CI (test step)

**Cause** Test asserted the wrong shipping amount — a single line of qty 2 means `itemCount = 2`, so the per-item surcharge applied

**Fix** Recompute the expected value from the same rules the code uses

**Lesson** Derive expected values from the specification, not intuition

### 4 · gitleaks flagged a **test** JWT key

**Found by** local gitleaks run

**Cause** A throwaway signing key in a unit test looked like a secret

**Fix** Allowlist a `test-signing-key…` pattern and reuse that prefix in test keys

**Lesson** Give test secrets an obviously-fake, allow-listed shape

### 5 · Web CI failed in ~2s

**Found by** CI check-run status

**Cause** Repo policy requires actions **pinned to a full commit SHA**; `actions/setup-node@v4` (a tag) was rejected

**Fix** Drop `setup-node`; use the runner’s preinstalled Node with only the SHA-pinned checkout

**Lesson** Pin every action to a SHA; prefer preinstalled tooling

### 6 · Google / Stripe config “not binding”

**Found by** reading the compose/env wiring

**Cause** `.env.example` used keys (`Authentication__Google__ClientId`, `Stripe__*`) that didn’t match the sections the code binds (`Google:*`, `Payments:Stripe:*`)

**Fix** Realign `.env.example` to the real keys

**Lesson** Keep example config in lockstep with the binding code; the smoke test would also reveal a mis-wired provider

### 7 · `git push` rejected (non-fast-forward)

**Found by** pushing a branch

**Cause** `main` moved (a parallel edit to `ci.yml`) while the branch rewrote the same file

**Fix** `git merge -X ours origin/main` to keep the branch’s CI, then push

**Lesson** Rebase/merge before pushing; keep unrelated changes in separate PRs

### 8 · “localhost:3000 refused to connect”

**Found by** opening the browser

**Cause** The stack wasn’t running yet (build unfinished / not started)

**Fix** Wait for `docker compose ps` to show all services up before opening

**Lesson** Poll `/health` (the smoke pipeline does exactly this)

### 9 · Couldn’t create an “empty” initial commit remotely

**Found by** pushing via API

**Cause** The sandbox git proxy blocked pushes; an empty tree is invalid

**Fix** Create the repo’s first commit locally

**Lesson** Know your tooling’s limits; script the repeatable path

### 10 · Always-on gitleaks failed on a green repo

**Found by** CI (Secret scan)

**Cause** Splitting gitleaks into a full-history scan surfaced test JWT keys after an edit dropped the `test-signing-key` allowlist

**Fix** Restore the dropped allowlist + email rules in `.gitleaks.toml`

**Lesson** Reproduce the exact scan locally before changing scanner scope; a whole-history scan is stricter than a PR-diff one

### 11 · `dotnet run` ignored user-secrets (empty signing key)

**Found by** running the API on the host

**Cause** No `launchSettings.json`, so `dotnet run` started in **Production**, where user-secrets aren’t loaded; it also bound `:5000` not `:5080`

**Fix** Add `Properties/launchSettings.json` pinning Development + `http://localhost:5080`

**Lesson** Commit a run profile so `dotnet run` is deterministic; env vars always load, user-secrets only in Development

### 12 · Random sign-outs while browsing

**Found by** reported, then reproduced with a control test (5 concurrent calls → 3× 401)

**Cause** Every 401 started its **own** refresh. Refresh tokens rotate, so the first call consumed the token and the rest replayed a dead one and were signed out

**Fix** **Single-flight** the refresh in `api/client.ts`: concurrent callers await one shared in-flight promise

**Lesson** A vitest regression test fires N concurrent 401s and asserts exactly one refresh call

### 13 · Receipt emails showed raw markup / mojibake

**Found by** Mailpit

**Cause** `SmtpEmailSender` set the HTML as both `Body` and an alternate view, and left encoding at the default

**Fix** Plain text `Body`, HTML as a **single** `AlternateView`, UTF-8 throughout

**Lesson** Read the message in a real mail client (Mailpit), not just "no exception thrown"

### 14 · No email at all under Docker

**Found by** nothing arriving in Mailpit

**Cause** `docker-compose.yml` never passed the SMTP (and payment) keys into the `api` container, so the app fell back to the no-op sender

**Fix** Pass the credential keys through in compose

**Lesson** Compose env is config too — it drifts from `.env.example` unless checked

### 15 · A widget named `Widget & Co <Pro>` broke the email layout

**Found by** reviewing the templates

**Cause** Values were interpolated into HTML unescaped, and money used the current culture

**Fix** `WebUtility.HtmlEncode` every interpolation; `CultureInfo.InvariantCulture` for money

**Lesson** Treat an email template as untrusted output, exactly like a web page

### 16 · Container restart-looped on a free tier — burning quota

**Found by** Azure App Service logs

**Cause** DbUp **threw** at startup when the database was unreachable, so the host killed and restarted the process forever

**Fix** `MigrationRunner.TryRun` retries with backoff and returns an outcome; the app boots anyway and `/health` reports **503**

**Lesson** Never let a transient dependency crash startup where the platform bills restarts

### 17 · Deep links 404'd and Google sign-in was blocked on Static Web Apps

**Found by** opening `/store` directly on the deployed SPA

**Cause** No SPA fallback, and no CSP allowance for `accounts.google.com`

**Fix** `staticwebapp.config.json` with `navigationFallback` + a CSP that allows the Google endpoints and the API origin

**Lesson** Verify a deep link and a third-party script on the **hosted** build, not just the dev server

### 18 · That config file did nothing

**Found by** `sed` in the deploy script found no file

**Cause** It sat in `web/`; Vite only copies static files from `web/public/`

**Fix** Move it to `web/public/`

**Lesson** Know which files your bundler actually emits

### 19 · Staff could not find any order

**Found by** using the admin screen

**Cause** The page only looked an order up **by GUID**, and nobody has a GUID to hand

**Fix** Add `GET /admin/orders` and make the list the entry point

**Lesson** A screen that needs an id you can't obtain is unusable, however correct its API

### 20 · That new list showed `Items: 0` for every order

**Found by** opening the screen

**Cause** I "optimized" `GetRecentAsync` to skip loading item rows — but `OrderSummary` derives `itemCount` from them

**Fix** Load the item rows

**Lesson** Don't drop data a projection depends on; check the projection before trimming the query

### 21 · Google sign-in rendered an empty slot

**Found by** the login page

**Cause** `GoogleButton` returns `null` without a client id, and the id wasn't set for the deployed build

**Fix** Supply `VITE_GOOGLE_CLIENT_ID` at build time; CSP as in #17

**Lesson** A silently-null component looks identical to a broken one — prefer a visible fallback

### 22 · The selected payment method looked unselected

**Found by** user screenshot, forced dark mode

**Cause** `.optioncard:hover` and `.optioncard.on` both drew a blue border, so hovering the selected card erased the distinction

**Fix** Neutral hover; an opaque inset ring for selected

**Lesson** Test selection state under hover **and** forced dark mode

### 23 · Frontend tests failed to compile

**Found by** `npm test`

**Cause** Tests used `.at(-1)`, an ES2022 API, against the project's ES2020 target

**Fix** A small `last()` helper

**Lesson** Match test code to the project's target; don't move the target for a convenience API

### 24 · Stylesheet silently dropped a theme override

**Found by** reviewing the built CSS

**Cause** Bare custom properties were written directly inside `@media` blocks instead of a selector

**Fix** Wrap them in `:root{}`

**Lesson** Custom properties need a selector — a media block isn't one

### 25 · `az webapp config appsettings set` failed: `Jwt__SigningKey was unexpected at this time`

**Found by** provisioning

**Cause** The Windows `az` batch shim mis-parses the parentheses in `@Microsoft.KeyVault(...)`

**Fix** Write the settings to a temp JSON file and pass `--settings @file`

**Lesson** Never pass shell-significant characters as inline CLI args on Windows

### 26 · Re-running provisioning failed on an existing vault

**Found by** second run of `Provision.ps1`

**Cause** `az keyvault create` isn't idempotent

**Fix** Guard vault, plan and web app with a `show` check first

**Lesson** "Idempotent" has to be proven by running it twice

### 27 · `RandomNumberGenerator::Fill()` not found

**Found by** generating the signing key

**Cause** Windows PowerShell 5.1 is .NET **Framework**; `Fill` is .NET Core+

**Fix** `RandomNumberGenerator.Create().GetBytes()`

**Lesson** Target the PowerShell edition the user actually has, not the one you assume

### 28 · An `az` helper swallowed `-o json`

**Found by** provisioning output was wrong

**Cause** A helper parameter named `$Args` collided with PowerShell's automatic `$Args`, so `-o` bound to `-OutVariable`

**Fix** Drop the param block

**Lesson** `$Args`, `$Input`, `$Error` are reserved — never name a parameter after one

### 29 · `az role assignment create` built a scope of `C:/Program Files/Git/subscriptions/…`

**Found by** assigning Key Vault RBAC

**Cause** Git Bash (MSYS) rewrites leading-`/` arguments into Windows paths

**Fix** `MSYS_NO_PATHCONV=1`, or run it from PowerShell

**Lesson** Shell-specific argument mangling looks exactly like a broken tool — check the shell first

### 30 · Azure OIDC login failed with a valid federated credential

**Found by** deploy workflow

**Cause** GitHub presented an **immutable** subject (`repo:owner@id/repo@id:environment:production`), not the documented `repo:owner/repo:environment:name` form

**Fix** Add federated credentials matching the subject actually presented

**Lesson** Read the subject from the failing token/log rather than from the docs

### 31 · A pinned action didn't exist

**Found by** deploy workflow, immediately

**Cause** I pinned `Azure/static-web-apps-deploy` to a SHA I had invented

**Fix** Verify every pin against the GitHub API

**Lesson** A SHA pin is only safe if the SHA is real — resolve it, don't recall it

### 32 · Branch protection could never be satisfied

**Found by** enabling required checks

**Cause** The rule required a check named `ci.yml`, which no job publishes — and requiring **path-filtered** workflows deadlocks docs-only PRs (they never run, so they never report)

**Fix** Require only `Secret scan (gitleaks)`, the one check that runs unconditionally. That left every other check optional, which entry 55 paid for; its fix makes the build checks report on every PR, so they can be required

**Lesson** A required check must be one that runs on **every** PR

### 33 · A repository read returned `null` for `tracking_number` and `order_number` while `status` and `email` were fine

**Found by** writing the first integration test

**Cause** Dapper's snake_case→PascalCase mapping is **global process state**, set inline inside `AddInfrastructure`. Anything constructing a repository outside the DI container never turned it on, so only single-word columns mapped

**Fix** `DapperConfiguration.Apply()` — explicit, idempotent, called by both the container and the test fixture

**Lesson** Global mutable configuration is a hidden dependency; give it a name and call it, don't bury it in a registration method

### 34 · Coverage collapsed to 39% the moment a runsettings file was added, and `OrderRepository` reported 2 tracked lines

**Found by** the number moved the wrong way after a change that should not have moved it

**Cause** `CompilerGeneratedAttribute` was in `ExcludeByAttribute`. Every `async` method compiles to a state machine carrying that attribute, so the exclusion silently removed almost the whole codebase from measurement

**Fix** Drop it; keep only `GeneratedCode`, `Obsolete` and `ExcludeFromCodeCoverage`, with a comment saying why

**Lesson** Treat a coverage jump as suspicious in **both** directions — a number that improves for an unexplained reason is telling you the measurement broke

### 35 · The coverage gate passed at a 99% floor on a 95% codebase

**Found by** testing the gate's failure path, not its success path

**Cause** `command -v python3` resolves on Windows to an **App Execution Alias** that prints an advert for the Store and exits 0, so the script's body never ran and the gate always "passed"

**Fix** Execute each candidate interpreter before accepting it

**Lesson** A gate that has never been seen to fail is not known to work; test the red path first

### 36 · `dotnet restore` failed the moment a test dependency was added

**Found by** CI-equivalent restore locally

**Cause** Testcontainers pulls `SSH.NET 2024.2.0`, which carries a known high-severity advisory, and the repo builds with NuGet audit as an error

**Fix** Use the PostgreSQL that compose and CI already provide, via a connection-string env var

**Lesson** The audit gate works; when it fires on a *convenience* dependency, take the plainer route rather than weakening the gate

### 37 · A challenge-token test failed against a correct implementation

**Found by** writing tests around `ValidateChallengeTokenAsync`

**Cause** Issuance uses the injected `TimeProvider` but `TokenValidationParameters` has no such hook, so lifetime is validated against the **system** clock. A token minted at a fixed past date is born expired

**Fix** Anchor those tests on real time and move the *issuing* clock to express age

**Lesson** "Inject time everywhere" holds only as far as the libraries let it; find the seams that don't take your clock

### 38 · An integration test asserted a uniqueness rule the schema does not have

**Found by** the test failed

**Cause** `ix_widgets_live_name` is a plain index for ordering the live set, not a unique one. Only SKU is unique (case-folded via `upper(sku)`)

**Fix** Assert the rule that exists, and add a test documenting that names are deliberately **not** unique

**Lesson** Read the migration, not your memory of it — a test that asserts an imagined constraint fails honestly, but the same assumption in code would not

### 39 · New frontend tests passed but `tsc` failed the build

**Found by** running `npm run build`, not just `npm test`

**Cause** `.at(-1)` again — the **same ES2022-against-ES2020 trap as row 23** — plus a `let x = null` only assigned inside a Promise executor, which TypeScript narrows to `never`

**Fix** Index arithmetic, and `let release!: () => void`

**Lesson** Vitest transpiles without type-checking, so a green test run says nothing about the build. Run the gate CI runs

### 40 · An admin renaming a widget could silently revert a live reservation

**Found by** reading the write path after the inventory work

**Cause** One `UpdateAsync` wrote **every** column from the caller's in-memory object, and three handlers used load-change-save. A reservation taken between the read and the save was overwritten — an oversell caused by an edit, with no attacker and no error

**Fix** Split the write path by intent — details, stock, archive — and move the stock arithmetic and its guards into the `UPDATE` itself

**Lesson** A repository method that writes every column turns every caller into a potential lost update. Write what you mean, not the whole row

### 41 · Two deliveries of one payment webhook released the same stock twice

**Found by** tracing the settlement path

**Cause** The handler guarded with read-check-write, which two concurrent deliveries both pass. The second compensation decremented `quantity_reserved` again and ate stock held by a *different* order

**Fix** Compare-and-set: each payment write names the statuses it may apply from and returns whether it won; only the winner compensates

**Lesson** Application-level status checks are courtesy. If two callers can race, the row has to be the arbiter

### 42 · Order numbers collided at a few thousand orders a day

**Found by** arithmetic, not a failure

**Cause** The suffix was 6 hex characters of the order's Guid — 24 bits, scoped to one day. `order_number` is uniquely indexed, so a collision was never a leak, but it rolled the placement back: a hard checkout failure

**Fix** Widen to 10 characters (40 bits) and pin the width with a test

**Lesson** Collisions arrive by the birthday bound, not when the space runs out. 16.7 million values is a coin flip at 5,000 a day

### 43 · The API test suite passed individually and failed together

**Found by** adding rate limiting

**Cause** The test server sends no remote address, so every request shared one throttling partition and the suite exhausted a realistic budget between its own tests

**Fix** Raise the budgets in the fixture explicitly, and prove rejection separately with a host configured down to two

**Lesson** The suite reproduced the exact production failure mode — all callers in one partition — which is the trap behind any reverse proxy

### 44 · The health endpoint could never report unhealthy

**Found by** asking an operations question, not a security one

**Cause** `/health` closed over a variable captured at **startup**, so once the process was up it answered `ok` forever — database gone, still `ok`. The keep-warm ping held it in rotation on an answer that could not change

**Fix** Add `/health/ready` that queries the database; leave `/health` shallow

**Lesson** The obvious fix — query the database in `/health` — would have cost ~180 CU-hrs against a 100 CU-hr budget. The shallow probe was deliberate and said so in a comment

### 45 · CodeQL found log injection in the code written to fix a logging gap

**Found by** the scanner blocked the merge

**Cause** The new exception handler logged `Request.Path.Value` raw. That is the **decoded** path, so `%0A` in a URL arrives as a real newline and the caller writes their own log entry (CWE-117)

**Fix** `LogSafe.Text` strips control characters from the path and method, keeping printable oddities

**Lesson** The correlation id on the line beside it *was* sanitised, with a comment citing this exact weakness. Knowing a rule is not the same as applying it everywhere it holds

### 46 · Rate limiting read the one part of the header the attacker controls

**Found by** review of the shipped code, after the throttling work was already merged and deployed

**Cause** `ClientAddress` took the **leftmost** entry of `X-Forwarded-For` as the client. A proxy *appends* to that header, it does not replace it, so a caller sending `X-Forwarded-For: 9.9.9.9` arrives as `9.9.9.9, <real client>` and position zero is whatever they typed. Varying it per request mints a fresh partition every time, which is throttling defeated — with `TrustForwardedFor` correctly set to `true`. A unit test asserted the wrong semantics in so many words (`The_leftmost_entry_in_a_forwarded_chain_is_the_client`), so the defect was pinned by a passing test that described the code accurately

**Fix** Count from the trusted end instead: with `TrustedProxyHops` proxies in front, the client is at `count - hops`, and everything to its left is caller-supplied and ignored. A chain shorter than the hop count falls back to the connection address rather than trusting an entry nearer the caller. Entries are normalised through `IPAddress`/`IPEndPoint`, which drops the `:port` App Service appends — keeping it would have partitioned per connection instead of per caller and reopened the same hole. `ProxyConfigurationCheck` gained a third warning for a hop count higher than the traffic

**Lesson** `TrustForwardedFor` was the setting everyone argued about, and getting it right bought less than it looked like. The trust boundary is not *whether* to read the header — it is *which byte range of it* a proxy actually wrote. A test can hold a misconception in place as firmly as it holds a behaviour, and this one read as a specification while documenting the bug

**Not the end of it** How the app is hosted matters here too: see entry 65

### 47 · A config file was rejected for three weeks and said nothing

**Found by** the same unmergeable pair of pull requests arriving four Mondays running. The tell was in Dependabot's own titles, which kept naming a group — `dotnet-minor-patch` — that this file had stopped declaring three weeks earlier

**Cause** `versioning-strategy`, `commit-message.prefix-development`, and a group `dependency-type` were added to the **NuGet** block on 2026-08-07. All three are documented for ecosystems that distinguish production from development dependencies — `bundler`, `composer`, `mix`, `maven`, `npm`, `pip` — and NuGet does not. One invalid key rejects the **whole file**, not the block containing it, and rejection is not a stop: Dependabot falls back to the last version that parsed and keeps running from it, reporting nothing. Every edit after that date was inert, including the `codeql-action` grouping added on 08-24 for the express purpose of stopping `init` and `analyze` arriving as two pull requests that each fail with `Loaded a configuration file for version X, but running version Y`. That fix was correct, and carried a comment naming the exact failure it prevented, and never ran once

**Fix** Dropped the three keys from the NuGet block — npm keeps them, npm has the split. Then `scripts/check-dependabot-config.py` and a weekly workflow that compares the group names this file declares against the ones Dependabot actually emits, failing when they disagree. Replayed against this incident it fires on the first Monday rather than the fourth

**Lesson** GitHub *does* fail the `.github/dependabot.yml` check on a pull request that introduces an invalid file, so the way in is guarded. What nothing watched was the state afterwards: that check only runs on pull requests touching the file, so once a bad config reaches `main` it is never re-examined. A file consumed by someone else's service has no compiler and no test — the only evidence it is live is the behaviour it is supposed to produce. The symptom was repaired by hand four times, and each time this file was re-read and pronounced fine, because reading it was never evidence


### 48 · A third of the catalog kept names the code had renamed twice

**Found by** reading the deployed storefront next to the seed that is supposed to fill it. The grid showed `Deluxe Widget Block` where `DbSeeder` says `Deluxe Widget Block Fuchsia`, the Fuchsia variants were missing from an otherwise alphabetical run, and `Widget Pro Kit` appeared twice. The product count was right — 75, exactly what the seed defines — which is why nothing had looked wrong

**Cause** `SeedWidgetsAsync` inserts a demo widget only when its SKU is absent and never updates one. That rule is correct on its own terms: a restart must not overwrite a name or price an administrator edited. What it also means is that changing the content of a SKU already in `DemoWidgets` never reaches a database that has it, and two rounds of renaming had been stranded that way. WW-006..WW-025 were one round behind, still missing the finish that now distinguishes three variants of each shape. WW-001..WW-005 were worse: they still held the five original products from the very first seed, and those five SKUs had since been reassigned to entirely different products, so name, description **and** price all described the wrong item — WW-003 offered a $12.99 Standard Widget Valve at $49.99, and WW-005 carried the name `Widget Pro Kit` already held by WW-021

**Fix** `0012_RealignDemoCatalog.sql` corrects the 25 rows by SKU, once, and only the fields the seeder owns — quantities are left alone, because stock moves with orders and forcing it back to a seed figure could put `quantity_on_hand` below `quantity_reserved` and fail `ck_widgets_reserved_range`. `SeedWidgetsAsync` now documents the rule it implies: adding a SKU is enough, changing an existing one also needs a migration (no longer so: since entry 66 every start puts the seeded names, descriptions and prices back). Two integration tests execute the shipped embedded script rather than a copy, one proving a stale row is corrected and one proving stock survives and a second run is a no-op

**Lesson** An insert-if-missing seed is a one-way door. After its first run the code stops being the source of truth for anything already inserted, and every later edit to that data is a statement about new databases only. The row count is what hides it: nothing is missing, nothing is duplicated, the totals reconcile against the seed perfectly — and totals are what gets checked. Content is not counted. The evidence that a seed is live is the *content* of the rows it claims to own, and the only way to see it was to read the running site against the code


### 49 · The job that arms auto-merge became the red check that blocked it

**Found by** Dependabot's undici bump (#133) sitting unmergeable with every substantive check green — ten successes and one failure, and the failure was `auto-merge`, the job whose only purpose is to let the pull request merge itself

**Cause** The workflow runs on `pull_request: opened` and immediately calls `gh pr merge --auto`. GitHub rejects the underlying `enablePullRequestAutoMerge` mutation while the pull request is in `UNSTABLE` status — which, seconds after `opened` with ten checks still settling, is the status it is almost guaranteed to have. The job exited 1 on that rejection, and the red check *itself* then held the pull request in the state the mutation refuses. A retry could never succeed from inside the deadlock, because the thing being retried was the thing keeping the condition false

**Fix** The arming step now retries five times with backoff, treats "already enabled" as success, and **never fails the job** — a genuine failure surfaces as a workflow warning instead of a failed check. Arming auto-merge is not a gate: branch protection still decides what merges, so a red status here can only ever subtract (by blocking a PR it has no opinion on), never protect. Applied to all nine copies of the workflow across the account's repositories, since every one carried the same race

**Lesson** A helper job's failure mode must be weighed against what its red X *does*, not what it reports. This job failing communicated nothing anyone could act on — the enable call can simply be made again — but its X fed back into the very status that caused the failure, turning a timing hiccup into a permanent block. Jobs whose only effect is a convenience should be written so they cannot fail the pull request, because their failure is never information and sometimes a deadlock

### 50 · Everyone was greeted as "there", and the column that would have fixed it was being silently discarded

**Found by** looking at the header while signed in as the demo customer: "Hello, there" where a name should be

**Cause** Three separate gaps stacked, and the third hid the first two. Registration never asked for a name. Google sign-in received one — `GoogleIdentity` carries the profile name, the handler validated it, then built the `User` without it. And underneath both, `UserRepository.AddAsync` listed every column *except* `display_name`, while the select list and the update both included it. Dapper does not complain about a property with no matching parameter: the insert succeeded, returned the expected row count, and stored null. So `display_name` was only ever non-null if something later called `UpdateAsync` — which only the profile form does. Setting a name at creation was a no-op that looked exactly like success

**Fix** The name is captured from the Google profile on sign-up, and filled in on link only when the account has none, so connecting Google cannot overwrite a name someone chose. Registration takes an optional name. The seeder gives the three demo accounts theirs, with a backfill for databases where those rows already exist — a single `unnest` update rather than three statements, because this runs at startup against a database that suspends when idle. `AddAsync` lists the column. One `DisplayNamePolicy` now holds the trim/blank/length rule that three paths needed, with a deliberate split: a typed name that is too long is refused, a provider-supplied one is truncated, because nobody signing in with Google has a form in front of them to correct it on

**Guarded by** `ColumnCoverageTests`, which is the part worth copying. It does not list columns. It reflects over the entity's writable properties, fills each with a value chosen to differ from the column's default, round-trips through the real repository and compares them all — so adding a property and a column tomorrow fails the build until the SQL carries it, with no list for anyone to forget. The only list is the short, commented set of properties a create deliberately does not write (`ArchivedAt`, `TrackingNumber`, and the three an order acquires later). Both failure modes were confirmed against it by reintroducing them: dropping `display_name` from the insert and `quantity_reserved` from a read list each turn it red

**Lesson** This is the second time a Dapper insert has quietly dropped a column — `is_protected` went the same way. The first fix was a hand-written round-trip test for widgets alone, which is why there was a second time: its assertions were a fourth copy of the same column list, so it could only ever catch the column someone had already thought of, and it carried a name promising otherwise. A guard that enumerates has to enumerate *from the code*, not from the author's memory. The shape of the bug is worth naming: a missing *column* in a `select` throws, and a missing *parameter* in an insert does nothing at all, so the two failure modes are nothing alike despite looking symmetrical in the source. Any repository holding separate column lists for read, insert and update has three chances to disagree with itself and only reports one of them. The test that catches it has to round-trip through the real database — every in-memory assertion passed throughout, because the gap was in the SQL and the fake had no SQL to be wrong


### 51 · Dependabot was pointed at a directory that no longer existed, and still looked alive

**Found by** a sweep of failing workflow runs across every repository, not by anything in this one. The weekly `Dependabot Updates` run for `npm_and_yarn in /src/WidgetWorks.Web` had been failing since the SPA moved, and nothing watches a run that only Dependabot schedules

**Cause** `.github/dependabot.yml` declared the npm block against `/src/WidgetWorks.Web`. The SPA is in `/web`. A directory that is not there is not a validation error — the file parses, GitHub's `.github/dependabot.yml` check passes, and the failure only happens later, inside the weekly run for that one block. So no version update was ever proposed for the SPA and both groups under it, `npm-production` and `npm-development`, had never once run. What made it survive scrutiny is that npm pull requests *kept arriving*: a security update is resolved from the dependency graph rather than from the configured directory, so `undici` and `@vitest/mocker` came through on a path that does not exist. The block looked two-thirds working

**Fix** One line — `/src/WidgetWorks.Web` becomes `/web`

**Guarded by** `scripts/check-dependabot-config.py`, extended to assert that every configured directory exists in the checkout. It reads `directory` and `directories`, and treats a glob matching nothing as dead, because a pattern that resolves to no manifest is exactly as inert as a literal path that is gone. The addition is deliberately the opposite shape to the check already in that file: the group comparison needs Dependabot's output and honestly reports `INCONCLUSIVE` when there is none, while this one reads the repository and is conclusive on the first run. It also fails independently, so a missing directory is still reported in a week when the group check has nothing to say. Both failure modes were confirmed by reintroducing them — the real path and an `/apps/*` glob each turn it red and name the offending entry

**Lesson** Entry 47 was this file failing loudly-but-invisibly: rejected outright, falling back to an older version, reporting nothing. This is the same file failing *partially*, which is worse, because partial output reads as proof of life. The lesson there was that the only evidence a config is live is the behaviour it produces; the correction this entry adds is that the behaviour has to be attributed before it counts as evidence. Security updates and version updates arrive looking identical and are resolved by different mechanisms, so one of them kept answering for a block that was dead. A check that asks "is this configuration doing anything?" gets a yes here. The question that finds it is "is every part of this configuration pointed at something that exists?" — and that one needs no output at all, which is why it should have been the cheaper check written first


### 52 · The import-rules gate reported success while reading nothing

**Found by** checking whether the pending TypeScript 7 bump was safe to merge. Every check on it was green, including the dependency-cruiser step added the same night. The step's own output was `no dependency violations found (0 modules, 0 dependencies cruised)` — a tick, an exit code of zero, and a module count of nothing

**Cause** dependency-cruiser supports `typescript <7`. Handed a TypeScript 7 project it parses nothing, so it finds no modules, so it finds no violations, so it exits 0. Every observable signal a gate is normally judged by — green check, zero exit, "no violations" — is produced by a tool that read none of the code. The three rules underneath were correct and would have kept working; they were simply never asked about anything. This is worse than having no gate, because the absent gate does not claim the code was examined

**Fix** `parser: 'swc'` in `web/.dependency-cruiser.cjs`, with `@swc/core` as a devDependency. swc reads the sources across the TypeScript major, and the graph comes back to its real size: 79 modules, 302 dependencies, the same three rules, no violations

**Guarded by** the step asserting the module count, not just the exit status: it pipes the output through `tee` and then requires `\([1-9][0-9]* modules`. A parser that stops working now fails the build instead of congratulating itself. The proof is the same pull request measured twice — 0 modules before the guard, 79 after, with nothing else changed. Both directions of the assertion were canary-checked against a real and a fabricated output line

**Lesson** This repository already knows that a passing check can mean nothing — entry 47 was a config silently not applied, entry 51 a Dependabot block scanning a path that did not exist. The pattern underneath all three is that **a tool reports on the work it did, not on the work it was supposed to do**, and the two are indistinguishable from the outside unless something asserts the size of the work. A test suite has this built in: zero tests collected is loud, because the count is part of the output everyone reads. Static analysers mostly do not, and a linter, a type checker or a graph tool that silently narrows its input to nothing will keep reporting clean forever. The cheap general defence is to assert the denominator — files scanned, modules cruised, rules evaluated — and it is worth adding at the moment the gate is written, because the day it quietly stops reading the code is the day nobody is looking at its output

### 53 · The app moved to .NET 11 and Azure stayed on .NET 10

**Found by** checking the live API a month later. Azure's log shows the site going down at 20:56 UTC on 2026-11-23, three minutes after Dependabot PR #61 merged. UptimeRobot recorded 503s from 20:58 (reported, not verified for this entry). The cause came from comparing the web app's `linuxFxVersion` with `Directory.Build.props`

**Cause** The publish is framework-dependent, so the web app has to supply the .NET runtime. PR #61 moved the app to `net11.0`; the web app was still set to `DOTNETCORE|10.0`, and nothing connects the two. CI could not see it, because CI and the Docker images had moved to .NET 11 as well. Two things then made it worse. On 2026-12-04 a deploy's health check got a 503 and stopped the app to save quota, but nothing ever started it again, so the next deploy got 403 on all 20 tries. And the 503 message blamed the database, which was fine

**Fix** Set the web app to `dotnet|11` and started it. The deploy now starts the app before checking it, and the 503 message names both possible causes: the app could not start, or it could not reach its database

**Guarded by** `scripts/check-runtime-match.sh`. The deploy compares the target framework with `linuxFxVersion` before replacing anything, and fails naming both versions if they differ, so the version already running stays up. It never changes Azure by itself. When the framework moves, change the web app's runtime and deploy straight after: see [chapter 10](10-deploy-azure-free.md#4-app-service-free-f1). Expect the API to be down in between, because the version already running needs the old runtime (that follows from how .NET picks a runtime; it was not measured)

**Lesson** A version that lives in two places will drift, and a dependency bot only knows about the one in the repository. If the second copy cannot be removed, compare the two at the moment it matters. And a safety stop needs a way back: a check that can stop the app must not leave every later deploy unable to start it

### 54 · The deploy went green on the old version's answer

**Found by** reading the times in the 2026-11-23 deploy log: it said healthy within a second of deploying, and Azure's log shows the site going down about 45 seconds later. It was seen again on 2026-12-23 (UTC), when the check passed one second before the new container started. That time the new version was fine

**Cause** Azure lets the old process answer until the new one is up. The check accepted any 200 from `/health`, and the old process gave it one. It was testing the version being replaced

**Fix** Each publish is stamped with `<commit>.<run id>.<attempt>`, and `/health` returns it as `build`. The deploy passes only when the build it just published answers. If that build says it is unhealthy, or nothing healthy answers in about six minutes, the app is stopped. If an earlier build is still healthy, the deploy fails and the site is left running

**Guarded by** `scripts/test-wait-for-build.sh`, which the deploy runs before it replaces anything. It covers the old build answering first, the old build answering for ever, and Azure's own 503 during the swap. Breaking the script on purpose in five ways made the tests fail each time. On its first real deploy, the old build answered 200 six times over about 30 seconds before the new one did; the old check would have passed on the first

**By hand too** `scripts/deploy-api-azure.sh` and `infra/Provision.ps1` had the same fault and now make the same two checks: the .NET version before deploying, and the build id after. They have been tested with stand-ins for Azure, not against it

**Lesson** "Is it healthy?" is the wrong question straight after a deploy. Ask "is the thing I just shipped healthy?", which needs the answer to say who is speaking

### 55 · A new advisory stopped every backend build, and pull requests merged anyway

**Found by** running `dotnet restore` locally while fixing entry 53. It failed with NU1903 on code nobody had changed, and CI on the Dependabot pull requests was failing the same way

**Cause** `Microsoft.IdentityModel.Tokens` 8.25.0 asks for `Microsoft.Bcl.Cryptography` 10.0.2. An advisory for that version, GHSA-jhxf-6qff-p2jg, was published on 2026-12-10, and warnings are errors here, so restore began to fail. That is the audit doing its job. It went unnoticed because PR #90 was auto-merged on 2026-12-21 before its .NET build and smoke test had finished, and both then failed. Auto-merge waits only for the checks marked as required, and those two were not

**Fix** Reference the patched `Microsoft.Bcl.Cryptography` 11.0.1 directly, because no newer `Microsoft.IdentityModel` asked for a patched version. The audit stays on. Remove the reference once `Microsoft.IdentityModel` asks for a patched version itself. For the merging, CI and the smoke test now report on every pull request, skipping their steps when only ignored files changed, so both can be marked as required, along with the web build and the dependency review

**Guarded by** NuGet's audit with warnings as errors, which is what caught it. For the merging, the guard is a setting on GitHub: [chapter 7](07-testing.md#ci-pipeline) names the five checks to mark as required on `main`, and the command that shows which are. `scripts/test-ci-needs-run.sh` checks that a pull request with code in it is never taken for a docs-only one

**Still true** GitHub starts no push workflows for a merge that Dependabot auto-merge makes. The update was tested on its pull request, but it is not deployed until the next push to `main`

**Lesson** Green yesterday does not mean green today: an advisory can break a build with no commit at all. And a failing check that is not required is only a comment

### 56 · The health check told anyone where the database was, and could have told them the password

**Found by** reading `/health` while fixing entry 54. The password part was found by trying an unreadable connection string against the old code

**Cause** When the startup migration failed, the anonymous `/health` put the exception's message in `detail`. A refused connection names the host and port. Worse, Npgsql quotes the text it cannot parse, so a connection setting pasted as `postgresql://user:password@host/db` came back whole, password included, on `/health` and in the log. `/health/ready` already returned only the exception's type, for this very reason

**Fix** `detail` is the exception's type. The first fix for the log caught one exception type and was not enough: a password typed into the host raised a different one, PostgreSQL's own errors quote the username and other settings back, and DbUp wrote the connection settings straight to the console. Now the string is checked before it is used, an unusable one gets a fixed message, any other connection error is shown only if it repeats no setting, and DbUp prints script progress only

**Guarded by** `DatabaseOutageApiTests`, `ConnectionSettingsPrivacyTests` and `NpgsqlConnectionFactoryTests`. They put a fake password in different places in the setting, then look for it in the answers, the log and the console

**Lesson** An exception message is written for the person who holds the configuration. Treat it as secret until shown otherwise, and give an anonymous caller only its type. Do not rely on finding a password under its own key: a mistake can put it anywhere. And test what reaches the console, not only what goes through the logger

### 57 · Overlapping requests could undo a change to an account

**Found by** the security review of 2026-12-22, testing on a local copy

**Cause** A lost update. The user repository had one `UpdateAsync` that wrote every column from the caller's copy, so a request could put back values that another one had just replaced. That could weaken a password change or the account lock. Entry 40 was this fault in widgets, and its fix was never carried over to users

**Fix** `IUserRepository` no longer has a whole-row save. Each write names its own columns. One SQL statement raises the count and sets the lock, and a password change applies only if the account's security stamp is the one that was read. A reset link works once, whatever else arrives with it. A sign-in still waiting for its two-factor code ends when the password is reset or the account is secured. Wrong authenticator and recovery codes now count towards the same lock, and an authenticator code works once. The final review, before release, found that the first version of this fix made the waiting sign-in's token look too much like an access token. The API now refuses any token made for another purpose

**Guarded by** `AccountTakeoverApiTests`, which forces the order of events instead of relying on timing, and `AccountConcurrencyTests` against real PostgreSQL. `ColumnCoverageTests` checks that each user write changes only its own columns

**Lesson** When a fault is fixed in one repository, look for the same shape in the others that day. And a test for a race has to force the order, or it passes by luck

### 58 · Linking Google trusted what was already on the account

**Found by** the same review, testing on a local copy

**Cause** Registration does not prove who owns an address. Google does. The first Google link kept the sign-in settings from before that proof, so somebody other than the owner could have kept access

**Fix** The first link removes the password, two-factor and its recovery codes, cancels any unused reset link, and ends every session. Once an account is linked, a different Google account with the same address is refused and changes nothing. The shared demo accounts cannot be linked. The cost falls on an honest owner who had set these up: they choose a password again through the reset link and turn two-factor on again

**Guarded by** `AccountTakeoverApiTests`, which also covers the honest owner coming back, and `GoogleLoginTests`

**Lesson** When ownership is proved for the first time, nothing set before that moment deserves trust

### 59 · Signing out ended the session only in the browser

**Found by** the same review, reading the web app: the sign-out endpoint existed and nothing called it. Testing the refresh endpoint on a local copy found the rest

**Cause** Signing out cleared only the browser's own copy, so the session itself lived on until it expired. On the server, replacing a refresh token took several separate steps instead of one, so a token meant for one use was not strictly held to it, and ending every session could miss one. A stolen token would have stayed useful for longer than it should

**Fix** Signing out tells the server, which ends the whole session, including any token that has already replaced the one sent. A token is spent and replaced in one transaction that locks the user's row, and ending all sessions takes the same lock. A spent token that comes back while its session is still live ends that session, and is recorded in the audit trail as `session.refresh_reuse`. Turning two-factor on or off ends the account's sessions as well. Browser tabs now take turns to refresh, because the server treats a second use as theft and would sign both out

**Guarded by** `client.test.ts` and `AuthContext.test.tsx` for the browser, and `AuthSessionTests`, `AccountTakeoverApiTests` and `AccountConcurrencyTests` for the server

**Lesson** An endpoint that works is not an endpoint that is used. Test a security feature from the button, not only from the API

### 60 · The size of an order was limited only on the page

**Found by** the same review, placing an order on a local copy without going through the page

**Cause** A missing limit on the server. The page offered a sensible quantity and the API did not enforce one, so an order could hold far more stock than any shopper needs, and leave none for others

**Fix** `CartLimits` allows 10 of each widget, 20 different widgets and 50 items in an order. Adding or raising a line past that is refused, merging a guest cart at sign-in trims it, and checkout checks the whole cart again, because that is where stock is reserved. A widget taken off sale after it went into a cart can no longer be bought either

**Guarded by** `CartLimitsTests` and `CheckoutInputApiTests`, including a cart that was already over the limit when the limit arrived

**Lesson** A limit that exists only on the page is a suggestion. The server has to hold it

### 61 · Bad input could hold up a background job

**Found by** the same review, testing the clean-up on a local copy

**Cause** Missing input limits, and a job that trusted what was stored. Checkout checked that fields were filled in, not that their contents were reasonable. The hourly stock clean-up read more of each order than it needed, and one order it could not handle stopped the whole pass, so stock could stay reserved

**Fix** Three layers. Checkout, registration, the profile, order lookup, tracking numbers and the catalogue refuse text that is too long or holds control characters, with a 400, and a checkout state must be one the tax table knows. The sweep and the order lists read only the columns they use. And an order that cannot be released is logged and skipped, so the ones after it still are. A payment webhook that is too large is refused before the rest is read

**Guarded by** `CheckoutInputApiTests` and `InputRulesTests` for the limits, `StaleReservationQueryTests` for data that is already stored, `ReservationSweeperTests` for a pass that partly fails, `WebhookAndHealthApiTests` for the webhook, and `RequestBodyLimitTests` for the server's own limit of 256 KB on any request, checked on a real port

**Lesson** Limit input at the door, and still assume the database holds something worse. A background job needs a way past the one item it cannot handle

### 62 · An interrupted checkout could leave an order unfinished

**Found by** the same review, testing interrupted checkouts on a local copy

**Cause** The request's cancellation token went to every step, so an interrupted request could leave an order unfinished with its stock still reserved. The sweep did not look for orders in that state, and staff had no way to see or clear them

**Fix** Once the order is about to be saved, checkout finishes whether or not the shopper is still there. The sweep now covers old Pending orders too, for the case where the server itself stops. If the payment provider keeps a record of charges, the order is checked with it before the stock is released, because the money may have been taken

**Guarded by** `CheckoutDisconnectApiTests`, which uses a real connection, and by `InterruptedCheckoutTests` and `ReservationSafetyTests`

**Lesson** A cancellation token says that the caller has gone, not that the work should stop. Past the point where money or stock moves, stop passing it on

### 63 · Two staff actions on one order could overlap

**Found by** the same review, on a local copy with a stand-in for the payment provider. No real money was involved

**Cause** A race between staff actions. Changing an order's status did not check that the order was still in the state the change started from, and a refund was checked only after the provider had paid. The records could then disagree with the money or the goods

**Fix** Every status change names the status it expects to find. A refund holds the order, with a PostgreSQL advisory lock, from before it is read until the refund is recorded. Anything else that tries to refund, ship or cancel it meanwhile is refused at once and can be tried again. The recorded total must be exactly the one the refund was worked out from

**Guarded by** `OrderStateRaceTests` against real PostgreSQL

**Lesson** A check made after the money has moved can only report the mistake. Claim the order first, then call the provider

### 64 · Cancelling a paid order kept the money

**Found by** the same review, trying to refund a cancelled order on a local copy

**Cause** Cancelling gives back the stock but moves no money, and a refund accepted only Paid orders. The two rules were each reasonable, and together they left a charge with no way back

**Fix** An order cancelled after it was paid can be refunded, in full or in parts. Its stock is not released a second time, the audit entry says that it had been cancelled, and the customer is sent a refund email. Cancelling still does not refund by itself

**Guarded by** `RefundOrderTests` and `PaymentOperationsApiTests`

**Lesson** For every state an order can reach, ask who holds the money and who holds the goods. A final state must not leave either in the wrong hands

### 65 · The request limits depended on how the app was hosted

**Found by** the same review, by running a local copy with the settings the host uses

**Cause** The app and the framework could both read the header that names the caller, and the host decides whether the framework does. With two readers, the request limits could not be relied on to tell callers apart. The unit tests passed throughout, because they tested the app's own reading and not the pipeline in front of it

**Fix** There is now one reader of that header, whatever the host's settings are. IPv6 callers are counted by network. Hourly budgets cover password hashing, and every route except the two health checks has a limit. A second review found that the shared limit on new accounts also counted requests refused before any hashing, so it is now charged just before the password is hashed. It also found that a request over the minute limit used up the hourly one, and that webhooks shared a small limit with guest order tracking. Both are separate now

**Guarded by** `ForwardedClientAddressApiTests`, which goes through the whole app under both settings, and by `RequestBudgetApiTests`. This was tested locally, not against Azure

**Lesson** Test a security rule through the whole pipeline, with the settings the host really uses. A platform can change a request before your first line of code sees it

### 66 · The published staff sign-ins had more rights than a demo needs

**Found by** the same review, using the published sign-ins on a local copy

**Cause** The roles were designed for trusted staff and then given to everybody, so the demo's catalogue and its visitors' details had less protection than they needed. The handbook also promised that a restart would repair the catalogue, and it did not always

**Fix** The seeded widgets cannot be deleted; widgets that visitors add still can. A widget's picture must be one of the store's own files. Every staff order answer shows `j***@example.com`: the lists, search, review list, a single order and the answers to staff actions. So does the order history of the shared customer account. Ending another user's sessions is recorded with the administrator who did it. The site now says that it is a public demo, and asks for a made-up address, before it asks for one. Restarting the API now puts the seeded widgets back as they were; stock is left alone ([what a restart puts back](06-database.md#protecting-the-demo)). If the database refuses that, the API logs it and starts anyway. The seeder also ignores case when it looks for a SKU, as the unique index does; a row `ww-003` used to stop the API from starting

**Guarded by** `PublishedLoginExposureTests`, which also starts the app a second time over a damaged catalogue, `SeederAndMigrationTests`, `DemoExposureTests`, which also ties the protected SKUs to the ones the seeder stocks, and by the web tests for the notice. `EndpointAccessTests` fails when an endpoint has neither an access rule nor a stated reason to be public

**Lesson** Publishing a password makes everything behind it public. List what that role can read and what it can destroy, and try the recovery instead of describing it

### 67 · The development email sender was not limited to development

**Found by** the same review, by running a local copy in Production mode and reading its log

**Cause** With no mail server, the app uses `DevEmailSender`, which prints each message for the developer. Nothing tied that sender to Development, so private text from emails could reach a log anywhere else. The error from a failed SMTP send could carry an address too

**Fix** The full message is printed only in Development. Everywhere else `RedactedEmailSender` logs the subject and a masked address. A failed SMTP send logs the type of error and its code, not its text. Line breaks are removed, so an address cannot forge a log entry. The reset page also takes the token out of the address bar once it has read it

**Guarded by** `EmailLogTests`, `EmailDeliveryTests` and `AccountPages.test.tsx`

**Lesson** A development convenience needs a check that this is development, and "unknown" must count as production. Treat an email's text as private wherever it goes

### 68 · The secret scan had blind spots

**Found by** the same review, by testing this repository's own gitleaks rules with invented secrets. The review found no real secret in the repository or its history

**Cause** The rules did not cover every form a secret can take, some files were exempt from the scan, and some rules pointed at the wrong part of the match, which redaction depends on. A leaked secret could have gone unnoticed

**Fix** The rules cover the forms this project uses, and no file is exempt: known demo values and placeholders are allowed by value. Redaction now hides the value

**Guarded by** `scripts/test-gitleaks-rules.sh`, which runs before every scan. It checks that invented secrets are caught, in documentation and example files too, that the documented placeholders pass, and that the value is never printed

**Lesson** A scan that finds nothing looks the same as a scan that cannot see. Give it something to find, in the exact form your provider uses

### 69 · Auto-merge accepted more kinds of update than intended

**Found by** the same review, reading the auto-merge workflow and its past runs

**Cause** The condition listed what to hold back, so everything it did not mention could merge without a person, updates to the build's own tools included. Passing tests say little about whether a build tool can still be trusted

**Fix** The workflow lists what may merge by itself: minor and patch updates of NuGet, npm and Docker packages. Everything else waits for a person, including anything it cannot identify

**Guarded by** `scripts/test-dependabot-auto-merge.sh`, which CI runs on every pull request. It takes the condition out of the workflow file and tries it, so there is no second copy to drift

**Lesson** Write a permission as a list of what is allowed. A list of what is forbidden says yes to everything nobody thought of

### 70 · Local containers were reachable from the network

**Found by** the same review, reading `docker-compose.yml` and checking the addresses of running containers

**Cause** A port mapping without an address looks local and is not: Docker then listens on every network interface. A developer's local stack could be reached by other machines on the same network. The live site does not use Compose

**Fix** Every port is published on `127.0.0.1` and `[::1]` only. The API and web containers no longer run as root, and `.dockerignore` keeps local `.env` files out of the images' build layers. Containers started before this keep their old ports until `docker compose up` recreates them

**Guarded by** `scripts/test-config-rules.sh`, which CI runs on every pull request. It asks Compose for every published port and fails if one is not on a loopback address, or if a container's final image runs as root. For containers that are already running, `docker compose ps` shows the addresses, and none should start with `0.0.0.0`

**Lesson** Write the address in every port mapping. "It is only for local use" describes the intention, not the socket

### 71 · Checkout could show the total for a state the shopper had already changed

**Found by** reading `CheckoutPage.tsx` while fixing the entries above

**Cause** Each change of state or shipping method asks the server for a new quote, and the page showed whichever answer arrived last. When the older answer was the slower one, it replaced the newer total and its tax, and stayed until the next change. An older refusal could show an error in the same way. Only the page was wrong: the server prices the order itself from the state that is sent with it

**Fix** Each new request marks the one before it as out of date, and an out-of-date answer is ignored, whether it is a total or an error

**Guarded by** `CheckoutPage.test.tsx`, which holds back the first state's answer until the second has been shown, once for a total and once for a refusal

**Lesson** Answers do not have to arrive in the order they were asked for. When a page asks again, it must stop listening to the earlier question

### 72 · A passing failure made the shop forget the basket

**Found by** the code review of the changes above, reading `CartContext.tsx`

**Cause** The browser keeps only the cart's id. Any failure to load the cart was taken to mean that the cart was gone, so a dropped connection or a busy server erased the id. The basket was still on the server, but the shopper had lost the way back to it and saw an empty cart

**Fix** Only a 404 forgets the cart. After any other failure the id stays, and the cart and checkout pages say that the cart could not be loaded, that nothing was removed, and offer "Try again" (`CartLoadError`)

**Guarded by** `CartContext.test.tsx`, for a server error, a request limit and a lost connection, each followed by a try that works, and `CartAndOrders.test.tsx` for the button

**Lesson** "I could not find out" is not "it does not exist". Delete something only on the answer that says it is gone

### 73 · A passing failure signed people out

**Found by** the same code review, reading `client.ts`

**Cause** The same mistake as entry 72, in the session. When the server answered a session refresh with any error at all, the browser took it as a refusal and cleared the session. A server in trouble or a request limit therefore signed people out of sessions that still worked

**Fix** Only a 401 ends the session in the browser. After any other error, or no answer, the session is kept and the page asks the visitor to try again in a moment

**Guarded by** `client.test.ts`, for a request limit, two kinds of server error and a lost connection, and for a real refusal still signing out

**Lesson** When a mistake turns up in one place, look for it wherever the same question is asked. Here the question was "what does this error really say?"

### 74 · The promo tiles covered the category shortcuts on tablets and phones

**Found by** looking at a screenshot of the store page while checking an unrelated change. Measuring the running page at many widths then showed that phones had it too, and worse

**Cause** The hero has a fixed maximum height, which suits the single row it has on a wide screen. At 1040 px and below the two promo tiles wrap under the main banner, but the limit stayed. The tiles spilled out of the bottom of the hero and over the shortcuts, by 156 px on tablets and 342 px on phones

**Fix** The limit is lifted at 1040 px and below, in `styles.css`. The layout above that width is unchanged

**Guarded by** no automated test. The component tests run in jsdom, which does no layout, so they pass with or without the fix. It was checked by hand, by measuring the gap between the tiles and the shortcuts in a browser before and after. A comment beside the rule says why the limit is lifted

**Lesson** A size limit belongs to the layout it was chosen for. When a breakpoint changes how many rows there are, look again at every fixed height above it

### 75 · Being signed in was enough to turn two-factor off

**Found by** the security review of 2026-12-22, reading the two-factor routes. It was left open at first, because two existing tests specified it

**Cause** Turning two-factor off asked for nothing but a session. A session shows that somebody signed in earlier, not who is there now, so a borrowed or copied one could remove the protection that is meant to hold when a password or session gets out. Changing a password already asked for the current one, for the same reason

**Fix** While two-factor is on, turning it off takes a current authenticator code or an unused recovery code. Signing in and turning it off now share one check, `SecondFactorCheck`, so a code works once and a wrong or missing one counts towards the same lock. The administrator's reset, for someone who has lost their device, still needs no code and is still recorded under its own name, but no longer works on the administrator's own account, or from the administrator sign-in that the demo publishes. That sign-in can still end a user's sessions, but no longer lifts the lock on wrong codes with it. Two-factor is switched off before its codes are deleted, so an interruption cannot leave it on with no code that works. The website, which had no way to turn two-factor off, now has a form for it

**Guarded by** `TurnOffTwoFactorTests` for each rule, `TurnOffTwoFactorApiTests` for the same over HTTP with a real database, and `AccountPages.account.test.tsx` for the form

**Lesson** Removing a protection needs at least the proof that the protection itself asks for. Check every route that can remove it, and ask of each who can really use it: an administrator sign-in that is published belongs to everyone

### 76 · The live database connection did not check who was answering

**Found by** reading only the SSL settings of the stored connection string on 2026-12-23, after the security review had made `SSL Mode=VerifyFull` the rule for new ones

**Cause** The string was stored in August with `SSL Mode=Require`, which encrypts but does not check that the server is really Neon. The rule came later, and `Provision.ps1` applied it only to a string it was about to store. For one already in the vault it said "already present" and went on

**Fix** The stored string now has `VerifyFull`, with nothing else in it changed. Neon's certificate was checked against its address first, and the live site reached the database after the restart. `Provision.ps1` now reads a stored string too, without printing it, and stops before deploying if the mode is another one. The review of that change found that a vault which did not answer was taken for an empty one, so its secrets could have been written over. The script now stops there too

**Guarded by** `infra/Test-Provision.ps1`, which CI runs: a stored string with `Require`, one with `VerifyFull`, one that cannot be read, and a vault that does not answer. The API itself does not check its string when it starts

**Lesson** A new rule for what goes in says nothing about what is already there. When a rule is added, check the existing values against it in the same change

Entries 77 to 84 come from one review on 2026-12-23, which compared the code with current advice on .NET 11, PostgreSQL and idempotency. Those about Stripe never affected the live demo, which uses mock payments

### 77 · A charge that timed out was recorded as declined

**Found by** reading the Stripe adapter in that review. One case was found only by trying it: a server that read the whole request and then reset the connection

**Cause** The adapter took "no reply" to mean "never arrived". That is true of a refused connection and false of a timeout or a connection that broke later. The order was failed and its stock released, over a card that may have been charged. A 409, which means that a request with the same key is still running, was also read as a refusal

**Fix** If any attempt may have reached Stripe, the outcome is unknown and the order waits for reconciliation. Only failures to connect at all count as declined. A 409 is retried with the same key. Checkout also treats any payment status it does not know as unconfirmed, where it used to fall through to paid

**Guarded by** `StripeGatewayTests`, some of them with real sockets, and `PaymentReconciliationTests`

**Lesson** Missing an answer and not being heard are different failures. Ask how far the request got before deciding what a missing reply means

### 78 · A server that stopped during checkout left the shopper waiting a day

**Found by** comparing checkout with published advice on idempotency keys and asking what each crash point leaves behind

**Cause** The key is claimed before the work starts, which is right, but nothing ever finished a claim whose server had died. Every retry was told "still being processed" until the key was purged after 24 hours, even if an order existed. A stored answer that could not be read back also gave a 500 instead of the conflict written for it

**Fix** An order's id is worked out from its key, so a retry can find the order and the database refuses a second one. After five minutes a retry is answered from that order, or takes the key over if there is none. See [When the server stops halfway](05-payments.md#when-the-server-stops-halfway). The review of the fix found that a key left by the version before it would have been taken over too, although its order cannot be found that way, and would have placed a second one. New claims therefore carry a status of their own

**Guarded by** `StuckCheckoutKeyTests`, in the unit tests and against PostgreSQL: a crash before the order and after it, two takeovers at once, and a slow original that wakes up during one

**Lesson** Every "in progress" marker needs an answer to "and if nobody comes back?". When the meaning of a stored row changes, ask what the new code makes of the rows already there

### 79 · Two requests at the same moment could fail, or lose one of them

**Found by** looking for every place that reads first and then writes

**Cause** Creating a shopper's first cart, registering an email, adding a widget and a first Google sign-in each checked for a duplicate and then inserted. The unique index stopped the second insert, as it should, but nothing handled that, so the caller got a 500. Adding the same widget to a cart twice at once read one quantity and wrote one total. Confirming two-factor wrote its parts one by one, so two confirmations could hand out recovery codes that no longer existed, and starting setup again in between could switch it on with a secret nobody had checked

**Fix** The inserts use `on conflict do nothing` and say whether they inserted. The cart adds in the database. Two-factor is switched on in one transaction, for the secret that was verified. A Google sign-in that loses starts again from the lookups, so the account it finds gets every usual check

**Guarded by** `FirstWriteRaceTests` and `AccountConcurrencyTests`, which make the requests overlap against a real database

**Lesson** A unique index prevents the duplicate and not the error message. Decide what the loser is told

### 80 · A field left out of a request counted as zero

**Found by** checking what the JSON reader does with a missing number

**Cause** A missing `price` or `isActive` was read as 0 or false. An update that left them out would have made a widget free and hidden it. A request that could not be read at all got a 400 with an empty body in production

**Fix** Those fields are required, and an unreadable request gets a 4xx with a message and a reference, like other errors. It is logged as information, without what was sent

**Guarded by** `ClientMistakeApiTests`, `CreateWidgetInputApiTests` and `RequestBodyLimitTests`

**Lesson** A default is an answer nobody gave. For a number that means money or stock, require it

### 81 · An idle worker kept waking the database

**Found by** comparing what the payment reconciler's comment said, "touches nothing", with its loop

**Cause** After each idle wait of 30 minutes it ran its query anyway. Neon bills by the minute awake, so an empty table cost an estimated 15 of the 100 free hours a month. An order that only a person could settle would also have kept it polling every minute

**Fix** While idle it waits for checkout's signal and has no timer. Orders past the escalation window are left to the hourly sweep

**Guarded by** `PaymentReconciliationSweeperTests`, with a fake clock

**Lesson** When a comment says that something costs nothing, check that against the loop

### 82 · A genuine payment message could be sent again later

**Found by** comparing the webhook check with Stripe's instructions for doing it by hand

**Cause** The signature was checked and the signed time was not. The signature on a captured message never stops matching. A repeat would have changed little, because an order settles once

**Fix** The signed time must be within five minutes of the server's clock

**Guarded by** `WebhookParserTests`

**Lesson** A signature says who wrote a message, not when. If the time is part of what is signed, check it

### 83 · Lists asked the database one question per row

**Found by** reading the repositories, then measuring once by hand with 50,000 orders

**Cause** The lines of 100 orders took 100 queries, and a cart loaded its widgets one at a time. Three lookups had no index and read the whole table: an order by payment reference, the newest orders, and whether a widget was ever ordered

**Fix** Rows are loaded together with `= any(@ids)`, which took the lines of 100 orders from about 37 ms to 4 ms. Migration `0018` adds the three indexes and drops one that another already covered. A fourth, for the hourly sweep, was measured and left out: it saved about 6 ms an hour and slowed every order update

**Guarded by** `BatchedLoadingTests` and `QueryIndexMigrationTests`

**Lesson** Measure an index on both sides, what it saves and what every write then pays

### 84 · A failure to fetch Google's keys left no trace

**Found by** looking for catch blocks that say nothing

**Cause** A bare `catch` returned the last keys. It hid every failure, including the caller giving up, and an answer without keys was kept for an hour

**Fix** Only a failed fetch or an unreadable key document is caught, it is logged as a warning, and the last good keys are used

**Guarded by** `GoogleTokenValidatorTests`

**Lesson** Falling back quietly turns an outage into a mystery. Fall back, and say so

### 85 · Orders nobody could settle blocked the ones that could be

**Found by** the review of entries 77 to 81, with 25 orders that the provider had no record of and one newer order that was paid

**Cause** Each pass asked about the 25 oldest unconfirmed orders. One the provider does not know about never leaves that list, so enough of them filled every batch, and the paid order was never asked about. An order interrupted by a crash also waited an extra hour, because the sweep that found it did not say so

**Fix** Orders inside the escalation window go first and the pick within each group is random, so every order gets its turn. The sweep signals the reconciler when it hands an order over

**Guarded by** `OrderRepositoryTests` and `InterruptedCheckoutTests`

**Lesson** A queue that takes the oldest first needs a way out for what can never be finished

### 86 · A guest's cart id could reach the log

**Found by** the security review of entry 80, which had added a log line for refused requests

**Cause** Error lines logged the address of the request. A cart's address contains its id, and for a guest that id is all it takes to open the cart

**Fix** Ids in the address are replaced before it is logged

**Guarded by** `ClientMistakeApiTests`

**Lesson** Before logging an address, ask whether any part of it works as a key

### 87 · Every start left a database connection open

**Found by** CI, where a load test failed with "too many clients already" on the pull request for entries 77 to 86. It passed locally, because the local test database had been given room for 300 connections and CI's has the default 100

**Cause** DbUp checks that the database exists through a connection pool of its own and never closes it. A running site has one such connection for a few minutes after a start. The API tests start dozens of hosts, and about 70 of these were open at once when it was measured

**Fix** That check now runs without a pool, so its connection closes

**Guarded by** `SeederAndMigrationTests`, which migrates twice and counts the connections left

**Lesson** Give a local test the limits that CI has. Extra room hides the leak that CI then finds

### 88 · Reloading after an error could charge the customer twice

**Found by** asking what is left behind when the charge succeeds and the next database write fails, then reproducing it in a test

**Cause** The order stayed Pending and the cart stayed full. The shopper saw an error, reloaded and paid again. The new page had a new idempotency key, so nothing connected the two attempts: two charges and two orders. The first order also waited 90 minutes for the hourly sweep before anybody asked the provider about it

**Fix** An order records its cart, and a partial unique index allows a cart one live order. The write is retried, and if it still fails the reconciler is woken and settles the order from the provider's record a few minutes later. Paying an order deletes its cart in the same statement, whoever settles it. See [One cart, one live order](05-payments.md#one-cart-one-live-order)

**Guarded by** `RepeatedCheckoutTests`, and `CartOrderAndLatePaymentTests` against PostgreSQL

**Lesson** An idempotency key protects a request, not a purchase. Ask what a fresh page would still have in common with the last one, and put the constraint there

### 89 · A payment that arrived late was taken and forgotten

**Found by** the same review, by sending a success event for an order the sweep had already failed

**Cause** The sweep released an expired order's stock without cancelling the payment, so the shopper could still complete it. The success event was then treated as a duplicate: answered with 200, not logged, and the order could not be refunded because it was not Paid

**Fix** The sweep cancels the payment at the provider first, and keeps the stock if that is not confirmed. A payment that still arrives late is recorded, shown to staff and can be refunded. See [A payment that arrives too late](05-payments.md#a-payment-that-arrives-too-late)

**Guarded by** `LatePaymentTests`, `StripeGatewayTests` and `CartOrderAndLatePaymentTests`

**Lesson** "Already handled" is a claim about one outcome. Before ignoring an event because the order has moved on, check that it moved to where the event says

### 90 · Signing back in doubled the cart

**Found by** reviewing the cart code for races, then reproducing it: 2 became 4

**Cause** The website keeps the cart id through sign-out, so signing in again asked to merge the shopper's own cart into itself. The handler skipped only the delete in that case, not the adding. A real merge was also a read and several writes on separate connections, so two at once could count the guest's items twice

**Fix** The shopper's own cart is returned as it is. A real merge is one transaction that locks both carts and their lines, and deletes the guest cart in the same commit. Nothing is merged while either cart has an order that may still be paid, because the items could then be bought again, or be deleted with the cart (entry 88)

**Guarded by** `CartMergeRaceTests`, which holds a lock to force each overlap, `CartHandlerTests` and `RepeatedCheckoutTests`

**Lesson** Writing a total is safe to repeat only if the total was worked out under the same lock. Deleting the source in the same commit is what makes a merge happen once

### 91 · Hiding a widget undid a colleague's price change

**Found by** the same review, then reproduced against PostgreSQL: a price of 15 went back to 10

**Cause** The Hide button on the admin page sent the whole widget back as the page had loaded it, so anything changed since was overwritten. Nothing failed and nobody was told

**Fix** Hiding and showing have an endpoint of their own that writes only the switch

**Guarded by** `AdminCatalogRaceTests`, `AdminCatalogApiTests` and `AdminWidgetsPage.test.tsx`

**Lesson** A button that means one field should send one field

### 92 · A stock change could count twice

**Found by** the same review, from the code

**Cause** "+10" is not repeatable. If the answer was lost and the admin pressed again, stock rose by 20

**Fix** The page sends an `Idempotency-Key`, which is stored in the same transaction as the stock change, so a repeat gets the first answer. The page keeps the key until the server has settled the change, and says when pressing again is safe

**Guarded by** `AdminCatalogRaceTests`, `AdminCatalogTests` and `AdminWidgetsPage.test.tsx`

**Lesson** When everything a request does is in one database, keep the key in the same transaction. Then there is no half-finished state to clean up

### 93 · A mistyped refund gave back everything

**Found by** the same review

**Cause** A blank refund amount means the whole balance, and is sent as `null`. The page turned the text into a number without checking it, and JSON writes "not a number" as `null` too. So "$10" or "10,50" refunded the whole order

**Fix** `RefundForm` accepts only a plain figure above zero, or a blank box. Anything else sends nothing and says that nothing was refunded

**Guarded by** `CartAndOrders.test.tsx`, which tries seven entries that are not a plain amount above zero

**Lesson** When a missing value means "all of it", what cannot be read must be refused, never passed on as missing

### 94 · The name field could undo the first edit

**Found by** Web CI on main, where a test that types "Janet" over "Jane" saved "JaneJanet". It had passed on the pull request. The same failure had stopped an API deployment on 2026-11-23, and was not written up

**Cause** The account security page filled in the saved name when the field was created, and again in an effect just after. An edit made between the two was undone. The gap is very short, so it showed up only now and then

**Fix** The effect is gone. The field takes the saved name once, and again from the server's answer after a save, unless more was typed while saving

**Guarded by** `AccountPages.account.test.tsx`, which edits the field the moment it appears and again during a save

**Lesson** A test that fails now and then can be right. Look for the order of events that explains it before running it again

## Lessons learned

- **Treat CI as the compiler.** With no local SDK, `build -warnaserror` + `test` on every
  push was the safety net. Warnings-as-errors turns latent problems (unused code,
  nullability, vulnerable packages) into hard failures you can’t merge past.
- **Program to seams (ports & adapters).** Payments, tax, shipping, email, and Google auth
  are interfaces with swappable implementations. It kept `CheckoutHandler` stable while
  Mock↔Stripe, table↔tax-service, and Dev↔SMTP were interchangeable — and made everything
  unit-testable. The async payment path (AwaitingPayment → webhook) later slotted in behind
  the same seam without touching checkout’s core.
- **Inject time.** `TimeProvider` everywhere made lockout windows, token expiry, and TOTP
  deterministic in tests instead of `Thread.Sleep`-flaky.
- **Defense in depth for invariants.** The immutable admin is enforced in the domain
  **and** by a database trigger — a bug or a direct SQL write still can’t violate it.
- **Never trust the client for money.** Totals — subtotal, shipping, and per-state tax — are
  recomputed server-side at checkout; the browser’s numbers are display-only.
- **Let the row arbitrate, not the handler.** Read-check-write reads like a guard and is not
  one: any two callers who can race will both pass it. Compare-and-set — naming the states a
  write may apply from and acting only when it wins — turned duplicate webhooks, out-of-order
  events and concurrent sweeps from bugs into no-ops, and it is one `where` clause.
- **Write what you mean, not the whole row.** A single repository method that set every
  column made every caller a possible lost update, including an admin editing a product name
  during a checkout. Splitting writes by intent removed a whole class of defect rather than
  one instance of it — but only in the repository where it was done. Entry 57 did the same for
  user accounts. A page can break the rule as well: entry 91 is a button that sent the whole row.
- **Read the reasoning before changing the code.** The obvious fix for a health check that
  could not fail was to make it query the database — which would have doubled the database
  bill, for reasons written down in the workflow that pings it. It would have passed every
  test and looked right in review.
- **The gates catch what the author cannot.** Three real defects in this round were found by
  CI, by the coverage floor, and by CodeQL — not by re-reading the diff. The one that stings
  is the last: log injection in a handler whose *neighbouring line* was sanitised against
  exactly that weakness.
- **Secrets discipline pays off.** `.gitignore` + `.gitleaks.toml` + an always-on secret
  scan meant “no secret in the repo” was enforced, not aspirational — and the one allowed
  exception (documented demo creds) is explicit. The scan is only as good as its rules, though:
  they are now tested with invented secrets before every run (entry 68).
- **Idempotent, deterministic seeds & migrations.** Seeds insert-if-absent; migrations are
  journaled and run once. Startup is safe to repeat.
- **Archive rather than delete what has history.** A widget that has been ordered is archived
  (`archived_at` set), so `order_items` still resolve; one that was never ordered is deleted
  outright.
- **Config must match the code that binds it, and the run profile must match the docs.** A
  mismatched example key — or a missing `launchSettings.json` — is a silent
  misconfiguration; keep them in lockstep and smoke-test the wired providers.
- **Single-flight shared async work.** Anything that *rotates* a credential — a refresh
  token, a nonce, a lease — can only be done once at a time. N callers must await one
  in-flight promise, not start N races. The bug looked like flaky auth for weeks.
- **Fail soft at startup when the platform bills restarts.** A free tier gives you a quota,
  and a crash loop spends it in minutes. Boot degraded, report it on `/health`, and let an
  operator see a 503 instead of an invisible restart cycle.
- **Hosting a SPA is its own configuration.** Client-side routes 404 without an explicit
  fallback, and a third-party sign-in button dies silently without CSP allowances. Neither
  shows up on a dev server — only on the hosted build.
- **Generate deployment config; never transcribe it.** The provisioning script reads back
  every id, hostname, and key it needs. Every value a human copies between two consoles is a
  future outage.
- **Shell-quoting is a platform detail, not a nuisance.** The same command breaks three
  different ways: a Windows batch shim mis-parsing parentheses, MSYS rewriting `/scopes/…`
  into `C:/Program Files/…`, and PowerShell binding `-o` to `-OutVariable` because a
  parameter was named `$Args`. When a CLI "is broken," suspect the shell first.
- **Verify pins and subjects against the source of truth.** A pinned action SHA that doesn't
  exist, and a federated-credential subject that doesn't match what the provider actually
  presents, both fail identically to a permissions problem. Resolve the real value — from the
  API, or from the failing token — instead of trusting documentation or memory.
- **A required status check must run on every PR.** Gating on a path-filtered workflow
  deadlocks any PR that doesn't touch those paths: it never runs, so it never reports.
- **Don't trim data a projection depends on.** Skipping the item rows made the query cheaper
  and every order display `0 items`. Read the mapper before optimizing the query.
- **A measurement that improves for no reason is broken.** Coverage jumping the wrong way
  after a settings change, and a floor "passing" when set above the actual figure, were both
  the instrument failing rather than the code improving. Test a gate's red path before
  trusting its green one.
- **Global mutable configuration is a hidden dependency.** Dapper's column mapping worked
  perfectly through the container and silently mis-mapped everything outside it. Naming it
  and calling it explicitly turned an invisible coupling into a one-line requirement.
- **A fake that lies is worse than no fake.** A no-op `TouchAsync` let handlers forget to
  stamp the cart and still pass. Fakes have to model the behaviour they stand in for, or the
  suite is decorative.
- **Some invariants only exist in the database.** Atomic stock reservation cannot be
  demonstrated by any in-memory double; it needs concurrent connections to a real server.
  Where the rule lives decides what kind of test can prove it.
- **Configuration a service consumes needs an output check, not a review.** A rejected
  `dependabot.yml` does not fail loudly — the service keeps running the last version that
  parsed. The file read correctly throughout, including a fix written for the very symptom
  being repaired by hand each week. Compare what the config *declares* against what the
  service *emits*, and fail when they disagree.
- **An insert-if-missing seed only speaks to empty databases.** Skipping a row that exists
  protects an operator's edits and freezes everything else. The count stays right while the
  content goes stale, so reconcile what the seed *says* against what the deployment *serves*,
  and carry corrections to existing rows in a migration.
- **Test the rule where it runs, not where it is written.** The request limits and sign-out each
  had a correct part that did not do its job in the running application. A test
  through the whole pipeline, or from the button, is the one that would have noticed.
- **Say what is allowed, not what is forbidden.** The auto-merge condition and the widget pictures
  were both fixed by a short list of what may pass. Anything new or unreadable is then refused
  until somebody decides.
- **Put a limit on everything a stranger can send.** Length, quantity and rate each need one,
  and it has to be on the server.
- **A published sign-in is a public endpoint.** Give its role only what a stranger may
  read and change, however trusted the role was meant to be.
- **Ask of every write: what if it is lost, repeated or late?** Entries 88 to 90 and 92 each fail one of
  the three. The answers are to find the outcome in the other system's own record, to let the database
  refuse the second one, and to keep a late event where a person will see it.
- **A default needs somebody to have chosen it.** Entries 80 and 93 both let one stand in for an answer
  nobody gave: a missing price would have been zero, and an unreadable refund was everything. If blank
  has a meaning, say it on the page, and refuse whatever cannot be read.
- **A test that fails now and then is a bug report.** Running it again only hides it. Work out which
  order of events would explain the failure, then write a test that forces that order (entry 94).
