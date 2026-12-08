# RimBridge In-Game Mouse

Made for recording RimWorld playthroughs and walkthroughs. Viewers can follow the in-game cursor as it moves, hovers, clicks, scrolls, and drags. Your Windows pointer stays where you left it.

This mod is an add-on for [Brrainz's RimBridgeServer 2.x](https://steamcommunity.com/sharedfiles/filedetails/?id=3727949765). It requires RimWorld 1.7 and [Harmony](https://steamcommunity.com/sharedfiles/filedetails/?id=2009463077).

## Using it with Codex

Copy the mod into RimWorld's Mods folder and enable it with Harmony and RimBridgeServer. Connect Codex to that RimWorld instance through GABS. The `rimbridge_ingame_mouse` tools will appear alongside the other RimBridge tools. Ask Codex to use the RimBridge mouse for in-game input. If you have the earlier prototype DLL in the game's global BridgeTools folder, move it out before enabling the mod so RimBridgeServer registers each tool only once.

- `click` moves the cursor and clicks with the left, right, or middle button. Pass a fresh UI element ID or explicit coordinates on a UI surface. Text entry is available on supported fields.
- `hover` moves to a UI target ID or coordinates.
- `drag` moves to a start point, holds a button, moves to the destination, and releases it in one call. Each endpoint can be a UI target ID or coordinates.
- `scroll` moves to a captured `scroll_view` and scrolls it by a vertical or horizontal pixel delta.
- `mouse_down` and `mouse_up` give you separate control over left, right, or middle. Use `hover` while a button is held to drag in stages.
- `release` ends the cursor hold and restores physical mouse input inside RimWorld. The hold also expires after 60 seconds.
- `status` reports the cursor hold and current position.

Get target IDs and bounds with `rimworld/get_ui_layout`. Use a fresh full-client screenshot when a control has no target ID.

## Building

Run `dotnet build Source/RimBridgeInGameMouse.csproj -c Release`. Override the Steam reference paths with `-p:GameDir=<path>` and `-p:WorkshopDir=<path>` if needed. The build stages the companion DLL in `1.7/BridgeTools` for distribution inside the mod.
