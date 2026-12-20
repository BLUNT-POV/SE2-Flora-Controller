# SE2FloraController

Space Engineers 2 prototype plugin: the Flora Controller block keeps trees, plants, rocks and boulders out of your base or race track.

## Before you run it

This is a prototype plugin, not part of the game. A plugin is code that runs inside Space
Engineers 2 with the same access to your PC as any program you start, and it is not signed or
checked by anyone. Only run it if you trust the person who gave you this zip, and back up any
save you care about first.

## Try it

1. Unzip anywhere.
2. Double-click `launch.cmd`. It finds Space Engineers 2 through Steam and starts it with the plugin.
   If it can't find Steam, run `.\find-game.ps1 -SteamDir "<folder containing steam.exe>"` once in PowerShell.
3. Try it in a COPY of a world first. Place a Flora Controller (build menu, Automation, Inputs)
   on a base. It starts clearing at once: the whole structure and 5 m around it. Change that in its terminal page.

Prefer starting from Steam? Add this to the game's Launch Options instead:
`-plugins:"C:\full\path\to\SE2FloraController.dll"`

## What it does

- Clears solid flora: trees, rocks, boulders. Soft flora (plants with nothing solid to hit: bushes, ferns, flowers, tall grass) stays unless you set Clear to Both. The ground is never changed.
- Around the whole structure the block is on, or just around the block. Distance 1-250 m.
- Nothing is lost for good: plants the block no longer covers (smaller range, Both back to Solid, Off, block removed or destroyed) grow back after save and reload. On each load the block clears its area again, so plants may show for a few seconds. A plant never comes back where a vehicle, structure or player is: it waits until a save finds the spot free, then returns on the next load. Trees you felled by hand stay down. Big boulders (32 m or more) only come back if you do this before reloading the world.
- Clears again in every new game started from the world, as long as the player has the plugin.
- Works only on structures fixed in place, never on ships. It is On as soon as you place it.
- The setting is stored as invisible characters in the block's name, so it travels with the world.

## Keys

None. Everything is in the terminal.


## Known limits

- Prototype: single player only.
- Everyone who plays the world needs the plugin.
- A big boulder (32 m or more) that the structure touches is kept: the base may stand on it.
- A world saved with the block also loads without the plugin: the block is gone and the cleared plants are back (tested 2026-12-19). Saving there removes the block for good. Worlds saved with an older version must be loaded and saved once with this one first.
- Built against Space Engineers 2 4.1.1.97 (Steam). A game update can break it.

## Logs

- Plugin: `%APPDATA%\SpaceEngineers2\FloraController\`
- Game: `%APPDATA%\SpaceEngineers2\Temp\Logs\` (search for "Plugin NOT loaded" if nothing happens)

## Third-party

Uses [Harmony](https://github.com/pardeike/Harmony) (`0Harmony.dll`), MIT licence - see
`0Harmony-LICENSE.txt`.

## Build from source

The compiled block (`Block\pack`) is not in this repository, because it is made from the game's own
Remote Controller model. `build-block.sh` makes it from the Space Engineers 2 Mod SDK; it also needs
`Block\icon.png` and the folder links in `Block\sdk-links`, which are not here either.

`run-game.ps1` builds, deploys a copy to `bin\Deploy` and launches the game.
`package.ps1` makes the shareable zip in `dist\`.
