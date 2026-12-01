# Payments API

A JSON API under `/api/payments/v1/` that creates **scheduled SEPA transfers from ING (Germany)**. It's used by
Paperwork, a Mac app. OpenBudget signs in to ING's website, fills in the transfer, checks it and submits it. The user
always approves it in ING's app. It's off by default and separate from the read-only [MCP API](mcp-api.md): each one
refuses the other's tokens.

## Configuration

| Key (environment form) | Default | Purpose |
| --- | --- | --- |
| `PaymentsApi:Enabled` (`PaymentsApi__Enabled`) | `false` | Turns the API on. While it's off, every path under `/api/payments` answers 404. |
| `PaymentsApi:Oidc:Audiences` (`PaymentsApi__Oidc__Audiences`) | — | Accepted token audiences, separated by commas. None of them may be in `McpApi:Oidc:Audiences`. |
| `PaymentsApi:Oidc:RequiredScope` (`PaymentsApi__Oidc__RequiredScope`) | `payments.create` | The scope every token needs. It can't be empty. |
| `PaymentsApi:AllowedClientId` (`PaymentsApi__AllowedClientId`) | — | The only client whose tokens are accepted (`azp` or `client_id`). |
| `PaymentsApi:PublicUrl` (`PaymentsApi__PublicUrl`) | — | OpenBudget's address, such as `https://budget.example.org`. It's used for links to payments. |

It also needs `Auth:Oidc:Authority` (see [oidc-signin.md](oidc-signin.md)). The app doesn't start if the API is on and
a setting is missing, or if both APIs share an audience. Payments also need:

- the [browser sidecar](browser-sidecar.md)
- `OPENBUDGET_SECRETS_KEY`
- an ING connection with saved sign-in details and a linked, open current account
- an OpenBudget user linked to their Pocket ID account

OpenBudget doesn't have to be open in a browser unless ING's website needs the user.

## Pocket ID

1. Create an API for OpenBudget payments. Its identifier is the audience. Don't reuse the MCP API's audience.
2. Add the permission (scope) `payments.create` to it.
3. Create a public client with PKCE for Paperwork, with Paperwork's callback address. Allow it to request this scope for
   this API, and limit it to the users who may pay.
4. Put the API's identifier in `PaymentsApi__Oidc__Audiences` and the client's ID in `PaymentsApi__AllowedClientId`.

The access token must be a JWT with this audience in `aud`, the scope in `scope` or `scp`, and the client in `azp` or
`client_id`. **Check a real token first.** Tokens for another API, ID tokens, `obk_` tokens and login cookies are
refused.

## Requests

| Request | What it does |
| --- | --- |
| `GET /accounts` | The user's own accounts that can pay, and the limit. Accounts shared through projects can't pay. |
| `POST /matches` | Standing orders, scheduled transfers, transactions (any age if they are clearly for this invoice, otherwise 180 days) and own open or `unknown` payments that may already cover an invoice. It also searches accounts shared through projects, but only stored data. |
| `PUT /payments/{uuid}` | Creates and starts a payment: `202` if it's new, `200` if the request is the same. The same UUID never starts twice. It's `409 duplicate` only while the user has an open payment with the same IBAN, amount and purpose. `allowDuplicate` is required but does nothing. |
| `GET /payments/{uuid}` | The state, and whether to approve. It still returns the result after the details were deleted. |
| `POST /payments/{uuid}/cancel` | Cancels it, but only before it's submitted. |

Errors look like `{ "error": { "code", "message", "field", "existingId", "existingState" } }`.

Names and purposes are used exactly as sent. They may contain letters (including `ÄÖÜäöüß`), digits, spaces and
`/ ? : ( ) . , ' + - & * $ %`. Spaces at the start or end, and double spaces, are refused. Names can have up to 70
characters, and purposes up to 140.

In `/matches`, a transaction is only `likely` if its purpose matches too. If the request has `ReNr.`, only the invoice
number after it is compared. A customer number (`KdNr.`) alone never counts.

`standingOrdersAsOf` and `scheduledTransfersAsOf` say when the regular sync last read each kind over
FinTS (HKCDB and HKCSB), even if it was empty. `null` means that they aren't known. Orders read from ING's website don't
change these times. After a payment is `accepted` or `unknown`, the regular background sync refreshes its account
once, if background syncs are on and allowed for that login. Otherwise, the next regular sync does it.

## How a payment is never sent twice

- ING's **Next** button submits the transfer. OpenBudget saves `submitting` first and clicks it at most once. The same
  database check makes sure that a payment is either cancelled or submitted, not both.
- Before that, it reads back every value and the paying account's full IBAN. If the page doesn't show exactly one paying
  account, it stops.
- Afterwards, it only reads the page. If it isn't sure of the result, the payment becomes `unknown`, never `failed`.
  ING's pages for rejected and expired transfers haven't been seen, so these are `unknown` too.
- It says to approve only if the summary and the name both match. The purpose may be missing from the summary if
  OpenBudget checked it in the form. If the user submitted the form, the summary must show it.
- After a restart, nothing continues. Payments that may have been submitted become `unknown`, and others become
  `failed`.
- A payment uses the same lock as its login's syncs.

## The payment page

`/payments/{uuid}` shows a payment to its owner. `/payments` lists them all.

- **If ING's sign-in needs the user,** they can do it there. Once they've signed in, they lose control of the page and
  OpenBudget continues. If they open a transfer page, another site or another tab instead, OpenBudget closes the browser
  and the payment becomes `unknown`.
- **If OpenBudget stops, or says not to approve,** the owner can open ING's page. Before showing it, OpenBudget saves
  that the transfer may have been submitted. It then only reads the page. The browser closes after about 15 minutes.
- **If a payment is `unknown`,** it isn't certain whether it was sent. If it was, the next sync should show it under
  Scheduled. The same invoice can be paid again with a new UUID, but OpenBudget never does that by itself.
- **About 10 minutes after a payment ends** (including `unknown`), it disappears from the list, and its recipient, IBAN,
  amount, purpose and account links are deleted. The UUID, owner, a hash of the details, the reference, date and result
  stay. The same request returns that result and never pays again, `GET` still works for the owner, and the payment's
  page shows only the result. Open payments are never cleaned up.

## Stored data and logs

The recipient, IBAN, amount and purpose are encrypted with `OPENBUDGET_SECRETS_KEY`. Hashes of them also use this key.
If the key changes while a payment is open, new ones are refused with `503`.

Logs contain the payment's ID, its step, fixed page names, the host and numbers of elements. They never contain payment
details, text from pages, full addresses, tokens or sign-in details.

## Limits

- Only scheduled transfers in euros are supported. ING may send them as instant transfers.
- OpenBudget doesn't read ING's list of scheduled transfers or its Details page. `transferType` is always `null`.
- Only a full name match is recognised. Everything else is `unclear`, and OpenBudget says not to approve.
- **The IBAN header on the form hasn't been checked with a real transfer.** Neither have the amount and date formats.
  If they're different, OpenBudget stops before submitting.
