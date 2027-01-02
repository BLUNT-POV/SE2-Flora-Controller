# SE2 - Flora Controller

**Download:** [SE2-Flora-Controller_v1.2.zip](https://github.com/BLUNT-POV/SE2-Flora-Controller/releases/download/v1.2/SE2-Flora-Controller_v1.2.zip)

[![YouTube](https://img.shields.io/badge/-FF0000?style=flat&logo=youtube&logoColor=white)](https://youtu.be/5_KlBCll4V8) **[Watch the video on YouTube](https://youtu.be/5_KlBCll4V8)**

**[#SE2Prototypes: more Space Engineers 2 prototypes on YouTube](https://www.youtube.com/hashtag/se2prototypes)**

Space Engineers 2 prototype plugin (`SE2FloraController.dll`) that adds one block, the Flora Controller.

## Description

It removes Solid flora (trees, plants, rocks, boulders) and Soft flora (bushes, ferns, flowers and tall grass) from your structure or a terrain area up to 125 m. The range is adjustable and can be reduced. Press Undo to return the flora to the area, or remove the block, then save and load the world again.

It can be placed by itself to clear a specified range and does not require power. Or, if placed on a structure it will clear around the entire building to the set range.

- **Works by itself:** place the block, check the range, press Activate: it clears 20 m around.
- **Nothing happens until Activate:** the slider and Solid / Soft / Both only preview. Press Activate to make it so, and again after any later change.
- **You set how far:** 0 to 125 m around the block or building. At 0 only what grows inside the building goes.
- **You see how far:** switch Show Preview ON and a dark blue ring on the ground shows where the range ends. Change the distance or Solid / Soft / Both and the plants that would go vanish live.
- **You set what goes:** solid flora, soft flora, or both.
- **It warns you first:** red Warnings next to Activate say when a vehicle or a block is in the way of flora that would come back.
- **It can be undone:** what the block no longer covers comes back as soon as you press Activate.
- **The ground is never changed.**

## Why

Planet flora is procedural: trees, plants, rocks and boulders are generated, not placed, and a world shared or started as a new
game can roll a different layout from the one its builder saw. What was cleared is forgotten. Trees grow back inside bases, and
trees and rocks float in the air where the ground was dug or built over. Solid flora, such as trees, rocks and boulders, keep
their full collision, even floating, and cause damage to vehicles or ships that hit them. The Flora Controller doesn't depend on
the layout: it clears its area every time the world loads, whatever grew there, for everyone who has the plugin.

## Before you run it

This is a prototype plugin, not part of the game. A plugin is code that runs inside Space
Engineers 2 with the same access to your PC as any program you start, and it is not signed or
checked by anyone. Only run it if you trust the person who gave you this zip, and back up any
save you care about first.

## AI disclosure

I used an AI coding tool to help write this plugin. The idea, the design decisions and the in-game testing are mine.

- **There is no AI inside the plugin.**
- **It sends nothing anywhere.** It has no network code or tracking, and its log files stay on your own PC.
- **You can check for yourself.** The source code is right here.

If you find a bug, please open an issue.

## Try it

**Download:** [SE2-Flora-Controller_v1.2.zip](https://github.com/BLUNT-POV/SE2-Flora-Controller/releases/download/v1.2/SE2-Flora-Controller_v1.2.zip)

Unzip into `C:\Games\SE2FloraController`, or into your existing plugins folder if you already have one. Keep `0Harmony.dll`
and the `FloraController` folder in the same folder as `SE2FloraController.dll`; the plugin needs all three. Then run it one of two ways:

- **Option 1: double-click `launch.cmd`** in that folder. It finds Space Engineers 2 through Steam and
  starts it with the plugin. If it can't find Steam, open PowerShell in that folder and run this once:
  `powershell -ExecutionPolicy Bypass -File .\find-game.ps1 -SteamDir "<folder containing steam.exe>"`
- **Option 2: start from Steam.** Right-click Space Engineers 2 in your Steam Library > Properties >
  Launch Options, and add `-plugins:"C:\Games\SE2FloraController\SE2FloraController.dll"` (if you used your own plugins folder,
  put its path there instead).

In game: load a COPY of a world and place a Flora Controller on a base or on the ground (build menu, Automation, Inputs).
Set it up, then press Activate.

## Settings

Open the block's terminal and select the Flora Controller in the list. The FLORA CONTROLLER box has:

<img src="images/settings.jpg" alt="The Flora Controller settings box of a new block: Solid, distance 20 m, Activate and Undo, status Not active" width="600">

| Setting | Choices | New block |
|---|---|---|
| **Activate** | At the bottom of the box: makes the preview real and turns Show Preview off. Press it again after any change. Red Warnings show beside it while a change waits (see Warnings) | De-Activated: check the range first, then press Activate |
| **Undo** | Below Activate: everything the block cleared comes back, inside the building too, and the block is De-Activated at 20 m again (see Took too much away?) | |
| **Remove Flora Type** | **Solid:** trees, rocks and boulders. **Soft:** bushes, ferns, flowers and tall grass. **Both** | Solid |
| **Distance** | 0 to 125 m: slide, use - and +, or type a number and press Enter. 0 is only the block or building itself: what grows inside a building goes, nothing around it (the ring is drawn at 1 m) | 20 m |
| **Show Preview** | ON / OFF: a ring on the ground shows how far it reaches. Once you change a setting, the plants that would go vanish (see Live preview) | OFF |
| **GPS** | OFF / ON, top right of the box: the block shows as a marker on your HUD (the game's own Show on HUD switch) | ON |
| **Admin** | Top right, only for whoever runs the world: **Flora returns** Right away or After reload (see Admin) | Right away |
| **Overhead View** | ON / OFF: the whole range from straight above, where you can also preview the distance and Solid / Soft / Both. Needs Show Preview ON (greyed out without it) | OFF |

**Status**, at the bottom of the box, says whether the block is Active, Clearing or Not active, and what it has cleared within its
range: Solid, Soft and Total. Boulders of 32 m or more count as Solid. It also says how many plants wait because a block stands
where they grew.

If you also use GPS HUD Control, the box, the Overhead View bar and the messages follow its HUD size (100, 75 or 50 %). The
letters in the box grow as far as there is room, so it stays readable.

### Warnings

While a change waits for Activate, red Warnings show next to the button:

- **Changes not activated yet:** what you see is a preview.
- **Vehicle in the area:** a tree, rock or boulder would come back within 10 m of a vehicle. Move it before you Activate.
- **Blocks in the way:** blocks of a building with a Flora Controller stand where some flora grew, so that flora won't come back.

With **Show Preview** ON, the nearest vehicles and blocks in the way get a red outline in the world and in Overhead View. Blocks
that still keep flora away stay marked after Activate while Show Preview is ON.

### Admin

<img src="images/admin.jpg" alt="The Admin page: Flora returns Right away or After reload" width="600">

**Admin**, at the top right of the box, opens a page with one choice for the whole world, saved with it. Only whoever runs the world
sees it. It counts when someone presses Undo, or reduces the range and presses Activate:

- **Right away** (the start setting): the flora is back at once.
- **After reload:** nothing comes back until the world has been saved and loaded again, so no trees appear in the middle of a fight.

## The range ring

Switch **Show Preview** ON and a thick dark blue ring lies on the ground where the range ends, plus a small patch of blue net
where a block by itself stands, so you can find it. It follows the terrain and moves with the slider; nothing is cleared until you press Activate. It shows also when the block is De-Activated,
so you can set the distance first.

The distance is measured outwards from the block or structure, on every side. A block by itself at 125 m covers 250 m across.

- It stays after you close the terminal, so you can walk or fly along the edge. It is off again after loading a world. Only
  you see it.
- It is round for a block by itself, and follows the outline of the structure for a block on one.
- Blocks whose areas touch get one ring around all of them.
- A plant on the line can still be cleared: its whole width counts.
- No ring on ships, and none away from a planet.

### Live preview

With **Show Preview** ON (also from Overhead View, which needs it), moving the slider or switching Solid / Soft / Both shows the result at once:
plants inside the new range vanish, plants the block would give back appear again. Nothing is real until you press **Activate**.

- Hidden plants and boulders lose their collision too, and those shown again are solid: what you see is what you bump into.
- You cannot build inside the ring while a change waits: "Press Activate before building."
- The preview, ring included, stays while you are inside the ring, also with the terminal closed. Leave the ring and a 30 second countdown
  shows on screen; walk back in and it stops. Height does not count: fly up as high as you like for a better view. At 0 everything is back to the last Activated setting.
- Saves keep only the Activated setting, never a preview. Only you see the preview.

### From above

<img src="images/overhead-before.webp" alt="Overhead View before clearing: forest inside the ring" width="400"> <img src="images/overhead-after.webp" alt="Overhead View after clearing at 125 m: the ring is clear" width="400">

A block by itself at 125 m, before and after clearing: the dark blue ring is the range edge, the small net in the middle is where the block stands.

<img src="images/structure-ring.jpg" alt="Overhead View of a base at 20 m: the ring follows the outline of the building" width="400">

On a structure, the ring follows the whole building. Here at 20 m.

Switch **Overhead View** ON and you see the ring from straight above the block, in about a second. The camera stays
at one fixed height, 300 m above the block (higher for a wide or tall structure). The top of the screen is the way you were facing.

- The bar at the bottom previews Solid / Soft / Both and the distance: slide, use - and +, or type the exact number and press Enter. The ring follows at
  once; the plants change when you let go. Nothing is real until you press Activate in the settings.
- **Esc**, or the **ESC** button in the bar, returns to the settings. You cannot move, build or use tools until then.
- Only the ring, the net patch, any red outlines and the bar are on the screen. Your HUD is back as it was when you leave.
- Other Flora Controllers whose area touches this one are part of the ring, also when their Show Preview is OFF.
- The ring shows through the trees here.
- The camera does not move: no flying, zooming or turning.

## Took too much away?

Slide the distance down (or go from Both to Solid or Soft), press **Activate**: what
the block no longer covers is back at once. Below: the forest is back around a 20 m range.

<img src="images/undo-overhead.webp" alt="Overhead View at 20 m: the forest is back outside the ring" width="400">

- **Undo** is the only button that puts everything back, as if the block were gone, also the trees inside the building. The block stays: press Activate to clear again.
- **Block deleted or destroyed:** what it cleared stays cleared until you save and load the world again, then it is back, inside the
  building too (big boulders: see below). A preview that was not activated is undone at once.
- **Building with a Flora Controller:** when you reduce the range, a plant does not come back while a block of that building stands where it
  grew. It returns at the first save after the spot is free, on the next load. A building without a Flora Controller keeps nothing out.
- **Vehicles:** after Undo, or when the block is gone, plants and big boulders with a vehicle parked on their spot wait for the next save and
  load after it has moved. When you reduce the range and press Activate, vehicles and players never hold a plant back.
- **One Flora Controller per building.** A second one is refused. It clears around the whole building, wherever it stands on it.
- **Big boulders on the edge of the ring:** a boulder of 32 m or more is removed when its middle is inside the ring. If it stays, place the block closer to it.
- Boulders of 32 m or more come back when you press Activate too, also after a reload. The game doesn't record who removed a boulder,
  so one within 125 m that was dug away by hand comes back as well. If the block is deleted or destroyed,
  only boulders it cleared since you last loaded the world come back by themselves; older ones stay gone. To get one back, place a block
  within 125 m of its spot and press Undo.
- Otherwise only what the block cleared comes back. Trees and rocks destroyed any other way, such as by driving or crashing into them, stay gone.

## Good to know

- The block clears its area again each time the world loads, so plants may show for a few seconds.
- Place it on the ground or on a structure. It will clear the area or the area around the structure. Does not work on vehicles.
- The settings are stored in the block, so they will be included in the shared world for those with the plugin installed.
- **Without the plugin** the world still loads: the block is gone and the cleared plants are back, except where a block stands on their spot. Boulders of 32 m or more that were cleared stay gone. Saving there removes the
  block for good.

## Keys

None. Everything is in the terminal.

## Known limits

- Prototype: single player only. Everyone who plays the world needs the plugin.
- **Multiplayer has not been tested.** The test to do:
  - The server or host runs the plugin, and every player who joins has it loaded too.
  - The builder and their faction can open the block and change its settings, the same as the host. It is not an admin block.
  - After the server's maintenance save and restart, every block clears to the range set on it, and what it no longer covers is back.
  - The settings go through the server the same way as those of the game's own blocks. The counts in the box (cleared, coming back) show only for the host.
- In the view from above, a player who joined someone else's game can look at other distances, but not set them.
- The range ring knows dug and filled ground only close by, where the game has it loaded, and only on the PC that runs the world.
  Elsewhere it follows the natural ground.
- Not tested in game yet: ships joined by a merge block or connector, building the block in
  survival, and starting a new game from a saved world.
- `launch.cmd` starts Flora Controller only.
- Built against Space Engineers 2 4.1.1.97 (Steam). A game update can break it.

## Logs

- Plugin: `%APPDATA%\SpaceEngineers2\FloraController\`
- Game: `%APPDATA%\SpaceEngineers2\Temp\Logs\` (search for "Plugin NOT loaded" if nothing happens)

## License

MIT, see `LICENSE` (`LICENSE.txt` in the zip): use, change and share it, and keep the copyright line and the licence text.

## Third-party

Uses [Harmony](https://github.com/pardeike/Harmony) (`0Harmony.dll`), MIT licence - see
`0Harmony-LICENSE.txt`.

The code in `SE2Core` comes from Keen Software House's prototype-engineers skill, also MIT licence - see
`SE2Core/LICENSE.txt` (`SE2Core-LICENSE.txt` in the zip).

## Build from source

The `SE2Ecosystem` folder holds code shared with the other mods (one small file, `HudScale.cs`, that lets the mods share
the HUD size).

The compiled block (`Block\pack`) is not in this repository, because it is made from the game's own
Remote Controller model. `build-block.sh` makes it from the Space Engineers 2 Mod SDK; it also needs
`Block\icon.png` and the folder links in `Block\sdk-links`, which are not here either.

`run-game.ps1` builds, deploys a copy to `bin\Deploy` and launches the game.
`package.ps1` makes the shareable zip in `dist\`.
