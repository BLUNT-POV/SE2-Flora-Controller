# SE2 - Flora Controller

Space Engineers 2 prototype plugin (`SE2FloraController.dll`) that adds one block, the Flora Controller.

It removes Solid flora (trees, plants, rocks, boulders) and Soft flora (bushes, ferns, flowers and tall grass) from your structure or a terrain area up to 250 m. The range is adjustable and can be reduced, or the block turned off or removed, to return the flora to the area (after you save and reload).

It can be placed by itself to clear a specified range and does not require power. Or, if placed on a structure it will clear around the entire building to the set range.

- **Works by itself:** place the block and it starts clearing at once, 5 m around.
- **You set how far:** 1 to 250 m.
- **You set what goes:** solid flora, soft flora, or both.
- **It can be undone:** what the block no longer covers is back after you save and reload.
- **The ground is never changed.**

## Before you run it

This is a prototype plugin, not part of the game. A plugin is code that runs inside Space
Engineers 2 with the same access to your PC as any program you start, and it is not signed or
checked by anyone. Only run it if you trust the person who gave you this zip, and back up any
save you care about first.

## Try it

Unzip into `C:\Games\SE2FloraController`, or into your existing plugins folder if you already have one. Keep `0Harmony.dll`
and the `FloraController` folder in the same folder as `SE2FloraController.dll`; the plugin needs all three. Then run it one of two ways:

- **Option 1: double-click `launch.cmd`** in that folder. It finds Space Engineers 2 through Steam and
  starts it with the plugin. If it can't find Steam, open PowerShell in that folder and run this once:
  `powershell -ExecutionPolicy Bypass -File .\find-game.ps1 -SteamDir "<folder containing steam.exe>"`
- **Option 2: start from Steam.** Right-click Space Engineers 2 in your Steam Library > Properties >
  Launch Options, and add `-plugins:"C:\Games\SE2FloraController\SE2FloraController.dll"` (if you used your own plugins folder,
  put its path there instead).

In game: load a COPY of a world and place a Flora Controller on a base or on the ground (build menu, Automation, Inputs).
It starts clearing at once.

## Settings

Open the block's terminal and select the Flora Controller in the list. The FLORA CONTROLLER box has:

<img src="images/settings.webp" alt="The Flora Controller box with Clearing, Clear and Distance" width="600">

| Setting | Choices | New block |
|---|---|---|
| **Clearing** | Off, On | On |
| **Clear** | **Solid:** trees, rocks and boulders. **Soft:** bushes, ferns, flowers and tall grass. **Both** | Solid |
| **Distance** | 1 to 250 m | 5 m |

The box also shows how many plants were removed since loading, and how many come back after you save and reload.

## Took too much away?

Reduce the distance, go from Both to Solid or Soft, switch the block Off or remove it. Then **save and reload**: what the block
no longer covers is back.

- A plant never comes back where a vehicle, structure or player is. It waits until you save with the spot free, and returns on
  the next load.
- Boulders of 32 m or more only come back if you do this before reloading the world. After that they stay gone.
- Trees you felled by hand stay down.

## Good to know

- The block clears its area again each time the world loads, so plants may show for a few seconds.
- It works only on structures fixed in place, never on ships.
- A boulder of 32 m or more that the structure touches is kept: the base may stand on it.
- The settings are stored as invisible characters in the block's name, so they travel with the world.
- **Without the plugin** the world still loads: the block is gone and the cleared plants are back. Saving there removes the
  block for good. Worlds saved with an older version of the plugin must be loaded and saved once with this one first.

## Keys

None. Everything is in the terminal.

## Known limits

- Prototype: single player only. Everyone who plays the world needs the plugin.
- Not tested in game yet: boulders of 32 m or more, trees felled by hand, ships joined by a merge block or connector, survival, and a new
  game started from a saved world.
- `launch.cmd` starts Flora Controller only.
- Built against Space Engineers 2 4.1.1.97 (Steam). A game update can break it.

## Logs

- Plugin: `%APPDATA%\SpaceEngineers2\FloraController\`
- Game: `%APPDATA%\SpaceEngineers2\Temp\Logs\` (search for "Plugin NOT loaded" if nothing happens)

## Third-party

Uses [Harmony](https://github.com/pardeike/Harmony) (`0Harmony.dll`), MIT licence - see
`0Harmony-LICENSE.txt`.

The code in `SE2Core` comes from Keen Software House's prototype-engineers skill, also MIT licence - see
`SE2Core/LICENSE.txt` (`SE2Core-LICENSE.txt` in the zip).

## Build from source

The compiled block (`Block\pack`) is not in this repository, because it is made from the game's own
Remote Controller model. `build-block.sh` makes it from the Space Engineers 2 Mod SDK; it also needs
`Block\icon.png` and the folder links in `Block\sdk-links`, which are not here either.

`run-game.ps1` builds, deploys a copy to `bin\Deploy` and launches the game.
`package.ps1` makes the shareable zip in `dist\`.
