# Changelog

## 0.1.65 — 2027-01-02

### Whisper
- **Larger mod offers now go through** — sending a mod was refused with "the offer does not fit the wire budget" whenever the offer summary (mod and author names included) overran the single tell-message limit; the offer is now packed into a compact form that fits comfortably for real mods, and only truly oversized summaries are refused with a clearer log line.

### Tablet
- **Overture's Twitch tab is now live** — pasting a Twitch channel link in the tab's own address box resolves the stream and plays it: the picture in a video card sized as a proper corner quarter of the window (about half the free height, top right), the channel's anonymous chat filling the rest of the width, a volume slider under the video, and the Subscribe + support pills beneath (a "Subscriber-only" chip when the stream is restricted). The optional video engine's trust check no longer rejects its own downloaded copy (archive installs kept failing it before, forcing audio-only).
- **Overture's Twitch video now fills about a quarter of the window, top right** — the video card is sized by the window's height (about half the free height) instead of a fixed quarter of the width, so it sits flush in the top-right corner as a proper corner quarter while chat keeps the remaining space (before, the card was a shallow strip and the picture looked tiny).

### Whisper
- **Whisper's action pills moved next to the clock** — while a conversation is open, the Send mod and sync/transfer pills now sit at the left edge of the status bar, right of the clock, instead of trailing the app name towards the screen's right edge.
- **The send-a-mod and new-message menus now match the in-app settings card** — both open as the same floating dropdown card as Whisper's settings (centred, drop shadow, title line, slide-down), with a search bar over the rows.
- **"Send to a friend" now finds the mod you pick** — pressing Send in a mod's drawer or in Whisper's send-a-mod picker failed with "Mod folder not found" for every mod; the chosen mod's folder is now resolved against Penumbra's mod directory before it is read, so the offer goes out as intended.

## 0.1.63 — 2027-01-02

### Data notice
- **Overture's Twitch screen watches the stream and its chat, and looks up the channel's support links** — pasting a Twitch channel, VOD or clip link asks Twitch (through the pinned link resolver) for the video stream and plays it in game; for a live channel the screen also reads the public chat anonymously (no account, no sign-in, no messages sent) and asks Twitch's public GraphQL endpoint for the channel's title, viewer count and support links (Patreon, Ko-fi, Subscribe, …). Those requests carry the channel name and leave your machine the same as opening the Twitch page in a browser; support links only open when you click a pill, and nothing happens unless you press Resolve.
- **Overture's new Music tab sends a YouTube link to YouTube** — pasting a YouTube or YouTube Music link in the Music tab asks YouTube, through the pinned link resolver, for that track's audio stream; the pasted link and the requests YouTube makes to serve it leave your machine, the same as opening the link in a browser. Nothing else is sent, and nothing happens unless you press Resolve.

### Tablet
- **Overture's Twitch tab now plays the stream video with live chat and support links** — pasting a Twitch channel, VOD or clip link resolves it, plays the picture in a video card (audio-only when the video can't be shown), shows the channel's chat beside it, a volume slider under the video, and Subscribe/support-link pills underneath (a “Subscriber-only” chip when the stream is restricted). Chat is read anonymously and plain-text (no emotes or sending yet); the video card falls back to audio when the optional video component isn't installed.
- **Overture now has a Music tab (single-track YouTube playback)** — the Radio/Twitch switch in the Overture window gains a third segment: paste a YouTube or YouTube Music link, press Resolve to see the track's title, uploader, duration and format, then Play to hear it in game. Playback uses the same in-game decode and mixer path as the Twitch strip; playback is one track at a time (no queue or search yet).
- **Overture now has Radio and Twitch tabs** — a segmented control at the top of the Overture window switches the card between the radio player and the Twitch test strip; no other behaviour changed.
- **Outfits captured in game now keep their Customize+ bone data** — before, the capture quietly dropped the bone edits and a saved outfit's Customize+ & Heels tab always read "saved without data"; capturing an outfit again now stores the profile, and nothing else changed for users.

### Whisper
- **The messaging app is now called Whisper** — same app, same features, same history; only the name has changed.
- **Whisper's own settings are now in the app** — a ⚙ cog appears in the status bar while Whisper is open; tap it to slide down the app's settings (the "New-message popups" switch, which moved out of the global Settings screen). The master Whisper on/off switch stays in Settings.

### Radio
- **The music app is now called Overture** — same app, same features, same station; only the name has changed.
- **Optional media components (opt-in)** — the Radio app can now offer one-time downloads of helper components (link resolver, script engine, video engine) that future media features will build on. This is **entirely optional**: nothing downloads unless you press Install, plain internet-radio streaming still needs no downloads and works exactly as before, and declining simply keeps those future features unavailable. Each row shows what the component does and its size before you choose, downloads come from the component's official published release (pinned and checksum-verified), and you can dismiss the panel forever. Windows, Wine/Proton and native Linux users each get the right variant for their system automatically.
- **Radio stays free of extra installs** — the stream itself is unchanged: fully managed in-game MP3 decode, no codecs, no system libraries, no accounts.

### Tablet
- **Settings moved to the notifications panel** — tap the ⚙ cog in the notifications panel header to open the full Settings screen (the panel closes behind it); the Settings tile is gone from the home screen.
- **Clearer close and minimize buttons in the status bar** — the ✖ and ➖ symbols now match each other in weight and sit properly centred inside their buttons instead of riding small and high.

## 0.1.61 — 2027-01-01

### Data notice
- **Outfit-sync handshake shares peer names in chat** — the new look-share feature exchanges consent signals through encoded chat tells between you and the friend you sync with (your character name/world and outfit manifest). Nothing is sent to any server beyond the game's normal chat. Consent is always explicit and revocable, and you can block animations, sounds or everything per partner. This release ships the consent handshake only — actual look transfer arrives in the next update.
- **Sync is new and experimental** — expect rough edges. If a request doesn't arrive, the wrong name shows, or anything else behaves oddly, please report it on the Wardrobe Discord (bug reports and feedback welcome) so it can be fixed quickly.

### Messages
- **Marketplace links turn into cards** — posting an XMA, Heliosphere, Glamour Dresser or Unvaulted link in chat now shows a small card under your message with the mod's title and picture (fetched in the background from the marketplace page) and a **Download with Wardrobe** button that queues it straight into the desktop app. `wardrobe://` share links unwrap into their real marketplace address.
- **Closing chats feels right** — the ✕ on a conversation row now always responds to a clean press-and-release (no more stolen or dead clicks), and the row slides away with a soft fade (instant with reduced motion). Closed chats stay closed across restarts but pop back when the friend messages you or you open them from the picker — history is never deleted.
- **No more duplicate chats** — the same friend can no longer appear as two conversation rows.
- **Timestamps removed** — message rows are cleaner without per-message times.

### Tablet
- **No more periodic flicker** — the whole tablet no longer redraws every few seconds when the desktop app is running (a repeated font push was rebuilding the text atlas each sync heartbeat).
- **Friendlier icons** — the Kupo! home tile and like button now show the moogle artwork.
- **Smoother app opening** — apps grow out of their icon with a softer, longer ease (snaps instantly under reduced motion).
- **Notification panel tabs** — the alerts panel has Tablet/Phone pill tabs, and its avatar bubble now actually loads your profile picture.

## 0.1.60 — 2027-01-01

### Transparency
- **Your picture shows in the tablet** — the desktop app now sends your signed-in profile picture, display name and profile id to the plugin on your own machine (localhost bridge only). The notifications panel's header bubble shows your picture, and clicking it opens your own profile card. Nothing new is collected or sent anywhere else.

### Messages
- **DMs arrive in the notifications sidebar** — a new tell/DM now appears as a row in the tablet's notifications panel (sender + a one-line preview) instead of the floating bubble that popped up over the game window. Rows are skipped while that conversation is already on screen, and the panel's Alerts switch parks new rows as before.
- **Tap a DM row to open the chat** — clicking a message row in the panel opens that conversation in the tablet's Messages app. If the tablet is closed or minimised, the chat opens in its own small pop-out window instead, showing the message along with your history with that person.
- **Chat scrolling behaves** — the popped-out chat no longer locks to the bottom: scrolling up with the mouse wheel now reads older messages, and the view follows new messages again once you scroll back down. The theme no longer flickers between colours for a frame when the desktop app pushes a new look.

## 0.1.59 — 2027-01-01

### Radio
- **New app: Radio** — listen to the desktop app's Pyre Radio station in game from the tablet's app grid. Shows the station and now-playing line (title refreshed from the station's status page), with play/pause and a volume slider. The Settings "Radio" switch turns the whole feature off (hides the tile, stops playback).
- Audio is decoded in game (fully managed MP3 decoder — no extra system codecs) and plays through the game's own BGM mixer, so the game's music volume governs it like in-game music.

### AetherLens & Kupo!
- **Profile pictures on feed posts** — post cards now show the author's avatar, and images that previously came up blank (the desktop app's WebP format) now decode and display, with the author's initial shown while a picture loads.
- **Card crops in game match the app** — when a post's picture is shown as a chosen section of the original (the app's crop-on-upload), the in-game card shows exactly that same section; opening the post shows the full picture.

### Tablet & phone
- **Mini-phone when minimized** — minimizing now tucks the window into a tiny phone: your wallpaper with a clock on its screen. Tap it to bring the tablet back; drag it to move it out of the way.
- **App window outline** — every app window's outline is drawn correctly again (it was being painted under the window's background).
- **Cleaner post pop-ups** — the Kupo post pop-up is more readable on glass and liquid themes and its comment box no longer rides up into the comment area.
- **Phone app windows slightly wider** — a touch more breathing room at the sides of app windows on the phone shape.

### Messages
- **Friend list stays fresh** — the friend picker reads from a ~10-minute cache warmed while Messages is open, so it opens instantly with current data instead of re-reading the game's list every time.

## 0.1.58 — 2026-12-31

### Messages
- **Plain-text tells** — messages you send from the Messages app now arrive as the words you typed. Anyone can read them normally, plugin or not — no more `‹│•WG1…` wire lines in the chat log. Long messages split into readable numbered parts ("(1/2) …") instead of encoded chunks.
- **No notification noise from DMs** — an incoming message lights the unread badge in the Messages app list; it no longer pops into the tablet's notification feed.
- **Messages arrive smoothly** — new messages auto-scroll into view and slide up into place with a soft fade, so a burst of messages reads as a gentle cascade.
- **Uniform pills** — the "< Messages" and "Pop out" pills, and the "Messages"/"+" pills on the list screen, now share one size and style; the chat composer lifts clear of the window's bottom edge.
- **Coming (in progress)** — plugin-to-plugin chats will switch back to encoded messages automatically whenever both sides run Wardrobe Atelier, keeping your tells scrambled to anyone else reading chat. Needs a "does the other side have Atelier?" handshake first; for now everything is sent plain so non-plugin friends always see readable text.

### Kupo!
- **Rebuilt from scratch** — cleaner top bar with sliding underline, non-uniform tab labels that never collide on the phone shape, a docked compose bar with a smaller + button pulled clear of the corner, and consistent spacing/colors throughout.

### Tablet & phone
- **"minimize" in the status bar** — one tap on the top bar now tucks the window away, same as the home-screen Minimize tile.
- **Emoji that render** — emoji now come from two merged symbol faces (validated before use), so ♥ ★ ✨ ⚔ and friends draw correctly even when the desktop app isn't running. (Astral-tier emoji like 😄 are still placeholder boxes — a game font limitation.)

## 0.1.57 — 2026-12-31

### Security
- **Secret-key protection** — the bridge now requires a secret key (an `X-Wardrobe-Token` header) on every request, so other programs on your PC can no longer poke at your mods. The key lives next to the Penumbra config; the Wardrobe app reads it automatically. **Update the plugin first, then the app** — an old app cannot talk to the new plugin.
- **Safer web fetching** — images and fonts the bridge downloads are restricted to trusted sources with size limits.
- **Protected profiles** — the Wardrobe server rejects tampering with account roles and avatars (migration 0061; apply it to the live database).
- **Safer mod updates** — updates are only offered when the downloaded mod's internal name matches the installed one.

### Items & outfits
- **Real item data** — new endpoints serve item names, icons and customization pictures straight from your game files (`/items/lookup`, `/items/icon`, `/items/customize-icon`, `/items/by-slot`), so gear slots show actual names and pictures instead of "Unknown item".
- **Async game reads** — game-data reads now run on the framework thread with timeouts and a status cache, fixing the stalls where the bridge wedged for several seconds during capture.
- **Penumbra metadata** — mod definitions and watch state are cached; the `/mods/changed-items` route resolves item slots correctly for Dawntrail.

## 0.1.48 — 2026-12-30

### Tablet
- **Glass & liquid cards** — the tablet mirrors the app's card style (elevated / flat / glass / liquid) for its profile card and panes.
- **App windows** — all apps share one padded, scrollable content area; the open/close zoom animation now clips the app UI to the animating card, and clicking outside the window (or Home) closes it with the same zoom-back.
- **Notifications** — the red dot is drawn without the stray "!" glyph.

## 0.1.47 — 2026-12-30

### New
- **Profile cards follow the app** — the tablet profile card is now drawn from a layout the Wardrobe app sends with each profile (`card_layout`), so layout changes made in the app appear on the tablet without a plugin update. Older app versions fall back to the built-in layout (unchanged).

## 0.1.46 — 2026-12-30

### New
- **3D avatar model capture** — the bridge can now read the local player's live character meshes out of the game (with Penumbra mods applied) for the Wardrobe app's 3D avatar viewer (`GET /glamourer/model`).

### Tablet
- **Notification bubble** — clicking anywhere on the tablet outside the open bubble dismisses it with the existing fade-out animation.
- **Kupo! app** — the compose button is now at the top-left, smaller, and drawn with the Kupo cat icon (now bundled as PNG — Dalamud can't decode WebP); the compose bubble opens below it.
- **Likes** — back to the heart (matches the desktop app), filled when liked.
- **App windows** — slightly smaller inside the tablet screen, no accent outline, and rounded corners stay clean when content reaches them.
- **Profile card** — tag pills follow the tablet theme's light/dark mode with legible text, keeping their glow.
- **Settings** — fixed scrolling through the Settings app.

## 0.1.45 — 2026-12-30

- Profile card: the Follow button is smaller and slimmer (smaller text, less padding, softer glow), tucked neatly beside the display name.

## 0.1.44 — 2026-12-30

- Profile card now mirrors the Wardrobe app's profile card: follower / following counts under the handle, "Joined Mon yyyy" line, the Follow button is a small button beside the display name, and the tag row has more breathing room above and below. (Posts are intentionally not shown on the tablet.)
- Build: cleared the two compiler warnings (Glamourer tuple nullability, unused field).

## 0.1.43 — 2026-12-30

- Maintenance update: Kupo! now only receives text posts — image (AetherLens) posts are filtered out in the Wardrobe app before the feed is pushed, so the tablet needs no code change; this release keeps Dalamud users in step with the 0.2.11 app update.

## 0.1.42 — 2026-12-29

- Profile card: tags now come from the database (`profiles.tags`) — creator / tester / founder — with the founder tag in pastel pink with a glow.

## 0.1.41 — 2026-12-29

### Kupo! app
- New **Kupo!** app on the tablet: three tabs (Following / Community / Trending), long post cards with the author's profile picture, age (`5m` / `3h` / `2d`), the cat like button and comment count.
- Post modal with the latest 3 comments, a **Write a comment...** box (Enter posts), and **Expand** to shift the modal into the right half with the full scrollable comment list.
- **Kupo!** speech-bubble composer next to the Kupo! button, fades in/out like the notification bubble; posts are limited to 300 characters.
- Feed data comes from the Wardrobe app over the bridge (`/notify` `kupo_feed`); likes and posts go back to the app for Supabase.

### Profile cards
- Tap a profile picture or author name in Kupo! or AetherLens to open an in-tablet profile card (avatar, display name, @username, tags, bio, store, **Follow/Following**, Close).

### Tablet
- Resizable in **Settings → Size** (60–125%, anchored so the tablet's top-left stays put); base 100% is the old 130%.
- 12h/24h clock in **Settings → Clock**.
- App windows scroll; the home screen doesn't. Apps open with an iOS-style zoom and a soft themed outline; a sliver of wallpaper shows below every app window.
- Mod settings sheet: two columns, optional section tabs, follows the main tablet theme.
- Notification bubble: fades in over the icons, clipped to the tablet, fixed size, no outline.
- Font now syncs from the Wardrobe app (downloaded TTF, fixed 20 px base scaled with tablet size).
- Theme sync from the app (`tablet_theme`): shell, app windows, mod settings sheet and dropdowns follow the app's theme picker.
- Home gesture bar is a single **Home** button with a soft glow; **Minimize** moved to a home-screen tile.

### Earlier in this series
- 0.1.40: Tokyo_Pink as the default tablet wallpaper.

## 0.1.40 — 2026-12-28

- Tokyo_Pink ships as the default tablet wallpaper (extracted from the assembly on first run).

## 0.1.39 — 2026-12-28

- New **AetherLens** app with an image feed and post detail (image left, comments right).
- Comments posted on the tablet go to Wardrobe through the desktop app.
