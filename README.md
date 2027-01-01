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

