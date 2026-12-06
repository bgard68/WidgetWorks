# WidgetWorks

An end-to-end widget store, built as a portfolio piece. ASP.NET Core minimal API + Dapper over
PostgreSQL, React + TypeScript SPA, deployed free on Azure App Service F1 + Static Web Apps with
Neon as the database. The target framework is set once in `Directory.Build.props` — read it there
rather than repeating a version here, because Dependabot moves it and a number written into prose
goes stale silently. `README.md` covers setup; `docs/handbook/` explains how it works and
`docs/handbook/08-bugs-and-lessons.md` records what went wrong and why.

This file is only the things you cannot work out from the code.

## Before claiming something works

Two different questions, two different places:

- **"Will CI go green?"** → run `/gates`. Two of those checks never run during ordinary local
  development and fail in CI instead — `dotnet format --verify-no-changes` and `npx tsc -b`. They
  have each broken a PR that looked finished.
- **"Does it actually work?"** → run the app. `.claude/skills/verify/SKILL.md` has the launch
  recipes, ports, demo sign-ins and the flows worth driving. Note the trap recorded there: the SPA
  defaults to `http://localhost:5080`, so a Vite dev server started on its own renders static pages
  perfectly while every API call goes nowhere.

Passing the gates is not evidence a feature works. Say which of the two you did.

## Hard constraints

**Never write the names Walmart, Amazon or Verizon.** Not in code, comments, naming, docs, commit
messages, or PR text. The UX notes that once cited them say **Company A** (a general marketplace),
**Company B** (a big-box retailer) and **Company C** (a telecoms provider). This repo was rebuilt
from scratch to remove them, so reintroducing one undoes real work. The sole exception is
"Amazon SES" where it appears in a factual list of SMTP providers.

**Never delete the demo orders**, locally or in Neon. They are what make `/orders`, the admin list
and the tracking screens show anything; an empty database makes the demo look broken rather than
clean.

**The database is billed by the minute it is awake.** Neon suspends when idle and the free plan is
100 compute-hours per project. Anything on a timer wakes it: a one-minute poll would hold it open
permanently and consume the allowance. New background work rides the existing
`ReservationSweeper` tick or is driven by `IReconciliationSignal` — never its own fast timer. See
`docs/handbook/` and `SweepIntervalMinutes` in `appsettings.json`.

**Do not propose moving to Azure SQL.** It is SQL Server, this is Postgres, and the port would be
a rewrite for no gain.

## Decisions that look like omissions

- **Dapper with hand-written SQL, no EF Core.** Repositories keep separate column lists for
  select, insert and update, and the lists can disagree silently — Dapper ignores a property with
  no matching parameter, so a column missing from an insert stores the default and throws nothing.
  This has happened twice. `ColumnCoverageTests` guards it by reflecting over entity properties;
  if you add a column, that test is what tells you the SQL missed it.
- **No MediatR.** Handlers are plain classes resolved directly by the endpoints. They do not share
  an interface because several background handlers take no command at all.
- **`Result` / `Result<T>`, not exceptions,** for expected business failures.
- **One session issuer.** Every path that finishes authenticating someone goes through
  `ISessionIssuer`. Refresh *rotation* deliberately stays in `RefreshHandler` — it is a decision
  about an existing session, not the creation of a new one.
- **Email stops at a dev sender in production** (`Email__Provider=Dev`). Notifications are logged,
  not delivered. Deliberate; revisit only alongside configuring real SMTP.

## Tests are the specification

Never weaken, skip or delete a test to make a run pass — fix the code. If a test genuinely no
longer applies, say so and ask before changing it. New tests and stronger assertions are always
fine. Frontend coverage thresholds are 100% on all four floors and are not to be lowered; genuinely
unreachable branches are excluded at the site with a stated reason.

## Line endings

This repo is CRLF for C# and most files. Prefer `Edit` over whole-file rewrites, and never use
`sed -i` on a tracked file — it silently converts the file to LF and turns a three-line change into
a whole-file diff.
