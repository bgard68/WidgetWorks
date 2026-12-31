[← Handbook index](README.md) · [Project README](../../README.md)

# 11. Known gaps

Small problems that are known and not fixed yet. [Chapter 8](08-bugs-and-lessons.md) covers the ones that
are. Features left out on purpose are in the [scope decisions](../architecture/03-scope-decisions.md).

Each was confirmed by reading the code on December 30, 2026, not by making it happen. None can charge a
customer twice. The possible fixes have not been tried. When one is fixed, move it to chapter 8 with the
test that guards it.

## Orders, stock and carts

### An item added while the order is being paid is lost

- **What happens:** the cart is deleted when its order is paid, when the payment will be settled later, or
  when it is left unconfirmed. Anything added to that cart while the payment is being taken, from a second
  tab for example, goes with it. The shopper is not charged for it and has to add it again.
- **Where:** `OrderRows.TakingTheCart` and `CheckoutHandler` delete the whole cart. Adding to a cart does not
  check whether an order is being paid from it.
- **Possible fix:** refuse changes to a cart that has a live order. Keeping only the lines that the order does
  not hold is not enough: a paid order still counts as the cart's live order, so checkout would refuse
  what was left.

### A stock change that does nothing is not noticed

- **What happens:** shipping, cancelling, a full refund and a failed payment each change the stock counts. An
  update that would take a count below zero changes nothing, but the order still moves on. The counts would
  then be wrong with nothing in the log. That takes counts that are already wrong, and no way for them to
  become wrong is known.
- **Where:** `OrderRepository` ignores how many rows `ShipSql` and `ReleaseSql` changed.
- **Possible fix:** log an error that names the order and the widget. Refusing the whole change would be
  worse for a failed payment, because the order could then never be closed.

### Signing in can collide with the payment check

- **What happens:** signing in merges the guest cart into the shopper's own, and locks both. The background
  check for interrupted payments can delete the same two carts in the opposite order. PostgreSQL then stops
  one of the two. If it is the check, its next run does the work. If it is the merge, the shopper is still
  signed in, and the check deletes both carts, as it would have done anyway. Both carts need an interrupted
  payment at that moment, so this is very unlikely.
- **Where:** `CartRepository.TryMergeAsync` and `PaymentFollowUpRepository.MarkInterruptedUnconfirmedAsync`.
- **Possible fix:** after updating the orders, make the check lock their carts in the same order as the
  merge, guest carts first.

## Accounts

### A two-factor reset can clash with setting it up

- **What happens:** two-factor is switched off first, and its secret and recovery codes are deleted just
  after. If the customer finishes setting it up between those steps, what they just set up is deleted too.
  Two-factor is then on with nothing that can pass it, until an administrator
  [resets it](09-runbook.md#a-customer-who-has-lost-their-second-factor) again or the customer links a Google
  account with the same address. The likelier case is a reset when two-factor was already off, because that
  does not sign the customer out.
- **Where:** `DisableTwoFactorHandler`, which makes the three changes separately. The customer's own "turn
  off" uses it too.
- **Possible fix:** make each delete lock the user's row and do nothing when two-factor is on, as
  `UpsertPendingSecretAsync` already does.

## The website

### "Name saved." stays while a newer name is typed

- **What happens:** the message stays beside text that has not been saved yet.
- **Where:** `NameSection` in `AccountSecurityPage.tsx` clears it only on the next save.
- **Possible fix:** clear it when the field changes. Text typed while a save is running would still get the
  message, and a test expects that today.

### The menus can show the old name

- **What happens:** the menu in the header keeps the old name after a new one is saved, until the page is
  reloaded. The account page's side menu does show the new one, but goes back to the old name if two-factor
  was being turned off at the same time. The new name is stored correctly in both cases.
- **Where:** `AccountMenu.tsx` asks for the name once per sign-in. `onTurnedOff` in `AccountSecurityPage.tsx`
  copies the profile as it was when the request started.
- **Possible fix:** tell the header when a name is saved, and build the side menu's change from the current
  profile.

### Account messages may not be read aloud

- **What happens:** a screen reader probably does not announce the results of saving a name, changing a
  password or signing out other devices. This has not been tried with one.
- **Where:** those messages in `AccountSecurityPage.tsx` have no `role`. The two-factor ones next to them do.
- **Possible fix:** `role="status"` for success and `role="alert"` for errors.

### The search box can undo the first letters typed

- **What happens:** text typed in the instant after the site first loads can be replaced. This is the same
  cause as entry 94 in [chapter 8](08-bugs-and-lessons.md).
- **Where:** the effect in `Layout.tsx` that copies the search in the address into the box. It is also what
  updates the box when the address changes, so it cannot simply be removed.
- **Possible fix:** copy only when the search differs from the one copied last.

## Comments in the code

### Three comments describe checkout as it used to be

- **What is wrong:** they say or suggest that nothing stops a second order when a checkout has no
  `Idempotency-Key`. Since entry 88 a second order for the same cart is refused, with or without a key,
  unless the first one's payment failed ([payments](05-payments.md)). What a caller without a key still
  misses is getting the first order's answer back.
- **Where:** `CheckoutEndpoints.cs`, `IdempotentCheckout.cs` and `CheckoutIdempotencyLoadTests.cs`.
- **Possible fix:** correct the two in `src` with the next API change, because on their own they would
  redeploy the API for nothing. The one in the test can be corrected at any time.
