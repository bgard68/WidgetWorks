<!-- markdownlint-disable MD013 -->

# 10. Deploying to Azure on free tiers

Runs the whole stack for **$0/month**: the API on a Free (F1) App Service, the SPA on a Free
Static Web App, secrets in Key Vault, and PostgreSQL on Neon's permanent free plan.

Azure has **no free PostgreSQL tier** — the free-account grant is time-boxed and does not apply
to a Pay-As-You-Go subscription. Azure SQL's free offer (10 databases per subscription, for the
lifetime of the subscription) is real but is SQL Server, not Postgres, so it would mean porting
every migration and repository. Hosting Postgres on Neon keeps the stack and the bill.

Every value below is **queried, never pasted** — no subscription id, hostname or principal id is
hard-coded, so the script survives being re-run against a different subscription.

---

## The short version

Everything below is automated by `infra/Provision.ps1`. Look at what it plans first:

```powershell
./infra/Provision.ps1 -WhatIf
```

Then run it:

```powershell
./infra/Provision.ps1
```

It needs PowerShell 7 (`pwsh`). It creates the group, vault, plan, web app and Static Web App;
generates the JWT signing key straight into the vault; prompts once (hidden) for the Neon connection
string, and accepts it only with `SSL Mode=VerifyFull`; stops if the one already in the vault has another
mode; and wires the managed identity. Then it
refuses to go on if the web app runs a different .NET version from the one the app targets; publishes a
**Release** build with its own build id; audits that output before packaging; deploys; and waits for
`/health` to name that build. If no healthy build answers, it **stops the app**, so a broken
configuration cannot eat the F1 tier's daily CPU allowance. If an earlier build is still up and
healthy, it leaves that running and reports the deploy as failed. It is idempotent — re-run it freely. `-SkipInfra` redeploys code
only; `-SkipDeploy` provisions without deploying; `-SkipSecrets` leaves the vault alone.
`-GoogleClientId <id>` bakes the Google client id into the SPA build (it does **not** set the API's
`Google__ClientId` — add that app setting yourself, see step 6). The connection-string prompt only
appears when the vault lacks the secret; set `WW_NEON_CONNECTION_STRING` to skip it entirely.

The rest of this chapter explains what it does and why, and gives the equivalent commands if you
would rather drive each step by hand.

## Ground rules

**Never deploy the repository.** Publish the API to a clean folder and deploy *only that folder*.
A `az webapp up` or a zip taken from the repo root pushes source, `.env`, `node_modules` and git
history into `wwwroot`, where they are served over HTTP. That is source disclosure and a
credential leak in one step. The SPA does not belong in `wwwroot` either — it goes to Static Web
Apps, which is a separate service with its own CDN.

**No secret ever reaches a command line, an app setting or a file in the repo.** Secrets go into
Key Vault from a temporary file that is deleted, and App Service holds only
`@Microsoft.KeyVault(...)` references resolved at runtime by a managed identity. The
`Seed__Demo*Password` values are plain app settings, because they are no secret: the demo guide page
shows them to every visitor. Set them by hand; `Provision.ps1` does not.

### A bad connection string — read this before deploying

`Program.cs` runs `MigrationRunner.TryRun(connectionString)` **before** `app.Run()`. It tries four
times with 2 / 4 / 8 s backoff and never throws. If the database still can't be reached, the API
starts **degraded**: it writes one Critical line with the reason (kept only once
[logging is on](09-runbook.md#turning-the-application-log-on)), `/health` returns **503**, and every
data request fails until you fix the setting and restart. (It used to throw and restart-loop — see
[bug #16](08-bugs-and-lessons.md).) A running but broken app still spends the F1 tier's
**60 CPU-minutes per day**, so stop it until it is fixed.

Two habits make this a non-event:

**Prove the connection string works before it goes anywhere near Azure.**

```bash
psql "postgresql://<user>:<pw>@<host>.neon.tech/widgetworks?sslmode=verify-full&sslrootcert=system" -c "select 1"
```

`sslrootcert=system` needs psql 16 or later and does not work on Windows. There, run it in WSL.

**Watch the first boot, and stop the app if it comes up unhealthy.**

```bash
curl -i "https://$APP.azurewebsites.net/health"       # 200 when healthy
az webapp stop --name $APP --resource-group $RG       # stops the bleeding instantly
```

`az webapp log tail` shows the reason, but only after
[turning the application log on](09-runbook.md#turning-the-application-log-on). It is off by default.

A stopped app burns nothing. Fix the setting, then `az webapp start`.

Neon suspends after 5 minutes idle, so the very first connection may arrive while the database is
still waking. Give the connection string room to wait rather than letting all four migration
attempts time out and leave the app unhealthy:

```text
;Timeout=30;Command Timeout=60
```

---

## 0. Shared variables

```bash
LOC=centralus                     # same default region as Provision.ps1
RG=rg-widgetworks
SUFFIX=$(az account show --query id -o tsv | cut -c1-6)   # stable per-subscription suffix
KV=widgetworks-kv-$SUFFIX         # vault names are globally unique
APP=widgetworks-api-$SUFFIX       # app names are globally unique
PLAN=plan-widgetworks-free
SWA=widgetworks-web
```

Confirm the names are free before creating anything:

```bash
az keyvault list --query "[?name=='$KV'].name" -o tsv
az webapp list --query "[?name=='$APP'].name" -o tsv
```

---

## 1. Resource group

Its own group, so the whole project can be deleted in one command and RBAC can be scoped to it.

```bash
az group create --name $RG --location $LOC
```

---

## 2. PostgreSQL on Neon

Manual, one time — Neon has no Azure CLI.

1. Sign up at <https://neon.com> (no credit card; the free plan is permanent, not a trial).
2. Create a project named `widgetworks`, region closest to `centralus`.
3. Create a login named `widgetworks_app`, and a database named `widgetworks` that it owns. The commands
   in this chapter use these names. A login made with SQL gets no admin powers, but one made in Neon's
   console does ([Neon's explanation](https://neon.com/docs/manage/roles)). Neon's SQL Editor keeps a
   history of what was run, so give the login a throwaway password there and reset it in Neon straight
   after.
4. Copy the **direct** connection string for that login and database, the one without `-pooler` in its
   host. The app keeps its own pool of connections.

Rewrite it into the form the app expects, with `SSL Mode=VerifyFull`:

```text
Host=<host>.neon.tech;Database=widgetworks;Username=<user>;Password=<pw>;SSL Mode=VerifyFull;Timeout=30;Command Timeout=60
```

**Only `VerifyFull` checks that the server really is Neon.** The API crosses the public internet to
reach it. The other modes encrypt, but do not fully check who is at the other end. No certificate file is needed: Neon's certificate comes from a public authority, and Npgsql uses
the operating system's list. This was tested with Npgsql 11.0.0 in the .NET 11 container image, against
a server with a self-made certificate and against Neon's own. See
[Npgsql's security page](https://www.npgsql.org/doc/security.html) and
[Neon's advice](https://neon.com/docs/connect/connect-securely).

`Provision.ps1` never replaces a string that is already in the vault, because the live site uses it. It
does check it, and stops before it deploys anything if the mode is another one. Then
[replace the connection string](#replacing-the-connection-string). `-SkipInfra` and `-SkipSecrets` skip
this check.

The timeouts are not optional padding — see the bad-connection-string note above. `BuildConnectionString`
reads `ConnectionStrings:WidgetWorks` first and only falls back to the `Postgres:*` keys, so
setting `ConnectionStrings__WidgetWorks` alone is correct and the `Postgres__*` keys are unused
in Azure.

Neon suspends compute after 5 minutes idle and wakes on the next connection, so the first request
after a quiet spell is slow — the same cold start F1 already has.

---

## 3. Key Vault

RBAC rather than access policies: role assignments are auditable and scope to the resource.

```bash
az keyvault create --name $KV --resource-group $RG --location $LOC \
  --enable-rbac-authorization true --enable-purge-protection true
```

Grant yourself write access (Contributor cannot read secret values):

```bash
ME=$(az ad signed-in-user show --query id -o tsv)
VAULT_ID=$(az keyvault show --name $KV --query id -o tsv)
az role assignment create --role "Key Vault Secrets Officer" --assignee-object-id $ME \
  --assignee-principal-type User --scope $VAULT_ID
```

Both secrets are **generated or queried, never pasted** — neither value is ever typed, displayed,
or left in shell history.

**The JWT signing key** is created and stored in one breath. Nobody, including you, ever sees it:

```bash
openssl rand -base64 48 | tr -d '\n' > .secret
az keyvault secret set --vault-name $KV --name "Jwt--SigningKey" --file .secret
```

**The connection string** comes from Neon itself. `neon connection-string` emits a URL containing
the role password, which a small transform reshapes into the key/value form Npgsql expects —
adding the timeouts that keep a cold Neon wake from failing DbUp at startup:

```bash
NEON_PROJECT=$(npx --yes neonctl@9.15.5 projects list --output json \
  | node -e 'let s="";process.stdin.on("data",d=>s+=d).on("end",()=>{
      const p=JSON.parse(s);const l=p.projects||p;
      process.stdout.write((l.find(x=>x.name==="widgetworks")||l[0]).id)})')

npx --yes neonctl@9.15.5 connection-string production \
  --project-id "$NEON_PROJECT" --database-name widgetworks --role-name widgetworks_app \
  | node -e 'let s="";process.stdin.on("data",d=>s+=d).on("end",()=>{
      const u=new URL(s.trim());
      process.stdout.write(
        `Host=${u.hostname};Database=${u.pathname.slice(1)};Username=${decodeURIComponent(u.username)};`+
        `Password=${decodeURIComponent(u.password)};SSL Mode=VerifyFull;`+
        `Timeout=30;Command Timeout=60`)})' > .secret

az keyvault secret set --vault-name $KV --name "ConnectionStrings--WidgetWorks" --file .secret
```

```bash
rm -f .secret
```

`rm` the scratch file even if a step fails — it is the only place either value touches the disk.
Confirm the vault holds both, without printing them:

```bash
az keyvault secret list --vault-name $KV --query "[].name" -o tsv
```

The one step that cannot be automated is the first `npx --yes neonctl@9.15.5 auth`, which opens a browser to
link the CLI to your Neon account. After that every call above runs unattended.

The version is part of every `npx` command here on purpose. Without one, npx runs whatever was
published last, on a computer that is signed in to Azure and Neon. To move to a newer version, pick one
that has been out for a week or more. `scripts/test-config-rules.sh` fails if a version is missing.

### Replacing the connection string

See which certificate settings the vault holds now. This prints those two settings and nothing else:

```bash
az keyvault secret show --vault-name $KV --name "ConnectionStrings--WidgetWorks" --query value -o tsv \
  | tr ';' '\n' | grep -iE '^ *(ssl ?mode|trust ?server ?certificate) *='
```

Anything but a single `SSL Mode=VerifyFull` needs replacing:

1. Store a new version of the secret. If only the mode is wrong, change just that. The password stays
   the same and is not shown. If the check above printed exactly one line, an `SSL Mode`:

   ```bash
   az keyvault secret show --vault-name $KV --name "ConnectionStrings--WidgetWorks" --query value -o tsv \
     | tr -d '\r\n' | sed -E 's/; *[Ss][Ss][Ll] ?[Mm]ode *= *[A-Za-z]+/;SSL Mode=VerifyFull/' > .secret
   grep -q '^Host=.*Password=.*;SSL Mode=VerifyFull' .secret \
     && az keyvault secret set --vault-name $KV --name "ConnectionStrings--WidgetWorks" --file .secret --output none \
     || echo "Not stored"
   rm -f .secret
   ```

   If it says "Not stored", or there is no `SSL Mode`, or more than one, or there is a
   `Trust Server Certificate`, run the connection-string commands above again instead. Check that the role and database they name are the ones the app uses.
2. Make the app fetch it. App Service keeps the old value for up to 24 hours otherwise:

   ```bash
   APP_ID=$(az webapp show --name $APP --resource-group $RG --query id -o tsv)
   az rest --method post --url "https://management.azure.com$APP_ID/config/configreferences/appsettings/refresh?api-version=2022-03-01"
   az webapp restart --name $APP --resource-group $RG
   ```

3. Wait three minutes, because the old copy of the app can still answer while the new one starts. Then
   check `/health/ready`. If it is not `200`, go back by storing the old value again as the newest
   version, then repeat step 2. Disabling the new version is not enough: the vault always answers with
   the newest one and never falls back to an older one.

   ```bash
   az keyvault secret list-versions --vault-name $KV --name "ConnectionStrings--WidgetWorks" \
     --query "[?attributes.enabled].{id:id, created:attributes.created}" -o table
   az keyvault secret show --id <id of the old version> --query value -o tsv | tr -d '\r\n' > .secret
   az keyvault secret set --vault-name $KV --name "ConnectionStrings--WidgetWorks" --file .secret --output none
   rm -f .secret
   ```

4. Once it is healthy, disable every older version, so that nobody can read an old password from it:

   ```bash
   az keyvault secret set-attributes --id <id of the old version> --enabled false
   ```

Key Vault names cannot contain `:` or `_`, so `Jwt__SigningKey` is stored as `Jwt--SigningKey`.
Add `Email--Password`, `Payments--Stripe--SecretKey` and `Payments--Stripe--WebhookSecret` the same
way only if you move off the Dev/Mock providers.

---

## 4. App Service (Free F1)

```bash
az appservice plan create --name $PLAN --resource-group $RG --location $LOC --sku F1 --is-linux

az webapp create --name $APP --resource-group $RG --plan $PLAN --runtime "dotnet:11"
```

The runtime must be the .NET version in `Directory.Build.props`, or the app cannot start. When that
version moves, move the web app's runtime stack too; the deploy workflow and both deploy scripts
refuse to deploy while the two differ. `az webapp list-runtimes --os linux` lists the names Azure accepts.

Harden it before it holds anything:

```bash
az webapp update --name $APP --resource-group $RG --https-only true

az webapp config set --name $APP --resource-group $RG \
  --min-tls-version 1.2 --ftps-state Disabled --http20-enabled true --remote-debugging-enabled false

for CHANNEL in scm ftp; do
  az resource update --resource-group $RG --name $CHANNEL --namespace Microsoft.Web \
    --resource-type basicPublishingCredentialsPolicies --parent sites/$APP --set properties.allow=false
done
```

`--https-only` redirects HTTP; `--ftps-state Disabled` closes the plaintext publish channel, which
is the most commonly forgotten hole on App Service. The loop turns off publishing with a username and
password, so that a leaked publish profile is useless. Deploys do not need it: GitHub and the Azure CLI
(2.48.1 or later) sign in to Azure instead. All of this is free, and `Provision.ps1` sets it too.

---

## 5. Managed identity → Key Vault

The app authenticates to Key Vault as itself. No secret is involved, so none can leak.

```bash
PRINCIPAL=$(az webapp identity assign --name $APP --resource-group $RG --query principalId -o tsv)

az role assignment create --role "Key Vault Secrets User" --assignee-object-id $PRINCIPAL \
  --assignee-principal-type ServicePrincipal --scope $VAULT_ID
```

`Key Vault Secrets User` is read-only — the app can get a secret and nothing else.

---

## 6. App settings

Secrets are **references**; everything else is a literal. The app reads them all as ordinary
environment variables and never knows Key Vault exists.

```bash
KVURI=$(az keyvault show --name $KV --query properties.vaultUri -o tsv | sed 's:/*$::')

az webapp config appsettings set --name $APP --resource-group $RG --settings \
  ASPNETCORE_ENVIRONMENT="Production" \
  ConnectionStrings__WidgetWorks="@Microsoft.KeyVault(SecretUri=$KVURI/secrets/ConnectionStrings--WidgetWorks/)" \
  Jwt__SigningKey="@Microsoft.KeyVault(SecretUri=$KVURI/secrets/Jwt--SigningKey/)" \
  Jwt__Issuer="https://$APP.azurewebsites.net" \
  Jwt__Audience="widgetworks-spa" \
  Payments__Provider="Mock" \
  Email__Provider="Dev" \
  RateLimiting__TrustForwardedFor="true"
```

For Google sign-in, also set `Google__ClientId="<id>.apps.googleusercontent.com"` — the same Web
client id you build into the SPA as `VITE_GOOGLE_CLIENT_ID`. Without it the API rejects every Google
token, and neither this command nor `Provision.ps1` sets it.

`RateLimiting__TrustForwardedFor` is not optional here. App Service is a reverse proxy, so every
request reaches the app carrying the *proxy's* address. Left `false`, every caller in the world
collapses into a single throttling partition and the per-caller limits become a global cap that the
first busy minute trips for everybody. The app logs a warning once when the setting and the traffic
disagree — if you see it, this is the line you missed. See
[throttling](04-configuration-and-2fa.md#throttling-and-the-one-setting-that-can-cause-an-outage).

**Health probe.** On Basic or higher, point the platform at readiness rather than liveness:

```bash
az webapp config set --name $APP --resource-group $RG --health-check-path /health/ready
```

Health check is unavailable on **F1/Free** — the setting simply will not apply. There, use an
external monitor (or a scheduled workflow) against `/health/ready` every 30–60 minutes. Not more
often: readiness queries the database, and waking it on the keep-warm cadence is exactly the cost
`/health` exists to avoid.

Verify every reference resolved — a broken one shows an error instead of `Resolved`:

```bash
az webapp config appsettings list --name $APP --resource-group $RG \
  --query "[?contains(to_string(value),'KeyVault')].{name:name, value:value}" -o table
```

Portal → App Service → Environment variables shows a green tick per working reference. A red cross
almost always means the role assignment in step 5 has not propagated yet; wait a minute.

---

## 7. Deploy the API — publish output only

Use the script. It checks that the web app runs the .NET version the app targets, publishes to a
scratch directory, **refuses to continue** if the output contains anything that must never be public,
zips the contents, deploys, starts the app, and then waits for `/health` to name the build it just
published:

```bash
APP=$APP RG=$RG ./scripts/deploy-api-azure.sh
```

It needs `zip`, which Git Bash on Windows does not include; there, `./infra/Provision.ps1 -SkipInfra`
does the same without it, and also deploys the SPA.

It exits `0` when the new build is healthy and `2` when an earlier build is still up and healthy;
anything else is a failure. It never stops the app, but says when that is worth doing.

The guard aborts on any `.cs`, `.csproj`, `.env`, `.env.*`, `.sln`, `.slnx`, `docker-compose*.yml`, or a `.git/`,
`node_modules/`, `src/`, `web/`, `tests/` or `docs/` directory, and it verifies
`WidgetWorks.WebApi.dll` and `appsettings.json` are present before shipping.

**Never use `az webapp up`.** It infers the project from the working directory and pushes the
entire repository into `wwwroot`, where the source, `.env` and git history are served over HTTP.
That is the single most expensive mistake available here, and the script exists to make it
impossible.

Migrations run automatically on start (DbUp), so there is no separate migration step.

If you deploy by hand instead, the only safe shape is: publish to a directory *outside* the repo,
then zip its **contents** — `(cd "$STAGE" && zip -qr ../api.zip .)`. Zipping the folder itself
nests everything one level down and App Service serves nothing.

---

## 8. SPA on Static Web Apps

The API hostname is only known now, and Vite inlines it at **build** time — so build after the API
exists.

```bash
az staticwebapp create --name $SWA --resource-group $RG --location eastus2 --sku Free
```

Static Web Apps is available in a subset of regions; `eastus2` serves `centralus` fine, and the
free tier is fronted by a CDN anyway.

```bash
API_HOST=$(az webapp show --name $APP --resource-group $RG --query defaultHostName -o tsv)
API_URL="https://$API_HOST"
```

**Both** `VITE_*` values must be present at build time. Omitting `VITE_GOOGLE_CLIENT_ID` doesn't
error — `GoogleButton` renders nothing when it's empty, so Google sign-in just silently disappears
from the deployed site. Set it to the same OAuth Web client id the API has in
`Google__ClientId`, or leave it deliberately blank to disable the feature:

```bash
VITE_API_BASE_URL="$API_URL" \
VITE_GOOGLE_CLIENT_ID="${VITE_GOOGLE_CLIENT_ID:-}" \
  npm --prefix web run build
```

Run `npm --prefix web ci` first. It installs exactly what `package-lock.json` lists, where
`npm install` may pick newer versions that nobody has tested.

### staticwebapp.config.json

`web/public/staticwebapp.config.json` lives in `public/` so Vite copies it verbatim into `dist/`
(anything outside `public/` is never emitted). It does two jobs Static Web Apps cannot do without
it:

- **`navigationFallback`** rewrites unknown paths to `index.html`. Without it every deep link —
  `/widgets/<id>`, `/orders`, `/checkout` — returns 404, because SWA looks for a real file.
- **A Content-Security-Policy that permits Google sign-in, and no more of Google than that.** It allows
  the one script `https://accounts.google.com/gsi/client`, the stylesheet
  `https://accounts.google.com/gsi/style`, and the path `https://accounts.google.com/gsi/` for the
  button's frame (`frame-src`) and its calls (`connect-src`). Only `img-src` names whole hosts:
  `accounts.google.com`, and `*.googleusercontent.com` for avatars. Under a default policy Google
  sign-in fails silently. The bundled product illustrations are same-origin, so `img-src` needs no extra hosts for them.

`connect-src` ships with a `REPLACE_API_ORIGIN` placeholder — the browser must be allowed to call
the API, and its hostname isn't known until step 4. Substitute it into the built output:

```bash
sed -i "s|https://REPLACE_API_ORIGIN|$API_URL|" web/dist/staticwebapp.config.json
grep -o "connect-src[^;]*" web/dist/staticwebapp.config.json
```

The `grep` should echo your real API origin. If `REPLACE_API_ORIGIN` is still there, every API call
from the deployed SPA will be blocked by CSP.

```bash
TOKEN=$(az staticwebapp secrets list --name $SWA --resource-group $RG \
  --query "properties.apiKey" -o tsv)

SWA_CLI_DEPLOYMENT_TOKEN="$TOKEN" npx --yes @azure/static-web-apps-cli@2.1.0 deploy ./web/dist --env production
```

The token goes in the environment, not in an option, because other programs on the computer can read
a command line.

Only `web/dist` is uploaded — the built bundle, never the source tree.

Remember every `VITE_*` value is compiled into the JavaScript and is public. Never put a secret
there; `VITE_GOOGLE_CLIENT_ID` is a public client id and is safe.

---

## 9. Close the CORS loop

The API must name the SPA origin explicitly — no wildcards, because the app sends credentials.

```bash
SWA_URL="https://$(az staticwebapp show --name $SWA --resource-group $RG --query defaultHostname -o tsv)"

az webapp config appsettings set --name $APP --resource-group $RG --settings \
  Cors__AllowedOrigins="$SWA_URL" \
  App__BaseUrl="$SWA_URL"
```

`App__BaseUrl` is what password-reset emails build their links from; leaving it at localhost sends
customers to their own machine.

---

## Every configuration key the app reads

Taken from the source, not from memory — `grep` for `configuration["..."]`, `GetSection` and
`GetConnectionString` across `src/`. Anything absent falls back to the default shown.

| Key | Required? | Default if unset |
|---|---|---|
| `ConnectionStrings__WidgetWorks` | **Yes in Azure** | falls back to `Postgres__*`, i.e. `localhost` → app starts but `/health` returns 503 |
| `Postgres__Host` / `Port` / `Database` / `Username` / `Password` | no (Docker path) | `localhost` / `5432` / `widgetworks` / `widgetworks` / empty |
| `Jwt__SigningKey` | **Yes** | empty — startup throws (zero-length signing key) and the process exits: a real restart loop |
| `Jwt__Issuer` / `Audience` / `KeyId` / `AccessTokenMinutes` / `RefreshTokenDays` | no | `appsettings.json` |
| `Jwt__Keys` / `Jwt__ActiveKeyId` | only for key rotation | empty = single-key mode using `SigningKey` / `KeyId` |
| `Cors__AllowedOrigins` | **Yes** | `http://localhost:3000,http://localhost:5173` — so in Azure the SPA is blocked by the browser |
| `App__BaseUrl` | for email links | password-reset links point at localhost |
| `Payments__Provider` | no | `Mock` |
| `Payments__Mock__WebhookSecret` | no | empty = webhook needs no signature, so a visitor can settle their own demo order, or have it listed as paid too late. The mock provider moves no money |
| `Payments__Stripe__SecretKey` / `WebhookSecret` | only if provider is Stripe | empty |
| `Payments__Stripe__ApiBase` | no | `https://api.stripe.com` |
| `Email__Provider` | no | `Dev`: delivers nothing. In Development it writes the whole message to the log; anywhere else only the subject and a masked recipient |
| `Email__Host` / `Port` / `UseStartTls` / `Username` / `Password` / `FromAddress` / `FromName` | only if provider is Smtp | `localhost` / `587` / **`true`** / … |
| `Google__ClientId` | only for Google sign-in | empty = disabled server-side |
| `Google__JwksUri` | no | Google's public JWKS endpoint |
| `Seed__DemoAdminEmail` / `DemoManagerEmail` / `DemoCustomerEmail` | no | `appsettings.json` |
| `Seed__DemoAdminPassword` / `DemoManagerPassword` / `DemoCustomerPassword` | no | empty |
| `AccountSecurity` section | no | code defaults |
| `RateLimiting__TrustForwardedFor` / `TrustedProxyHops` | **`true` / `1` behind App Service** | `false` / `1` |
| `RateLimiting__Auth` / `Checkout` / `Lookup` | no | 20 / 8 / 10 requests per 60 s, per client |
| `RateLimiting__Account` / `Browse` / `CartAdd` / `Webhook` | no | 60 / 300 / 30 / 300 requests per 60 s, per client |
| `RateLimiting__Register` / `Password` | no | 20 / 60 requests per hour, per client |
| `RateLimiting__RegisterTotal` | no | 60 new accounts per hour, all clients together |
| `Reservations__Enabled` / `ExpireAfterMinutes` / `SweepIntervalMinutes` / `BatchSize` | no | `true` / `90` / `60` / `100` |
| `Reconciliation__Enabled` / `BatchSize` / `EscalateAfterHours` / `BusyIntervalSeconds` / `IdleIntervalMinutes` / `InterruptedAfterMinutes` | no | `true` / `25` / `4` / `60` / `30` / `6` |
| `Idempotency__RetentionHours` / `MaxKeyLength` / `StuckAfterMinutes` | no | `24` / `200` / `5` |
| `OrderReview__DuplicateWindowMinutes` / `Limit` | no | `10` / `100` |

Two of these stop a deployment dead: `Jwt__SigningKey` (startup throws, so App Service
restart-loops) and `Cors__AllowedOrigins` (the SPA cannot reach the API). A bad connection string
leaves the app up but returning 503 on `/health`.

## What ships in the deployment

Verified against a real `dotnet publish`:

- The **migrations are embedded resources inside `WidgetWorks.Infrastructure.dll`**, not loose
  files. There is no `Migrations/` folder to copy and none to forget.
- `appsettings.json` ships and is required for the non-secret defaults.
- `appsettings.Development.json`, `web.config` and the `.pdb` files also ship. The first two are
  inert on Linux. The `.pdb`s only add stack-trace detail; add `-p:DebugType=none` to the publish
  if you would rather not ship them.
- The SPA bundle is `index.html`, `assets/` and `staticwebapp.config.json` — the config only
  reaches `dist/` because it lives in `web/public/`.

## 10. Verify

```bash
curl -s "$API_URL/health"
curl -s "$API_URL/catalog/widgets?pageSize=3" | head -c 200
curl -s -o /dev/null -w "SPA %{http_code}\n" "$SWA_URL"
```

Confirm nothing leaked into the site root:

```bash
for p in .env appsettings.json src web .git; do
  printf "%-18s " "$p"
  curl -s -o /dev/null -w "%{http_code}\n" "$API_URL/$p"
done
```

Every one should be `404`. A `200` on any of them means the repository was deployed instead of the
publish output — redo step 7.

---

## Costs

| Resource | Tier | Cost |
|---|---|---|
| App Service plan | F1 Free | $0 |
| Static Web App | Free | $0 |
| Key Vault | Standard | ~$0 (per-transaction; references are cached) |
| PostgreSQL | Neon free | $0 |

F1 has no Always On, so the API sleeps and the first request after idle takes ~30s. Neon adds its
own wake on top. Both are inherent to free tiers.

Set a budget alert regardless — a Pay-As-You-Go subscription with the spending limit off has no
brake:

```bash
az consumption budget list --query "[].{name:name, amount:amount}" -o table
```

## Teardown

```bash
az group delete --name $RG --yes --no-wait
```

Purge protection keeps the vault recoverable (and its name reserved) for the retention window.
