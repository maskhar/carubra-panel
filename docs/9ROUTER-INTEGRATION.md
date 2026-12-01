# 9Router quota integration and authentication

The PhoneBox agent requests the 9Router dashboard API over literal `127.0.0.1` on the configured port.
The paired phone requests PhoneBox's `/api/nine-router/quotas` or `/api/nine-router/usage?period=7d`, never 9Router directly.
Both endpoints return fixed projections. The existing USB/Wi-Fi pairing guard protects them; raw connection IDs,
credentials and raw 9Router responses are not forwarded. Account labels (which may be email addresses) can appear
on the paired phone when account breakdown is selected.

## Current behavior

- Both switches are off by default. Enabling the integration alone lists eligible provider accounts without
  calling the per-account usage endpoint. The live-quota switch separately permits usage requests, because 9Router
  may refresh OAuth credentials and update its database in response to a GET.
- `9Router usage` is a separate widget. Add it in Settings › Pages, then choose **Summary**, **Trend**, **Breakdown**,
  or **Recent requests** per widget. Several copies can coexist with separate periods (`today`, `24h`, `7d`, `30d`,
  `60d`, `all`). Trend selects requests, tokens or estimated USD cost; breakdown selects provider, model, account,
  API-key label or endpoint. No saved page is changed automatically. This usage widget needs the integration switch,
  but **not** the live-quota switch: it calls only `/api/usage/stats` and `/api/usage/chart` and does not request
  per-account OAuth quotas. Counts, tokens and estimated cost reflect past activity, **not** remaining quotas.
- The Agent uses a 60-second cache per period and sends at most 60 chart points, eight groups per dimension and ten
  recent requests to the phone. Recent requests include only timestamp, provider, model, token counts and status.
  It excludes prompts, responses, raw API keys, key IDs and connection IDs; API-key labels that resemble secrets
  are replaced with anonymous labels. The period is allowlisted; the router host stays literal loopback.
- With dashboard login off, PhoneBox reads without a password or cookie. With password login on, first enable the
  9Router quota widget and save Settings; then enter the **dashboard password** in desktop Settings › General ›
  9Router quotas and press **Save password & connect**.
  This uses 9Router's existing `POST /api/auth/login` and `auth_token` cookie; PhoneBox never changes or restarts 9Router.
- The 9Router agent API key authenticates model requests, not the dashboard `/api/providers/client` and
  `/api/usage/{connectionId}` endpoints. Do not store it in the widget, query string or Android app.
- Account cards prefer 9Router's friendly display name, then account name/email. A generated `Account <id>`
  placeholder falls back to email when available.
- On Windows the password is held in the current user's Windows Credential Manager, keyed by config location and
  port. It never enters `config.json`, Settings JSON/export, Android, the log, or the HTTP URL. The session cookie
  stays in the Agent's memory and is sent only to literal `127.0.0.1` on that port. Proxies and redirects are off.
  Successful login is verified against `/api/auth/status`. On a bad password, PhoneBox makes no further background
  login attempts; replace/re-enter the password manually. On rate limiting it honors the cooldown. A verified
  password may be used again to renew a session after an Agent restart or when 9Router expires its cookie.
- **Security limit:** 9Router's dashboard password and session have dashboard privileges, not read-only scope.
  PhoneBox itself only calls the account list, usage, auth status and login endpoints. If this computer or Agent is
  compromised, its access is broader than the quota view. Do not use this feature with a password you cannot entrust
  to this Windows user. A dedicated read-only 9Router credential would be safer if 9Router adds one later.
- The credential API rejects cross-site browser requests and never returns the password or cookie. This is **not**
  desktop-only isolation: any trusted same-origin client that can reach PhoneBox Settings may save or remove the
  password, though it cannot read the stored value. Only pair devices you trust.

## Future improvement

If 9Router later offers a dedicated read-only token and sanitized account/usage endpoint, migrate to that narrower
contract without relying on the full dashboard password. No changes to the installed/running 9Router are needed now.
