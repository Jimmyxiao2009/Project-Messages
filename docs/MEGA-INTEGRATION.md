# Messages Mega integration

Messages keeps its AI workspace independent from Mega. The integration is disabled by default and appears under **我的 → 互联 → Mega 账号与分享**.

## Account

- Public OAuth 2.0 Authorization Code client with PKCE S256, random `state`, exact redirect validation, rotating refresh tokens and revoke.
- Redirect URI: `megamessages://oauth/callback`.
- Required scopes: `profile.read offline_access` only.
- Access/refresh tokens and pending PKCE state are stored through `ISecretStore` (PasswordVault on UWP), never in `settings.json` or workspace backups.
- The Mega base URL must use HTTPS; HTTP is accepted only for loopback development.

## System share

The system share action sends only the fixed text `言枢 Messages · Mega 集成已开启`. It does not read or attach the current conversation, prompt, attachment, persona, model key or tool call.

## Runtime verification boundary

Core tests cover PKCE, callback rejection, token storage, revoke and the fixed share payload. UWP builds cover manifest/protocol and AOT compilation. Real W10M browser callback, PasswordVault behavior and system Share UI remain **NOT VERIFIED** without a device.
