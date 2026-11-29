# No More Crafting Noises

A Dalamud plugin that reduces mapped crafting sound effects from other nearby characters while leaving sounds classified by the game as `Player` alone.

## What it does

- Loads the sound-path list from `Data/mappings.json` (copied beside the plugin when built).
- Silences mapped crafting sounds inside the game's internal per-layer sound player, before they are mixed.
- Leaves sounds the game classifies as `Player` (your own character) untouched and only filters `Other` sources, i.e. other nearby characters.
- Excludes the shared `sound/vfx/se_vfx_common.scd` bank because it also contains pets, combat and other unrelated effects. Only its empirically craft-associated index is touched, and only for a short window after another character's crafting sound.
- Starts filtering automatically when the plugin loads, but only on the game build it was verified against. If the running build differs, the filter stays off and reports why instead of running against stale hooks.
- Provides an in-game activity window with optional diagnostics capture and a copyable report. Open it with `/craftnoise` or from the Dalamud plugin UI.

The game exposes a sound category here, not a definitive source actor ID. The filter is therefore based on the observed `Other` category plus a crafting-specific path allowlist; please report false positives or missed sounds with a copied diagnostics report.

## Install

### Custom repository

In Dalamud, open `/xlsettings` → **Experimental** → **Custom Plugin Repositories**, then add:

`https://raw.githubusercontent.com/junegob/NoMoreCraftingNoises/master/repo.json`

Save the repository URL, open `/xlplugins`, search for **No More Crafting Noises**, and install it. This custom repository is maintained by this project, not by Dalamud; review and trust the source repository before installing. The release download becomes available after the first tagged GitHub release completes.

The plugin hooks native game functions using signatures and version-sensitive sound structures. Dalamud only invalidates plugins when its own API level changes, not on every game patch, so this plugin also compares the running game build (`ffxivgame.ver`) with the build it was verified against. On an untested build the filter refuses to start and shows a message instead of touching sound data with stale offsets. Check the Dalamud log and wait for an updated build rather than assuming filtering is active.

## Diagnostics

Open the plugin controls using `/craftnoise`. Select **Start diagnostics** to collect mapped sound paths and suppressed internal plays. **Copy report** places the captured paths, owner/category details, and suppressed entries on the clipboard. Diagnostics capture is optional; filtering itself remains active independently. **Clear report** clears the current in-memory capture.

## License

This project is licensed under the GNU Affero General Public License, version 3.0. See [LICENSE.md](LICENSE.md).
