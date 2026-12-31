# Naming

Three names, one product. Keep them straight so a copy fix never turns into a
protocol break.

| Name | What it is |
| --- | --- |
| **Wardrobe** | The desktop app (the-wardrobe repo, package `ffxiv-clothing`). |
| **Wardrobe Atelier** (short: **Atelier**) | The in-game companion plugin and its tablet/phone UI. Display name only. |
| **WardrobeBridge** | Internal identity: repo name, `AssemblyName`, namespace, config folder, token file, HTTP API host. Never renamed. |

Say "ah-TEL-yay" for Atelier.

## What says "Wardrobe Atelier"

Everything a player or the desktop app reads:

- Dalamud manifest `Name` (`WardrobeBridge.json`) and the repo `README.md` title
- ImGui window titles and captions
- log messages shown in the app's log viewer (`LogRing`, `_log`)
- HTTP response `error` strings and notification text pushed to the app
- In-game settings rows and help text

## What keeps "WardrobeBridge"

Protocol and identity. Renaming any of these breaks installs, configs, or the
app <-> plugin handshake:

- `AssemblyName`, `RootNamespace`, namespaces, class and file names
- config folder `pluginConfigs/WardrobeBridge`
- token file `wardrobe_token.txt`
- HTTP routes, JSON field names, host/port conventions
- error-code prefixes `WB-`, `MSG-`
- the Dalamud plugin internal name / update channel

Comments and code identifiers may say "bridge" as a technical noun (the HTTP
bridge); that is fine.
