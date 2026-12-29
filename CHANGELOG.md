# Changelog

Summary of updates in Acoustic Kitty.

## Release v0.4.1 (2026-12-29)

- Adds a sound option to nearby stalker alerts.
- Adds a visual marker to nearby stalkers when not in combat.
- Fixes duplicate notifications on logout.

## Release v0.4.0 (2026-12-23)

- Adds the CHANGELOG to Dalamud's installer.
- Adds alerts when stalkers are nearby.
- Improves handling broken Lodestone rosters.
- Improves handling broken Lodestone retry timeouts.
- Improves performance for JSON importing.
- Reduces the amount of VRAM used by the avatar cache.
- Merry Christmas & Happy New Year!

## Release v0.3.5 (2026-12-18)

- Adds live nearby polling.
- Adds a pause button to manage auto-refresh of the nearby view.
- Sorts the nearby tab view by distance.

## Release v0.3.4 (2026-12-15)

- Improves the search UI.
- Adds new color badges for the cache.
- Adds an avatar lookup queue.
- Adds full Lodestone transfer history when one is detected.
- Adds all PvP roster members to profile queues.
- Adds a recursive FC search on Linkshell searches.
- Fixes issues with the region of roster search results.
- Fixes issues with the report importer.

## Release v0.3.3 (2026-12-06)

- Replaces the capped cache by a full cache.
- Improves the queue order.
- Improves the FC cache and tag matching.
- Improves the Database tab query/filter speed.
- Fixes the JSON importer overwriting newer sightings.
- Fixes possible issues when downloading avatars.
- Fixes the time seen and parsed shown on profiles.

## Release v0.3.2 (2026-11-29)

- Splits the queue between Lodestone profiles and rosters.
- Parses characters directly from partial Lodestone search or roster results.
- Fixes how often FC rosters were searched at load time.
- Fixes how some public profiles were marked as private.
- Fixes FC tag updates.

## Release v0.3.1 (2026-11-23)

- Removes Echo's registration API and only communicates with The Lodestone.
- Adds the list of known stalkers from the Sunnie Sunday Report at build time.
- Fixes datacenters for the same-region matching update.
- Updates the JSON importer for SunnieScan v3 files.

## Release v0.2.3 (2026-09-25)

- Fixes lag issues on the Queues tab.
- Shows house locations instead of a territory number.

## Release v0.2.2 (2026-09-24)

- Improves the cache limit trim.
- Improves Echo's API queue when idle.

## Release v0.2.1 (2026-09-23)

- Keeps the verified status by Lodestone ID after a rename or transfer.
- Detects characters that takes someone's old name and puts their lookup on hold.
- Imported sightings keep their original sighting dates.

## Release v0.2.0 (2026-09-19)

- Adds a visual indicator badge on characters to show the audit result.
- Fixes issues with the queue, avatars, rate limits, and proxy credentials.

## Release v0.1.4 (2026-09-19)

- Adds a setting for the local cache limit.
- Removes ECHO code parsing from Lodestone bios.

## Release v0.1.3 (2026-09-17)

- Fixes the plugin installation listing for the first public release.

## Release v0.1.2 (2026-09-17)

- Fixes hidden and private characters in partial roster results.

## Testing v0.1.1 (2026-09-17)

- Fixes Echo's queue waiting on the Lodestone queue.

## Testing v0.1.0 (2026-09-17)

- Finds characters hidden from Lodestone search through other FC members.

## Testing v0.0.9 (2026-09-17)

- Improves error messages and retries for Echo's API.

## Testing v0.0.8 (2026-09-17)

- Renames the chat command to `/akitty`.
- Sets Echo's queue to Manual by default.

## Testing v0.0.7 (2026-09-17)

- Removes the User-Agent and API host settings.

## Testing v0.0.6 (2026-09-17)

- Sorts the Database tab by latest first.

## Testing v0.0.5 (2026-09-05)

- Checks characters against Echo's registration API to flag stalkers.
- Adds optional SOCKS5 proxy settings for Echo's API.
- Searches the past home worlds of stalkers through their avatar.

## Testing v0.0.4 (2026-08-28)

- Searches FC, LS, CWLS and PvP team rosters.

## Testing v0.0.3 (2026-08-20)

- Looks up nearby characters on The Lodestone and keeps the results in a local database.
- Can import sightings from SunnieScan v2 JSON files.
