# Single sign-on (OpenID Connect)

OpenBudget can offer **single sign-on** with a generic OpenID Connect provider (authorization code flow with PKCE,
response mode `query`) next to password and passkey sign-in, which are unchanged. In production the provider is
[Pocket ID](https://pocket-id.org) at `https://id.beutner.name`. The sign-in asks only for `openid profile`.

A provider account signs in only when it is **linked** to an OpenBudget user. A sign-in never creates a user and
never links by e-mail address; an unlinked account sees "not linked" on the login page. A link is identified by the
provider's **issuer** and the account's **subject** (`sub`); for Pocket ID the `sub` is the user's id (a UUID, shown
on the user's page in the Pocket ID admin UI).

These settings are separate from Seafile and the mail server (docs/seafile-and-mail.md).

## Configuration

| Key (environment form) | Default | Purpose |
| --- | --- | --- |
| `Auth:Oidc:Enabled` (`Auth__Oidc__Enabled`) | `false` | Shows the sign-in button and the *Single sign-on* section on the Account page. |
| `Auth:Oidc:Authority` (`Auth__Oidc__Authority`) | — | The issuer URL, e.g. `https://id.beutner.name`. Metadata comes from `<authority>/.well-known/openid-configuration`; the token's `iss` must equal it (a trailing slash is ignored). At most 64 characters. |
| `Auth:Oidc:ClientId` (`Auth__Oidc__ClientId`) | — | The OIDC client's id at the provider. |
| `Auth:Oidc:ClientSecret` (`Auth__Oidc__ClientSecret`) | — | The client's secret (confidential client). |
| `Auth:Oidc:DisplayName` (`Auth__Oidc__DisplayName`) | `Pocket ID` | The provider's name on the button and the Account page ("Sign in with Pocket ID"). |
| `Auth:Oidc:Links:<sub>` (`Auth__Oidc__Links__<sub>`) | — | Operator links: subject → OpenBudget user name, at the configured issuer. Applied at every start; adds missing links, never moves an existing link to another user, logs (and skips) unknown user names. |
| `Auth:LocalLogin:Enabled` (`Auth__LocalLogin__Enabled`) | `true` | `false` turns off password and passkey sign-in: see below. |

The app refuses to start when sign-in is enabled without authority, client id and secret, or when a link has an
empty subject or user name (subjects are opaque strings, up to 64 characters; no particular format is required).

Example:

```bash
Auth__Oidc__Enabled=true
Auth__Oidc__Authority=https://id.beutner.name
Auth__Oidc__ClientId=<client id from Pocket ID>
Auth__Oidc__ClientSecret=<client secret from Pocket ID>
Auth__Oidc__DisplayName=Pocket ID
Auth__Oidc__Links__<gunnar's Pocket ID user id>=gunnar
Auth__Oidc__Links__<lisa's Pocket ID user id>=lisa
```

## Pocket ID client

In Pocket ID → *OIDC Clients* → *Add OIDC Client*:

- **Callback URL:** `https://budget.beutner.name/signin-oidc`
- Leave *Public client* off (OpenBudget sends the client secret) and *PKCE* on or off — OpenBudget always uses PKCE.
- Copy the client id and secret into `Auth__Oidc__ClientId` / `Auth__Oidc__ClientSecret`.
- Optionally restrict the client to a user group.

## SSO-only sign-in

With `Auth:LocalLogin:Enabled=false` (requires `Auth:Oidc:Enabled=true`, else the app refuses to start):

- The login page goes straight to the provider; it stays visible only to show a "not linked" or "failed" outcome,
  and then offers just the single sign-on button.
- Password sign-in, the passkey sign-in handlers, password change and passkey registration/removal are refused on
  the server (404), not only hidden. There is no web password reset. `users add` / `users set-password` (CLI) still
  work for operators, but a password gives no way in; a user needs a link.
- Existing sessions stay valid until they expire. API tokens (`obk_…`) and MCP OIDC tokens are unaffected. Linking
  and unlinking stay, except that a user's last link can't be unlinked.

**Recovery** (provider down or misconfigured): set `Auth__LocalLogin__Enabled=true` (or remove it) and redeploy;
password and passkey sign-in are back at once (nothing was deleted). `users set-password <name>` resets a forgotten
password.

## Linking

- **User:** Account page → *Single sign-on* → **Link … account** runs the sign-in and stores the issuer and subject
  for the signed-in user; **Unlink** removes it. An account already linked to another user is refused.
- **Operator:** `Auth:Oidc:Links` (above).

Links live in the table `external_logins` (provider `oidc`; column `TenantId` holds the issuer, `ObjectId` the
subject; unique per provider + issuer + subject) and are removed with their user. Links of the former Microsoft
sign-in were deleted by the `RemoveMicrosoftLogins` migration and must be re-made.
