---
name: gates
description: Run every check CI runs — format, Release build, backend and frontend tests, coverage floors, TypeScript project build — in cheapest-first order, and report what passed, what failed, and what could not be run. Use before opening a PR or when asked whether a change is ready to push.
---

# Gates

Everything CI will check, run locally so a pull request is not the first place a problem appears.

This answers **"will CI go green?"** — a different question from **"does the change actually
work?"**, which needs the app running. For that, see `.claude/skills/verify/SKILL.md` for how to
launch and drive it. Passing every gate here is not evidence that a feature works; it is evidence
that nothing is obviously broken.

**Two of these never run during ordinary development**, which is the reason this exists.
`dotnet format --verify-no-changes` and `tsc -b` have each broken a PR that looked finished —
nothing reformats on save, and an editor's type checker does not follow project references into
the test files the way `tsc -b` does.

## Before starting

Postgres must be up, or the integration and API suites fail instantly with a connection error
rather than a test failure — ~260 tests that look catastrophic and are not:

```bash
docker compose up -d db
```

If Docker is unavailable, say so **before** running anything and report those suites as **not
run**. A skipped suite is not a passing suite.

## The gates, cheapest first

Stop at the first failure, fix it, then restart from the top — a formatting fix changes what later
gates see.

| # | Gate | Command | Passes when |
|---|---|---|---|
| 1 | Formatting | `dotnet format --verify-no-changes --no-restore` | exit 0, no output |
| 2 | Release build | `dotnet build -c Release -warnaserror --nologo -v q` | no errors; **warnings fail CI** |
| 3 | Backend tests | `dotnet test --nologo -v q` | all three projects report `Passed!` |
| 4 | Backend coverage | `./scripts/check-coverage.sh ./TestResults 95` | line coverage ≥ 95% |
| 5 | Frontend types | `cd web && npx tsc -b` | exit 0 |
| 6 | Frontend tests | `cd web && npx vitest run --coverage` | all pass, **no `ERROR:` threshold lines** |

Gate 4 needs a coverage run to read, so for a full pass use the CI form of 3 and 4 together:

```bash
rm -rf ./TestResults
dotnet build -c Release -warnaserror --nologo -v q
WIDGETWORKS_TEST_DB="Host=localhost;Port=5432;Database=postgres;Username=widgetworks;Password=replace-me-locally" \
  dotnet test --no-build -c Release --collect:"XPlat Code Coverage" \
  --settings coverlet.runsettings --results-directory ./TestResults --nologo -v q
./scripts/check-coverage.sh ./TestResults 95
```

Frontend coverage is **100% on all four floors**. Vitest prints `ERROR: Coverage for … does not
meet global threshold` in a way that is easy to skim past — grep for `ERROR` rather than trusting
the summary line.

## Measuring exit codes

Read the exit code of the command itself, not of a pipeline you wrapped it in. `npx tsc -b | grep
-v notice; echo $?` reports **grep's** status and will claim a clean build failed. Redirect to a
file and check `$?` immediately, or test the command bare.

## Reporting

A short table: each gate, pass or fail, with the real numbers — test counts and coverage
percentages, not "all green". Then state plainly anything that was **not** run and why.

Never report "all tests pass" when a suite did not execute. The failure this exists to prevent is a
green-looking summary that quietly omits ~260 tests because the database was down.

## Not covered

CodeQL, gitleaks and dependency review run only in CI. A clean local pass means the gates you can
check are green — not that the PR will be.
