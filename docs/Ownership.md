# Skip games owned on Steam

Set the **STEAMSYNC_STEAM_WEB_API_KEY** environment variable for the SteamSync process to your personal [Steam Web API user key](https://steamcommunity.com/dev/apikey) and restart SteamSync. Keep the key private. Prefer a process-specific environment because other programs can read user-wide variables. The SteamGridDB artwork key is separate.

On sync, SteamSync asks Valve for each selected profile's [owned games](https://partner.steamgames.com/doc/webapi/IPlayerService#GetOwnedGames) when there are selected games with Store IDs. This covers installed and uninstalled games visible to the key holder. SteamSync sends the SteamID64 and requests names over HTTPS using Valve's [authentication header](https://partner.steamgames.com/doc/webapi_overview/auth). It never sends your external library to this endpoint. Force Sync omits this variable when starting Steam.

## What gets skipped

SteamSync requires a matching official Steam AppID and a matching launcher title under the existing duplicate rules. An artwork suggestion, edited display name, shared installation or play history alone cannot prove ownership. Editions, remasters and sequels with conflicting titles remain eligible. The log shows how many games were skipped per profile.

A matching game stays selected for other profiles. SteamSync creates no shortcut or artwork for the owning profile. It hides an existing shortcut only when its tag and unique source record verify ownership. This preserves the shortcut ID, launch edits and artwork. If ownership ends, the normal sync rules restore shortcuts hidden by SteamSync when eligible. User-hidden entries stay hidden.

## Limits

- Without a key, sync proceeds without ownership filtering. Private profiles, missing Store matches and games omitted by Valve may still produce shortcuts. Valve excludes free games by default. SteamSync does not count play history for free games as ownership.
- Results are cached in memory per profile for 15 minutes. A temporary outage can extend reuse to one hour from the successful lookup. Failed requests have a one-minute retry delay. The log warns when using stale data or continuing without a usable result. Once evidence expires, eligible shortcuts may reappear.
- Isolated tests cover synthetic profiles and API responses. Live Steam and Web API behavior remain unverified.
