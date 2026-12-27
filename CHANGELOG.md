# Changelog

## 0.1.3.0 - 2026-12-27

### Added

- Crafting sounds from party members are now muted too.
- Diagnostics now record which sounds played and whether the game classed them as Player, Party or Other.

### Fixed

- The filter no longer shows as ON when a required file failed to load or muting was turned off with a diagnostic checkbox. The window now shows the reason.
- The diagnostics window no longer says there is no activity when there is.
- The diagnostics trace no longer lists some sounds twice, and it now includes crafting tool sounds.
- "Clear report" now resets all sound counters.
- Reduced the risk of a game crash when the plugin is unloaded or updated.

### Known issues

- If you and someone nearby play the same crafting sound at the same time, yours may be muted or theirs may be heard. This can now happen with party members too.

## 0.1.2.1 - 2026-12-04

- The filter now starts on every game version instead of switching itself off after a game patch.

## 0.1.2.0 - 2026-11-29

- Sounds are now muted before they start playing, which also stops the plugin from silencing emotes.
- Your own crafting sounds are left alone.
- Added crafting tool sounds to the filter.

## 0.1.0.2 - 2026-10-22

- Updated the author details.

## 0.1.0.1 - 2026-10-22

- Fixed the release build.

## 0.1.0.0 - 2026-10-22

- First version.
