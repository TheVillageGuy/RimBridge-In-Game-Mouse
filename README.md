# RimBridge In-Game Mouse

A RimWorld 1.7 mod for RimBridgeServer 2.x. It uses the game's cursor artwork and handles input in the game client. It exposes these existing tool IDs.

- `rimbridge_ingame_mouse/click` moves the cursor and clicks a UI surface, with optional text entry.
- `rimbridge_ingame_mouse/hover` moves the cursor without clicking. While a button is held, it drags.
- `rimbridge_ingame_mouse/mouse_down` and `rimbridge_ingame_mouse/mouse_up` press and release left, right, or middle. For a drag, hover at the start, press, hover at the destination, and release the same button.
- `rimbridge_ingame_mouse/release` restores physical mouse input inside the game. The hold also expires after 60 seconds.
- `rimbridge_ingame_mouse/status` reports the hold and client position.

To install, copy this mod folder into RimWorld's Mods folder and enable it with Harmony and RimBridgeServer. If the earlier prototype DLL is already installed in the game's global BridgeTools folder, move that copy out before enabling this mod so the tool IDs are registered only once.

Build with `dotnet build Source/RimBridgeInGameMouse.csproj -c Release`. Override the Steam reference paths with `-p:GameDir=<path>` and `-p:WorkshopDir=<path>` if needed. The build stages the companion DLL in `1.7/BridgeTools` for distribution inside the mod.
