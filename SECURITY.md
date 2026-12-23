# Security Policy

WidgetWorks is a portfolio showcase, but it is built to a production security
posture. This document states what we protect and how.

## Reporting a vulnerability

Please open a private security advisory via the repository's **Security → Report
a vulnerability** tab, or email the maintainer. Do not open a public issue for
security reports.

## Secrets policy — nothing sensitive in git

No secrets, tokens, keys, connection strings, cloud exports, logs, or AI/agent
artifacts are committed to this repository. This is enforced at three layers:

1. **Pre-commit** (`.pre-commit-config.yaml`) — gitleaks + `detect-private-key`
   + a forbidden-artifact guard run before a commit is created.
2. **CI** — a gitleaks gate (`secret-scan.yml`) fails on any leaked secret, in any file,
   README and docs included; `dependency-review.yml` fails a pull request that adds a package
   with a known vulnerability of moderate severity or higher.
3. **`.gitignore` + `.gitleaks.toml`** — env files, keys/certs, `.claude/` and
   other agent artifacts, logs, and Azure/IaC **exports** are ignored and
   scanned for.

### The one sanctioned exception: demo seed accounts

The seeded **demo admin** (`admin@widgetworks.demo`), **demo manager**
(`manager@widgetworks.demo`) and **demo customer** (`demo@widgetworks.demo`) use
documented, throwaway credentials so reviewers can
log in. These are intentionally public, are the only "credentials" in the repo,
and are allowlisted in `.gitleaks.toml`.

They also work on the **public hosted demo**, so treat anything entered there as
visible to strangers: whoever signs in as the manager or administrator can read
every order and edit the catalog. What limits the damage — the accounts, showcase
orders and seeded widgets that cannot be removed, and the masking of shoppers'
email addresses — is described in
[Protecting the demo](docs/handbook/06-database.md#protecting-the-demo).

## Where real secrets live

- **Local dev:** `dotnet user-secrets` and a git-ignored `.env` (copy from
  `.env.example`).
- **CI/CD:** GitHub Actions **secrets**. Deploys run in the `production`
  **Environment**; who may deploy is set in GitHub. The API deploy signs in to
  Azure via **OIDC/workload-identity federation**, so no Azure password is
  stored. The web deploy uses a stored Static Web Apps deployment token, which
  can be replaced at any time.
- **Azure infrastructure:** pulled dynamically by `scripts/get-azure-infra.sh`
  at runtime; its exports are written to the git-ignored `infra/exports/`.

## Automated security tooling

- **CodeQL** (`.github/workflows/codeql.yml`) — `security-extended` queries for
  C# and TypeScript on push, PR, and weekly schedule.
- **Dependabot** (`.github/dependabot.yml`) — version + security updates for
  NuGet, npm, GitHub Actions, and Docker.
- **Secret scanning** — gitleaks in pre-commit and CI. Enable GitHub's native
  **secret scanning + push protection** in repo settings as an additional net.

## Application security highlights

Short-lived JWT access tokens with rotating refresh tokens and reuse detection;
a per-user security stamp for instant "secure my account" invalidation; TOTP
2FA with recovery codes; Google OIDC sign-in that issues our own tokens; account
lockout and auth rate limiting; parameterized SQL (Dapper) throughout; an
immutable seeded admin. See `docs/` for the full design.
