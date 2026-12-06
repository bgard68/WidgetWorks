---
name: verify
description: Run every gate CI runs, in the cheapest-first order, and report what passed, what failed, and what could not be checked. Use before claiming work is finished, before opening a PR, and whenever asked whether something is done or working.
---

# Verify

CI is the authority on whether a change is finished. This runs the same gates locally so a PR is
not the first place a problem shows up.

**Two of these never run during ordinary development**, which is exactly why they belong here.
`dotnet format --verify-no-changes` and `tsc -b` have each broken a PR that looked complete:
formatting because nothing reformats on save, and `tsc -b` because it follows project references
into the test files while an editor's checker does not.

## Before starting

Postgres must be running, or the integration and API suites fail instantly with a connection error
rather than a test failure — ~260 tests that look broken and are not:

```bash
docker compose up -d db
```

If Docker is unavailable, say so up front and report those suites as **not run**. A skipped suite
is not a passing suite.

## The gates, cheapest first

Stop at the first failure, fix it, then start again from the top — a formatting fix can change what
later gates see.

| # | Gate | Command | Passes when |
|---|---|---|---|
| 1 | Formatting | `dotnet format --verify-no-changes --no-restore` | exit 0, no output |
| 2 | Release build | `dotnet build -c Release -warnaserror --nologo -v q` | no errors; **warnings fail CI** |
| 3 | Backend tests | `dotnet test --nologo -v q` | all three projects report `Passed!` |
| 4 | Backend coverage | `./scripts/check-coverage.sh ./TestResults 95` | line coverage ≥ 95% |
| 5 | Frontend types | `cd web && npx tsc -b` | exit 0 |
| 6 | Frontend tests | `cd web && npx vitest run --coverage` | all pass, **no `ERROR:` threshold lines** |

Gate 4 needs a coverage run to read, so if you are doing a full pass use the CI form for 3 and 4:

```bash
rm -rf ./TestResults
dotnet build -c Release -warnaserror --nologo -v q
WIDGETWORKS_TEST_DB="Host=localhost;Port=5432;Database=postgres;Username=widgetworks;Password=replace-me-locally" \
  dotnet test --no-build -c Release --collect:"XPlat Code Coverage" \
  --settings coverlet.runsettings --results-directory ./TestResults --nologo -v q
./scripts/check-coverage.sh ./TestResults 95
```

Frontend coverage thresholds are **100% on all four floors**. Vitest prints `ERROR: Coverage for …
does not meet global threshold` and still exits in a way that is easy to miss — grep for `ERROR`
rather than trusting a glance at the summary.

## Reporting

Give the user a short table: each gate, pass or fail, and the real numbers (test counts, coverage
percentages). Then state plainly anything that was **not** run and why.

Never report "all tests pass" when a suite did not execute. The failure mode this exists to prevent
is a green-looking summary that quietly omits ~260 tests because the database was down.

## Not covered here

`/verify` does not run CodeQL, gitleaks, or dependency review — those run only in CI. A clean local
run means the gates you can check are green, not that the PR will be.
