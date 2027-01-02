# Runtime media components — design and pinned catalogue

Status: **pure layer + installer + first-run panel shipped.** The impure platform probes
(`Security/MediaPlatformProbe.cs`), the downloader/installer (`Security/MediaComponentInstaller.cs`)
and the Radio screen's setup panel (`Ui/RadioSetupPanel.cs`) build on the pure contract in
`WardrobeBridge/Security/MediaComponentPlan.cs` + `MediaSetupRules.cs` (and their tests).

This covers the AetherPhone-style pattern the user asked about: a game media feature that, on
first use, offers an "Install (N MB)" prompt and downloads a pinned, SHA-256-verified component
into the plugin config directory. Users run the game on **Windows** and on **Linux under Wine/
Proton (XIVLauncher)**, so the planner must pick the right artefact per platform.

> **Radio is not part of this story.** The tablet's Radio app is a managed MP3 decoder over a
> plain HTTP stream (`RadioCore`, `Radio/RadioFrames.cs`, NLayer). It downloads **nothing** on any
> platform, and `MediaComponentPlan.NeededForRadio` is `false` for every component — pinned by
> tests. Nothing in this document may change that.

## 1. Platform detection

### What the .NET runtime actually reports

- Native Windows: `RuntimeInformation.IsOSPlatform(OSPlatform.Windows)` is true.
- Linux under Wine/Proton: the game process is a **Windows** process, so `OSPlatform.Windows` is
  true and `OSPlatform.Linux` is **false**. The runtime cannot see the Linux host.
- Real Linux: `OSPlatform.Linux` is true.

So `OSPlatform.Linux` reliably identifies a genuine Linux process, but it can never tell
"native Windows" from "Windows under Wine".

### AetherPhone's approach (evaluated)

AetherPhone's `Core/Video/WineEnvironment.cs`:

```csharp
var ntdll = GetModuleHandle("ntdll.dll");
return ntdll != nint.Zero && GetProcAddress(ntdll, "wine_get_version") != nint.Zero;
```

This is the **authoritative** Wine signal: `wine_get_version` is an export Wine adds to its
`ntdll.dll`, so it is present iff Wine is driving the process. AetherPhone also reads
`wine_get_host_version` (gives "Linux"/"Darwin") in `Core/Platform/WineHost.cs`.

Its own docs note the caveat that matters for our fallback plan: *"XIVLauncher Wine can hide
`wine_get_version` while still allowing host processes."* AetherPhone then relies on the
`__wine_unix_spawnvp` ntdll export being present (that is what their native-child launch
needs), and it can probe the host with `uname -s` on a worker when the launcher hides the
version string.

### Recommendation

**Primary signal — ntdll exports** (`GetProcAddress(GetModuleHandle("ntdll.dll"), …)`):
1. `wine_get_version` present → Wine.
2. else `__wine_unix_spawnvp` present → Wine (survives a hidden version string; it is also
   exactly what a native-Linux child launch needs).

**Fallback signal — when no export resolves** (some launchers strip them):
- the prefix registry key `HKCU\Software\Wine` / `HKLM\Software\Wine` exists (verified present in
  our Proton prefix's `system.reg`: `Software\Wine\LicenseInformation`, `\Ports`, `\Time Zones\…`),
  **or**
- the `Z:\` drive root exists (Wine maps the Linux root there by default), **or**
- a Wine-only environment variable name is present (`WINEPREFIX`, `WINEARCH`, `WINEDEBUG`,
  `WINELOADER`, `WINEDLLOVERRIDES`).

The pure classifier in `MediaComponentPlan.Classify` applies exactly this order: `IsLinux` first
(a real Linux process is never "Windows under Wine"), then primary exports, then fallback. A
probe where nothing says Wine is native Windows.

The IMPURE probes (P/Invoke `GetModuleHandle`/`GetProcAddress`, `Microsoft.Win32.Registry`,
`Environment.GetEnvironmentVariableNames`, `Directory.Exists(@"Z:\")`) are NOT written in this
task — a follow-up fills a `MediaComponentPlan.Probe` and calls `Classify`/`Plan`.

### Our dev-box reality

The dev box is Linux (CachyOS, kernel 7.4) with the game under Wine via XIVLauncher at
`/mnt/Ganymede/ffxiv/dev.goats.xivlauncher` (Proton prefix in `protonprefix/`, `Z:` root present,
Wine registry keys present). The pure tests take injected probes and never read the host OS, so
they pass identically on this Linux box and on Windows CI.

## 2. Component × platform artefact table

Legend: **✓ verified** = size and/or digest confirmed from an upstream source in this session;
**TODO UNVERIFIED** = not confirmed here, value left null/0 in the code with a TODO note — never
invented.

| Component | Platform cell | Asset | Size | Source | Verification |
| --- | --- | --- | --- | --- | --- |
| mpv (libmpv) | Windows native | `mpv-dev-lgpl-x86_64-20261102-git-a687796d9d.7z` → `libmpv-2.dll` | 29,029,444 B archive ✓ (DLL 101,742,080 B) | upstream `github.com/zhongfly/mpv-winbuild/...` **now 404** (builds rotate ~30 days); mirror `media.aetherphone.net/guides/deps/mogcast/mpv/2026-11-02-a687796d9d/…` ✓ | ✓ release `sha256.txt` + GitHub asset digest; DLL SHA-256 `0c05c3ae…7be41f` (re-extracted from the mirror 2027-01-02, digest matches) |
| mpv (libmpv) | Windows under Wine | same Windows asset | same | same | same |
| mpv (libmpv) | Linux native | `libmpv.so.2` from the distro | n/a | distro package | **not downloaded** (distro-provided) |
| yt-dlp | Windows native | `yt-dlp.exe` | 23,575,744 B ✓ | `github.com/yt-dlp/yt-dlp/releases/download/2026.10.26/yt-dlp.exe` | ✓ signed `SHA2-256SUMS` digest `f5389d36…177a7d` (re-checked 2027-01-02) |
| yt-dlp | Windows under Wine | `yt-dlp_linux` (native Linux build) | 41,166,968 B ✓ | `…/2026.10.26/yt-dlp_linux` | ✓ digest `767ba9dc…c6795` (same signed sums); size from the release asset list, ELF magic verified, 2027-01-02 |
| yt-dlp | Linux native | `yt-dlp_linux` | 41,166,968 B ✓ | same | ✓ digest; size 2027-01-02 |
| deno | Windows native | `deno-x86_64-pc-windows-msvc.zip` → `deno.exe` | 42,917,472 B archive ✓ (exe 98,081,568 B) | `github.com/denoland/deno/releases/download/v2.9.8/…` | ✓ release `.sha256sum` + asset digest; exe SHA-256 `92439780…79266` (re-checked 2027-01-02) |
| deno | Windows under Wine | same Windows asset | same | same | same |
| deno | Linux native | `deno-x86_64-unknown-linux-gnu.zip` → `deno` | 41,963,064 B archive ✓ (binary 96,055,992 B) | `…/v2.9.8/deno-x86_64-unknown-linux-gnu.zip` | ✓ release `deno-x86_64-unknown-linux-gnu.zip.sha256sum` digest `e890975b…f6c4609`; binary SHA-256 `368bca08…da7`, measured 2027-01-02 |

### Pin update, 2027-01-02

All six downloadable cells are now fully pinned (asset size + SHA-256), so the catalogue has no
`TODO UNVERIFIED` cells left. Two things changed on the Linux side and one on Windows:

- **yt-dlp**: the pins stay on **2026.10.26** — later releases (2026.11.23+) break YouTube
  resolution (an "unrecognized [" error reported by players on that version, matching
  AetherPhone's note). The pinned `yt-dlp_linux` is 41,166,968 B (ELF executable), same signed
  `SHA2-256SUMS` digest as before.
- **deno** (Linux): the gnu x86_64 zip name follows deno's release naming; the digest now comes
  from the release's own `.sha256sum` asset and the size from its asset list.
- **mpv** (Windows): `zhongfly/mpv-winbuild` only keeps ~30 days of builds, so the pinned
  2026-11-02 build's upstream URL was already **404** on 2027-01-02. The `Pin` now carries a
  `Mirrors` list that is tried **first** — AetherPhone's byte-identical mirror
  (`media.aetherphone.net/…/2026-11-02-a687796d9d/…`) — with the canonical upstream URL kept as
  the last source. A mirror is only a transport choice: the archive is still checked against the
  pinned SHA-256 and the extracted `libmpv-2.dll` is checked against its payload digest
  (`0c05c3ae…7be41f`), so a mirror cannot substitute bytes.

### What the downloader contacts (data-collection note)

Installing a component is **user-initiated** — the user presses the Install button on the
Radio screen's setup panel; there is no silent background download. Each install contacts one of
the pinned hosts:

- `github.com` (via `objects.githubusercontent.com`, the release asset CDN) — the asset itself
  plus the redirects GitHub issues for release downloads;
- `media.aetherphone.net` — AetherPhone's mirror of the pinned mpv build (tried first);
- `objects.githubusercontent.com` is also where `github.com/denoland/...` and
  `github.com/yt-dlp/...` redirect.

Only a plain `GET` per asset is made; nothing is uploaded and no identifier is sent beyond the
`WardrobeAtelier-Media/1.0` User-Agent and the requested file. The Radio stream itself never
touches any of these hosts (radio needs no component).

### Runtime invocation difference per platform

- **Windows native**: run `.exe` directly (`yt-dlp.exe`, `deno.exe`); load `libmpv-2.dll` from its
  verified path only (never Windows' DLL search), with mpv's own yt-dlp lookup disabled when no
  verified yt-dlp exists.
- **Windows under Wine**: mpv/deno are Windows binaries and load/run as on Windows. yt-dlp uses the
  **native Linux** binary because **`yt-dlp.exe` can die on start with SIGFPE under Wine**
  (AetherPhone documents this for 2026.10.26 too — their pin does not fix it). The Linux binary
  must be `chmod +x`'d and launched through a host process: Wine exposes `__wine_unix_spawnvp`
  in `ntdll`, and a Unix path is `Z:\…` (or the `\\?\unix\…` prefix). If `__wine_unix_spawnvp`
  is absent, native-child launch is unavailable and the Wine cell degrades to the Windows exe.
- **Linux native**: run `yt-dlp_linux` / `deno` binaries (chmod +x) directly; use the distro's
  `libmpv.so.2` (no download).

Note on Linux video: AetherPhone's `LinuxVideoCodecs.cs` is only about **Media Foundation under
Wine** needing the host's GStreamer codec plugins (it prints distro install commands per distro);
it does not ship a Linux libmpv. The Linux audio path in our plugin is already managed (NLayer),
so this table's "no Linux mpv download" matches that.

## 3. Storage layout (under the plugin config directory)

When a downloader is written, mirror AetherPhone's layout so the marker discipline carries over.
Root: the Dalamud plugin config directory (`PluginInterface.ConfigDirectory`, the same place
`SyncStore`/`BridgeToken` use), a subfolder per component family:

```
pluginConfigs/WardrobeBridge/
  mediadeps/
    mpv/
      libmpv-2.dll
      .version        # the pinned version/tag that was installed
      .sha256         # digest of the verified payload (trust marker)
    yt-dlp/
      yt-dlp.exe      # Windows cell
      yt-dlp_linux    # Linux / Wine cell (chmod +x)
      .version
      .sha256
      .highest-yt-dlp # anti-rollback: highest accepted tag for the channel
    deno/
      deno.exe
      deno
      .version
      .sha256
```

Rules carried from AetherPhone's markers (for the future downloader to honour):
- A file with a matching `.sha256` marker is trusted without re-hashing on the hot path.
- The marker is deleted before a replacement; a missing marker requires a matching pinned hash or a
  verified download.
- Each component has a download cap and an extraction cap about 3× its current size.
- yt-dlp keeps the highest accepted tag per channel in `.highest-*` and refuses an older tag, so a
  replayed old release cannot roll yt-dlp back.

## 4. First-run prompt flow

Per component, on first use of a feature that needs it:
1. The planner returns the decision for this platform (`MediaComponentPlan.Plan(probe)`).
2. If a patchable component is **needed and not installed**, show an "Install (N MB)" prompt
   **before any download starts**, with N from the pin's `SizeBytes`.
3. "Not now" is honoured **per component**: that component stays uninstalled; the feature that
   needed it stays unavailable (with a short reason line), and other components can still be
   installed independently.
4. Radio never shows a prompt: it has no component.

`Plan` already yields the size to show (`Decision.Pin.SizeBytes`) and whether a cell is a real
download (`Pin` non-null). The prompt copy lives in the follow-up feature; keep it English and
Wardrobe Atelier-facing.

## 5. Failure and retry copy

Suggested (user-facing, English, Wardrobe Atelier copy):
- Download failed verification: *"The download didn't match its expected checksum and was
  deleted. Retry to download again."*
- Size/cap exceeded: *"The download was larger than expected and was stopped."*
- No source answered: *"Couldn't reach the download source. Check your connection and retry."*
- Native-child launch under Wine unavailable: *"This Linux feature needs the launcher to allow
  native processes."* (only relevant once the Wine yt-dlp path ships)

Retry is per component and re-runs the same verification; a failed download is deleted, never
kept.

## 6. Invariants (tested)

- Radio needs no component on any platform (`NeededForRadio` false everywhere).
- Every component has a catalogue cell for both OS families ("windows"/"linux") — a missing cell
  fails the tests.
- A downloadable cell carries a verified size+digest, or is explicitly marked TODO/UNVERIFIED.
- Classification order: real Linux first, then ntdll exports (primary), then registry/`Z:`/env
  (fallback), else native Windows.

## 7. Follow-up (not done here)

1. ~~The **impure probes**~~ — done in `Security/MediaPlatformProbe.cs` (ntdll exports, registry,
   `Z:` root, env names; cached lazily on the first Radio open).
2. ~~The **downloader service**~~ — done in `Security/MediaComponentInstaller.cs` (HTTP fetch with
   caps, streamed SHA-256 verify, SharpCompress extraction for 7z/zip, marker files, atomic
   replace, per-component retry) plus the Radio screen's first-run setup panel
   (`Ui/RadioSetupPanel.cs`).
3. ~~Measure the **TODO UNVERIFIED** cells~~ — done 2027-01-02; see "Pin update, 2027-01-02"
   above. The mpv upstream 404 is handled with the mirror-first `Pin.Mirrors` list.
4. Any feature code that actually consumes these components (playing a song/video link, i.e.
   wiring the player to libmpv/yt-dlp/deno) — radio is excluded and must stay so. The setup panel
   currently shows on first Radio open and is dismissible; nothing gates the radio stream.
