# 9Router quota integration and authentication

The PhoneBox agent requests the 9Router dashboard API over literal `127.0.0.1` on the configured port.
The paired phone requests only PhoneBox's `/api/nine-router/quotas`, never 9Router directly. The endpoint
returns a fixed, redacted projection. PhoneBox's existing USB/Wi-Fi pairing guard protects that endpoint.

## Current behavior

- Both switches are off by default. Enabling the integration alone lists eligible provider accounts without
  calling the per-account usage endpoint. The live-quota switch separately permits usage requests, because 9Router
  may refresh OAuth credentials and update its database in response to a GET.
- When 9Router dashboard login is off, its dashboard endpoints answer without a session. PhoneBox does not send
  a key, password or cookie. When login is on, 401/403 becomes `login-required`; PhoneBox does not bypass login.
- The 9Router agent API key authenticates model requests, not the dashboard `/api/providers/client` and
  `/api/usage/{connectionId}` endpoints. Do not store it in the widget, query string or Android app.

## Authenticated mode: proposed contract (not yet implemented by 9Router)

1. Add a dedicated read-only integration credential **in 9Router** with narrowly scoped access to a sanitized
   account/usage-summary endpoint. Bind it to loopback; allow revocation and rotation. Existing dashboard API
   routes expose more than this integration needs, so merely reusing a dashboard session is not equivalent.
2. Store the credential on the Windows agent only, separate from the PhoneBox public configuration and Android
   panel. Provide a masked Settings input and local-only validation endpoint; never include it in logs, previews,
   `/api/config`, backups shared with the phone, or any URL.
3. Send the credential only to loopback over a purpose-built request header. Keep redirects and proxies disabled,
   cap response sizes, cache results and fail closed on 401/403. Prefer preserving 9Router's per-provider caching
   and token-refresh schedule rather than polling every account repeatedly.

That contract needs a compatible 9Router change. `PASSWORD_9ROUTER` and a general dashboard JWT would grant
broader access and require session/expiry handling, so they are not part of this implementation.
