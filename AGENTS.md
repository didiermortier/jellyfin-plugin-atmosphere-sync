# Atmosphere Sync plugin - repo rules

C# / .NET 10 Jellyfin plugin (targets Jellyfin 12.x, built against Jellyfin.Controller 12.0.0). Formerly Jellyfin2PopFeed. Syncs what each Jellyfin user watches to their own Atmosphere (AT Protocol) account: movies and TV shows to PopFeed, music to teal.fm, audiobooks to BookHive. Public repo, owner `didiermortier`.

## Work

- Never work on `main`. Branch `feature/<task>` from `origin/main`, open a PR, wait for Didier's go before merging.
- Build: `dotnet build -c Release` in `Jellyfin.Plugin.AtmosphereSync/` (dotnet 10 from Homebrew: `brew install dotnet@10`, then `export DOTNET_ROOT=/opt/homebrew/opt/dotnet@10/libexec PATH=/opt/homebrew/opt/dotnet@10/bin:$PATH`). There are no unit tests; CI (`.github/workflows/build.yml`) builds every push and PR.
- Do not release unless asked. A release is a tag, a zip on GitHub and a new top entry in `manifest.json`.

## Hard rules

- `manifest.json`: newest version first in `versions[]`, never drop old entries, every release raises the version, timestamp is the real GitHub `published_at`, checksum is the MD5 of the released zip.
- The csproj `<Version>` and the top manifest entry must match, and the manifest must only describe code that is on `main`.
- Display name `Atmosphere Sync`; code name `AtmosphereSync` (assembly, namespace, routes `/AtmosphereSync/...`). Keep the plugin GUID `5f3e8a1c-2b7d-4e9f-a6c3-d1e4f8a2b9c5` so 1.x installs update in place.
- Every PDS call goes through `Atproto/PdsClient.SendAsync`. It owns sign-in (OAuth with DPoP, or an app password), the DPoP nonce retry and the one refresh-and-retry on an expired token, and it builds a fresh `HttpContent` per attempt. Never call a PDS with a bare `HttpClient`.
- The OAuth `client_id` is `<public url>/AtmosphereSync/OAuth/client-metadata.json` (case-sensitive). Changing the route or the plugin name breaks every OAuth session, so do not.
- OAuth asks for every scope the plugin will need (including planned music and book collections) at the first Connect, so later versions need no new sign-in. Adding a collection outside `OAuthClient.Scopes` means every user must connect again: discuss first.
- Accounts and the OAuth client key live in the plugin data folder (`accounts.json`, `client-key.json`), never in the plugin XML config, and are saved the moment a token changes.
- The admin page is an HTML fragment, never a full document, with one `Save` button. Each user connects on `/AtmosphereSync/Connect` with one `Connect` button (the app password form is the fallback).
- Create before delete when moving records between lists.
- `icon.svg` and `Jellyfin.Plugin.AtmosphereSync/thumb.png` are generated from `branding/` (see `branding/README.md`). `thumb.png` is the catalog image the manifest links to, via `main`.
- Secrets never go in the repo. The plugin keeps its own credentials on the Jellyfin server, not here.
