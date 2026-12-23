# ADR-023 — Transactional email

**Status:** Accepted
**Date:** August 7, 2026
**Context:** Phase 5 sends real transactional email (order received, shipped, cancelled; later
password reset and registration confirmation). We need real delivery without committing any secret and
without requiring a mail server for local runs or CI.

## Decision

`IEmailSender` is the seam. Two implementations, selected by `Email:Provider`:

- **`SmtpEmailSender`** — real delivery via `System.Net.Mail` against any SMTP host (SendGrid,
  Mailgun, Postmark, or a local Mailpit/MailHog catcher). Host, port, and credentials come
  only from configuration / `dotnet user-secrets` / deploy env — never the repo. Sends multipart
  (HTML + plain text).
- **`DevEmailSender`** (default) — writes the message to stdout so it's visible in the app log with no
  mail server. Used for local runs and CI.

Sending is **best-effort** at the call sites: a notification failure never rolls back a paid order or a
status transition.

## Amendment — December 22, 2026

**`DevEmailSender` is now used only in the Development environment.** Everywhere else, the `Dev` provider
means a third implementation, `RedactedEmailSender`. It logs the subject and a masked recipient, never
the body.

The original decision did not say what the default does outside Development. An email can hold private
text, so it does not belong in a log that is kept. An environment that is not known to be Development counts as production.

Failed SMTP sends now log the type of error and its status code, not its text, because mail servers
repeat addresses in it. See [bug 67](../handbook/08-bugs-and-lessons.md).

## Production upgrade

`System.Net.Mail` is sufficient here and dependency-free. For production, swap `SmtpEmailSender` for a
**MailKit**-based implementation (better STARTTLS/OAuth support and modern SMTP handling) — same
`IEmailSender` seam, no change to callers — or point `Email:Provider=Smtp` at a provider's SMTP
relay / API. Templates live in `EmailTemplates`; a templating engine or provider-hosted templates can
replace them without touching handlers.
