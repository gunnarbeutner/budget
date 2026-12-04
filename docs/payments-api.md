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
| `GET /accounts` | The accounts the user can pay from (see [Accounts shared through a project](#accounts-shared-through-a-project)). Each has `id`, `name`, `bank`, `ibanEnd`, `project` (a project the user sees it in, preferring a shared one, or `null`) and `shared` (`true` when it belongs to someone else). |
| `POST /matches` | Standing orders, scheduled transfers, transactions (any age if they are clearly for this invoice, otherwise 180 days) and own open or `unknown` payments that may already cover an invoice. It also searches accounts shared through projects, but only stored data. |
| `PUT /payments/{uuid}` | Creates and starts a payment: `202` if it's new, `200` if the request is the same. The same UUID never starts twice. It's `409 duplicate` only while the user has an open payment with the same IBAN, amount and purpose. `allowDuplicate` is required but does nothing. `instant` (optional, default `false`) sends it as ING's instant transfer. |
| `GET /payments/{uuid}` | The state, and whether to approve. It still returns the result after the details were deleted. See [What ING said](#what-ing-said). |
| `POST /payments/{uuid}/cancel` | Cancels it, but only before it's submitted (also while ING's name check waits for an answer). |
| `POST /payments/{uuid}/continue` | Goes on past ING's name warning (`nameCheck` is `noMatch`). `409 no_name_warning` when it doesn't wait there. |
| `POST /payments/{uuid}/name` | Chooses one of `nameOptions` (`{"option": 0}` or `1`) when ING asks which recipient name to use. `409 no_name_choice` when it doesn't ask (any more). |
| `GET /invoices` | The open invoices on every account the user can see. See [Invoices to pay](#invoices-to-pay). |
| `PUT /invoices/{fingerprint}` | Adds an invoice (`201`), or returns the one with this fingerprint on an account the user sees (`200`, unchanged). |
| `PUT /invoices/{fingerprint}/account` | Moves an open invoice to another account from `GET /accounts`. |
| `DELETE /invoices/{fingerprint}` | Dismisses an open invoice (`204`). |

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

## What ING said

A payment's answer has `instant` (as requested), `message` (a string or `null`) and `suggestedDate` (`yyyy-MM-dd` or `null`):

- **Reasons `nameCheck` and `rejected`** (state `failed`): ING's name warning after Next, or the approval declined in
  the app (see below). `message` is ING's notification.
- **Reason `refused`** (state `failed`): ING showed the transfer form again with fields marked invalid, so it wasn't
  submitted. `message` is what ING wrote next to those fields. `suggestedDate` is the last date (`dd.MM.yyyy`) in it
  that's after the requested one, such as the next working day.
- **On an unknown page after submitting** (an error page, or the approval page saying the approval was declined),
  `message` is the page's main visible text. The payment stays `unknown`, as before.

OpenBudget never reads ING's wording: it only passes the text on. It's single-spaced, cut to 300 characters, and IBANs
and the payment's recipient, amount, purpose and reference are replaced by `…`. It's stored encrypted, shown only to the
payment's owner, never logged, and deleted with the details.

## Accounts shared through a project

A user can also pay from an account that belongs to someone else (such as a joint account) when:

- they're an **Editor** of a project that the account is in (Viewers never can),
- the account is an open ING account in OpenBudget, and
- one of their own ING sign-ins sees the same IBAN as a current account, without being linked to it.

The payment then uses the user's own sign-in, which never syncs that account, so its bookings aren't imported twice.
The payment is the payer's: only they see it. After it's `accepted` or `unknown`, the refresh runs with the sign-in
that's linked to the account (the owner's), and only if background syncs are on and allowed for that sign-in.

## Invoices to pay

Invoices that Paperwork read and that aren't paid yet. `{fingerprint}` is the PDF's SHA-256 as 64 lower-case hex
characters (anything else is `404`). An invoice belongs to the account it will be paid from, and whoever can see that
account's transactions sees it, like the account's standing orders.

`GET /invoices` returns `{ "invoices": [ … ] }`, soonest due first. Each invoice, and the answer of the `PUT` requests:

```json
{ "fingerprint": "…", "accountId": "37", "accountName": "ING-DiBa-Girokonto (WP)", "project": "WP",
  "recipient": "…", "iban": "…", "amount": "130.13", "currency": "EUR", "purpose": "…", "invoiceNumber": "…" | null,
  "dueDate": "2026-12-18" | null, "file": { "libraryId": "…", "path": "/Rechnungen/x.pdf" } | null,
  "addedBy": "Lisa Hilbert", "createdAt": "…Z", "state": "open" | "paid" | "dismissed" }
```

- **`PUT /invoices/{fingerprint}`** takes `{ "accountId", "recipient", "iban", "amount", "currency": "EUR", "purpose",
  "invoiceNumber"?, "dueDate"?, "file"? }`. If an invoice with this fingerprint is on an account the user can see, it
  returns `200` with it and changes nothing. Otherwise `accountId` must be one of `GET /accounts`, the invoice is
  created, matched right away, and returned with `201`. The names, IBAN, amount and purpose are checked like a
  payment's. `invoiceNumber` has up to 140 characters, and `file` needs both `libraryId` and `path`.
- **`PUT /invoices/{fingerprint}/account`** takes `{ "accountId" }` from `GET /accounts`. The user must see the invoice's
  current account (`404` otherwise). It's `409 not_open` when the invoice isn't open, and `409 duplicate` when the
  other account already has the same PDF.
- **`DELETE /invoices/{fingerprint}`** dismisses it (`204`). Only the account's owner and Editors can (`403 forbidden`
  for Viewers). Dismissing again is `204`, a paid invoice is `409 not_open`, and `404` means there's no such invoice.

**Matching.** An invoice is `paid` as soon as a `likely` match of `POST /matches` is found, in the bookings, standing
orders and scheduled transfers of every account that the user who added it can see (open or `unknown` payments don't
count). It's checked when the invoice is added and after every bank sync. When a payment with the same IBAN, amount
and purpose is `accepted`, the open invoices the payer can see are paid too.

**The booking's PDF.** When OpenBudget knows which booking paid an invoice with a `file`, that booking links to the
PDF in Seafile (`{Seafile:BaseUrl}/lib/{libraryId}/file{path}`), in the booking list and its details, for whoever
sees the booking's account. A booking matched when paying it is linked right away. After a payment, a scheduled
transfer or a standing order, each bank sync looks for its booking for 60 days after it was paid, with the same
`likely` rules, from the day it was paid on. A booking links to one invoice, and an invoice to one booking. The link
stays when the invoice is deleted a year later, and goes with the booking. `GET /invoices` doesn't show it.

**Scheduled and cash flow.** Open invoices are listed under "Expected" in the Scheduled view of each project the
account is in, on their due date, or today without one. Whoever may edit the account's bookings can dismiss them
there ("Already paid"). The cash flow expects them on their due date, or tomorrow when it has passed or there's none,
but only on accounts that are Exclusive to the project, as invoices have no category.

**Stored data.** The recipient, IBAN, purpose, invoice number and file (also the booking's copy) are encrypted with `OPENBUDGET_SECRETS_KEY`;
the amount, due date and state aren't. Paid and dismissed invoices are kept for a year, so the same PDF isn't added
again, and then deleted.

## How a payment is never sent twice

- ING's **Next** button submits the transfer. OpenBudget saves `submitting` first and clicks it at most once. The same
  database check makes sure that a payment is either cancelled or submitted, not both.
- Before that, it reads back every value and the paying account's full IBAN. If the page doesn't show exactly one paying
  account, it stops.
- Afterwards, it only reads the page. If it isn't sure of the result, the payment becomes `unknown`, never `failed`.
  ING's pages for rejected and expired transfers haven't been seen, so these are `unknown` too.
- **ING's instant transfer is off unless the request has `"instant": true`.** Once a date is filled in, ING shows a
  ticked checkbox for it (`view:panel:form:instantpayment:instantpayment`). OpenBudget unticks it, or for `instant`
  leaves or makes it ticked, and reads it back. Without `instant` the form may have no checkbox. It stops before Next if
  the form has more than one checkbox or another one, if the checkbox can't be set, or if `instant` has none.
- **Two ways after Next.** An instant transfer goes to ING's approval page on apps.ing.de, as before. An ordinary one
  goes to ING's summary on the form's own address: no form fields, exactly one `buttons:next` ("Ausführen") with class
  `u-visuallyhidden`, no warning and no success. That's waiting for the approval in the app; OpenBudget never clicks
  Ausführen. After the approval, ING's page submits itself and shows a `section.notification--success` inside
  `.feedbackPanelSUCCESS`, which is read as accepted. All of this is read by structure, never by ING's words, and a
  `notification--info` (a note about funds) means nothing.
- **Declined in the app.** The summary's approval prompt is a `section.notification--smartsecure`. When the approval is
  declined, only its text changes. So if that text differs from the one first read, twice in a row and without a
  success, the payment is `failed` with reason `rejected` and the new text as `message`: the summary never submitted, so
  nothing was carried out. Not after the owner took the page over (they could have gone on themselves).
- **ING's name warning.** If the name doesn't match the IBAN's holder, ING shows a page after Next with no form fields,
  a `section.notification--warning`, and a *visible* `buttons:next` ("Trotzdem weiter") beside `buttons:previous`.
  Nothing was submitted. Read twice, the payment stays open as `needsUser` with reason `nameCheck`, `nameCheck` is
  `noMatch`, and the warning's text is `message` (without ING's "Warum sehe ich diesen Hinweis?" link). The owner
  decides: `POST /payments/{id}/continue` clicks "Trotzdem weiter" and goes on as usual (the approval in the app
  follows); `POST /payments/{id}/cancel` cancels it. Left unanswered until the browser closes, it's `failed` with
  reason `nameCheck`. Any page with a visible Next button after Next is never treated as waiting for the approval.
- **ING's choice of the name.** If the name only nearly matches, ING asks which one to use: the name it has for the
  IBAN, or the one entered ("Empfängername überprüfen"). It's recognised on either host by its structure: no text
  field and exactly two visible radio options (native or `role="radio"`, also in open shadow roots). Read twice, the
  payment stays open as `needsUser` with reason `nameCheck`, `nameCheck` is `near`, and `message` holds both options'
  texts, one per line, and as `nameOptions` (ING's order: the name on file first). The owner chooses with
  `POST /payments/{id}/name` and `{"option": 0}` or `1`: OpenBudget ticks that option and clicks ING's one
  `buttons:next` ("Auswahl übernehmen"), then goes on as usual (`submitting`, the summary, the approval in the app).
  Only once, and only while the page still shows the same two options; otherwise `409 no_name_choice`. If the page
  stays, the payment needs its owner (`pageChanged`). The owner can also take the page over and choose there.
- **A refused form is the one exception to `unknown`.** If, right after Next, the form is still there (the same
  address, with all six fields) and ING marked fields invalid, the transfer wasn't submitted, so the payment is
  `failed` with reason `refused`. That's certain because: the form had no marked field just before the click (it
  would have stopped then, also as `refused`, without clicking); nobody else had the page yet; the same marks are read
  twice, on the loaded form; and a form that ING shows again with errors is one it didn't accept. Every other page after
  Next, or a form without marks, is read as before, and ends `unknown` if nothing better is known.
- A field counts as marked when it has `aria-invalid="true"`, or it or an element between it and its form has a class
  ending in `error` or `invalid` (such as `has-error` or `…--error`). This is one place in the code
  (`IngTransferPage.FieldErrorJs`). ING marks a refused date with `aria-invalid="true"` and `aria-describedby` pointing
  to a `small.form-group__error` with the text, inside a `div.form-group--has-error` row (seen by hand on 2 December
  2026).
- It says to approve only if the summary and the name both match. The purpose may be missing from the summary if
  OpenBudget checked it in the form. If the user submitted the form, the summary must show it.
- On ING's summary for an ordinary transfer, the name check is the `ing-notification-inline` in the recipient's row: it
  counts only if it's the page's only one and its `type` is `success` (never its words). None, two, or another type
  means not to approve. The summary's values are compared by its text: it must contain the recipient, IBAN, amount and
  date (the confirmation: the amount and date). Otherwise it's unclear, and after a while OpenBudget says not to approve.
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
details, text from pages (also not ING's messages, which only the payment's owner gets through the API), full addresses, tokens or sign-in details.

## Limits

- Only scheduled transfers in euros are supported, as ordinary or (with `instant`) instant transfers.
- OpenBudget doesn't read ING's list of scheduled transfers or its Details page. `transferType` is always `null`.
- Only a full name match is recognised. Everything else is `unclear`, and OpenBudget says not to approve.
- **The IBAN header on the form hasn't been checked with a real transfer.** Neither have the amount and date formats.
  If they're different, OpenBudget stops before submitting.
