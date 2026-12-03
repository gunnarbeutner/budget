# Seafile files and receipt mail

OpenBudget reads PortfolioPerformance files, booking documents and invoices from **Seafile** (`https://files.beutner.name`) and receipt mails from the
**Stalwart** mail server (`https://mail.beutner.name`, JMAP). For both, the server uses **one service account**;
owners share their libraries and Inboxes read-only with it, and the operator maps OpenBudget users to the shared
accounts. Users have no connect or grant step.

## Seafile

| Key (environment form) | Purpose |
| --- | --- |
| `Seafile:BaseUrl` (`Seafile__BaseUrl`) | `https://files.beutner.name` |
| `Seafile:Token` (`Seafile__Token`) | API token of the service account (`Authorization: Token …`; get one with `POST /api2/auth-token/`). |
| `Seafile:Accounts:<user name>` (`Seafile__Accounts__<user name>`) | The Seafile account whose libraries this OpenBudget user may link: its e-mail (`owner_contact_email`) or its internal id (`owner`, for SSO users `…@auth.local`), compared case-insensitively. |

Without base URL and token Seafile is hidden everywhere. A user sees and reads only libraries **owned by their mapped
account** and shared with the service account (`/api2/repos/`, `owner` or `owner_contact_email`), never another user's.

- **Owner:** in Seafile share the library (or a folder) read-only with the service account.
- **User:** Connections → *Seafile* shows the mapped account and the libraries shared with OpenBudget. Files are
  picked from there with one picker: booking details → **Attach document**, and for PortfolioPerformance the
  Portfolio Performance page → *Files on Seafile* → **Link a file**, pick the `.portfolio` file. A PP link is (library
  id, path); the file's id from `/api2/repos/{id}/file/detail/` is the content tag, so unchanged files are not
  downloaded. Checks run while the user has OpenBudget open (at most every 15 minutes) or on **Check now**.
- **Migration from OneDrive:** the `SeafileAndJmap` migration dropped the Microsoft connections (and their refresh
  tokens) and all OneDrive file links, which cannot be mapped. Each user links their file once again.

## Mail (JMAP)

| Key (environment form) | Purpose |
| --- | --- |
| `Mail:Jmap:Url` (`Mail__Jmap__Url`) | `https://mail.beutner.name` (https only; the session is read from `/jmap/session`, or give the session URL itself). The password is only ever sent to this host: an `apiUrl`, `downloadUrl` or redirect to another host or to http is refused. |
| `Mail:Jmap:Username` (`Mail__Jmap__Username`) | The service account, `services`. |
| `Mail:Jmap:Password` (`Mail__Jmap__Password`) | Its app password. |
| `Mail:Accounts:<user name>` (`Mail__Accounts__<user name>`) | The shared mailbox's account name as listed in the service account's JMAP session (Stalwart: the e-mail address, e.g. `gunnar@beutner.name`). Only shared accounts (`isPersonal: false`) with mail capability are used. |

- **Admin:** in Stalwart share each user's *Inbox* (and any folder mail rules file receipts into, e.g. *REWE*) read-only with `services`; it then appears as an extra account in
  the session.
- OpenBudget searches every shared folder except Trash and Junk (`Mailbox/get` roles, `inMailboxOtherThan`), asks for mails with attachments since the last read
  (minus three days; the first read takes the whole Inbox; a read that hits the 10 000-message cap does not move the
  window forward) whose subject matches a receipt mail (`Email/query`,
  `Email/get`), and downloads only the invoice / eBon PDFs through the session's download URL. Reads run in the
  background about every hour (outside the quiet hours) and on **Check mail now** on the connections page, which
  also shows the mailbox and the last error (e.g. "not shared").
- The `SeafileAndJmap` migration reset the read state, so the first read looks at the whole Inbox again; receipts
  already stored are not duplicated (they are matched by invoice number).

## Settings to remove

`OPENBUDGET_ONEDRIVE_CLIENT_ID`, `OPENBUDGET_ONEDRIVE_CLIENT_SECRET`, `OPENBUDGET_ONEDRIVE_TENANT` are no longer read.
