# Wardrobe Atelier

The in-game companion to the Wardrobe desktop app. A Dalamud plugin that exposes a
small localhost HTTP API for the Wardrobe desktop app to list and toggle Penumbra
mods. Toggles go through Penumbra's IPC API (`TrySetMod`), so changes apply
immediately in-game.

Internals — assembly, namespace, config folder — stay `WardrobeBridge`; see
`docs/naming.md`.

## Install (users)

In-game: `/xlplugins` → Settings → **Experimental** → Custom Plugin Repositories,
paste:

    https://raw.githubusercontent.com/juush/wardrobe-bridge/main/repo.json

Save, then install **Wardrobe Atelier** from the plugin list.

## Build

Requires the .NET SDK and a Dalamud installation (auto-detected at
`~/.xlcore/dalamud/Hooks/dev` on Linux, `%APPDATA%\XIVLauncher\addon\Hooks\dev`
on Windows, or set `DALAMUD_HOME`).

    dotnet build -c Release

Load the plugin from Dalamud dev mode by pointing it at the build output.

## Use

The plugin is headless: once loaded it runs the bridge in the background. There is
no UI yet. Port (default 5731) and target Penumbra collection (empty = current
collection) are in the plugin config file. Wardrobe Settings must use the same
port.

Protocol: see `docs/penumbra-bridge.md` in the Wardrobe repo.

## Layout

- `Plugin.cs` — Dalamud entry point and service injection.
- `Configuration.cs` — persisted plugin config.
- `Penumbra.cs` — wrapper over `Penumbra.Api` IPC subscribers.
- `HttpBridge.cs` — `HttpListener` serving `/status`, `/mods`, `/mods/enabled`.
- `Ui/IUiPanel.cs`, `Ui/UiHost.cs` — optional UI panel host. Register a panel
  with `UiHost.Add` to add UI; no panels registered means no UI.

