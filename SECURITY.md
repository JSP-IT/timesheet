# Security policy

Please do not open a public issue for a security problem. Report it through GitHub's
[private vulnerability reporting](https://github.com/JSP-IT/timesheet/security/advisories/new) with the version, a
description and, if possible, steps to reproduce. Do not include real employee information.

## How the application protects working-time data

- **Authentication:** every page except sign-in, first-run setup and the health check needs an account. Passwords are
  hashed with PBKDF2 and have at least 10 characters. Five failed sign-ins lock the account for 15 minutes, and sign-in
  and setup are rate limited per IP address.
- **Sessions:** an encrypted, `HttpOnly`, `SameSite=Strict` cookie (`Lax` with single sign-on, because the browser comes
  back from another site). A changed password or role, or a closed account,
  ends the other sessions.
  Signing out at the single sign-on provider ends the sessions that came from there (OpenID Connect Back-Channel Logout).
  `POST /auth/oidc/backchannel-logout` needs no cookie, because the provider's signed logout token is the authorization:
  its signature, issuer, audience, times and event are checked, and an ID token or an access token is refused. The body
  is limited to 64 KB, and a token with an unknown key cannot make the application fetch the provider's keys repeatedly.
- **Single sign-on:** authorization code flow with PKCE, state and nonce, and full validation of the tokens. Accounts are
  linked by email address only when the provider has verified it. Access and refresh tokens stay in the server's memory
  and never reach the browser or the logs.
- **Outbound connections:** only to the configured single sign-on provider, dashboard and customer directory. Isolated
  mode refuses all of them in one place. Answers of other apps are checked and shown as text.
- **Authorization:** checked on the server from the current account for every action. A person that someone may not see
  gives the same answer as one that does not exist.
- **Integrity:** the database itself refuses overlapping entries, changes to the entries of a locked week, and changes
  to approval steps and the audit log. Version numbers detect simultaneous edits.
- **Browser:** antiforgery tokens, a Content Security Policy without inline scripts or styles, no framing, and no
  caching of signed-in pages.
- **Reports:** CSV texts cannot run as formulas.
- **Repository:** gitleaks scans the full history on every change, next to GitHub's secret scanning and CodeQL.
- **Container:** no shell or package manager, and a user without root rights.

## Operating it

- Create the administrator's account right after the first start: until then, anyone who reaches the page can.
  When isolated mode is turned on and no administrator has a password, the page opens again but asks for a code from
  the server's log (from the release after 0.1.1; earlier versions do not ask).
- Serve it over HTTPS with `SECURE_COOKIES=true`, and set `TRUSTED_PROXIES`.
- Keep the data volume and its backups private.
- An export of all data through the suite contains personal data: keep it encrypted.
- Never use the sample data for real work: its password is public.
