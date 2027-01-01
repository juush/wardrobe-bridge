# AGENTS.md

## Naming: Wardrobe Atelier vs WardrobeBridge

**Wardrobe Atelier and WardrobeBridge are the same thing.** "Wardrobe Atelier" is the front-end facing name (Dalamud manifest `Name`, README, all user-visible copy: notifications, log messages shown in the app, window titles). "WardrobeBridge" is the internal identity (repo, `AssemblyName`, namespace, config folder, token file, HTTP API host) and must never be renamed — renaming breaks the plugin config dir, update channel, and app↔plugin handshake.

User-facing strings say **Atelier**; identifiers, routes, JSON keys, token file, error-code prefixes (WB-, MSG-) say **WardrobeBridge**. Full table: `docs/naming.md`. Pronounce Atelier "ah-TEL-yay".

## Commit checkpoint rule (user directive, 2026-12-31)

Whenever a change is implemented and verified, COMMIT it immediately (no tag/release — tags
remain release-only). Purpose: trivial rollback via git instead of hunk surgery on a dirty tree.
Commit after: each discrete feature/fix lands and builds+tests green. Never bundle unrelated
work into one commit. Untracked test assets belong in the same commit as their feature.
