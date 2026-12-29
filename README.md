# CF_Jailbreak — external ESP overlay for CrossFire NA x64 (kernel read backend)

A read-only external ESP for the 64-bit Z8Games CrossFire NA client (`crossfire.exe` + `CShell_x64.dll`,
version 1507). The live game is protected by XIGNCODE3, which denies every usermode read of the game
process, so the reader uses a kernel read/write primitive instead:

* a signed, old (2016) vulnerable `RTCore64.sys` image is embedded in the executable and loaded only
  while the tool is attached;
* it is used to walk the game's page tables and read physical memory through one-shot PTE remaps
  (no injection into the game, no writes to game memory, no usermode `ReadProcessMemory` on the game);
* the tool paints a click-through, never-focused, topmost layered overlay over the game's client area.

Features: **enemies only** (teammates and dead players never get ESP or aim), 2D boxes (full / corner /
filled), health bars, names, distances in metres, tracelines, head markers, a body-aligned stick
skeleton, max-distance filter, optional enemy-only radar, FOV circle, external mouse aimbot with
selectable aim key / target / smoothing (smoothed acceleration and braking, velocity lead tuning),
recoil compensation with two modes (Off / Light; pauses while reloading), hotkeys, a
dark themed startup picker with a plain-language description under every option (Visuals / Aimbot /
Colors) and an INI config generated on first run. The overlay follows the game's client area in
whatever window mode the game uses and never resizes or restyles the game window. The tool closes
itself automatically when CrossFire closes, unloading the driver. There is no in-game menu: the picker
is shown once before the overlay starts, and ESP toggles can still be changed with F1–F11 in game.

> **Use at your own risk — disposable accounts only.**
> CrossFire runs XIGNCODE3 and Z8Games bans accounts for ESP/overlay/memory-reading tools. The tool
> loads a kernel driver with a publicly known vulnerable signature while the game is running; that is
> visible to anti-cheat and to the kernel and can be flagged or blocked at any time. Kernel-mode memory
> access can also crash the machine (several such crashes happened during development; see `STATUS.md`).
> This project is for learning and private testing on accounts you can afford to lose. There is no
> guarantee of undetectability, and the live game has **not** been tested with this backend yet.

---

## 1. Build

No Visual Studio or SDK is needed. The build uses the C# 5 compiler that ships with .NET Framework 4.x
(`C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe`) and only in-box assemblies
(`System.dll`, `System.Core.dll`, `System.Drawing.dll`, `System.Windows.Forms.dll`):

```bat
build.cmd
```

Output: `dist\AppHost.exe` (x64, winexe, manifest `app.manifest` = asInvoker + DPI aware; it
self-elevates with UAC `runas` when needed).

### Driver image (not in this repository)

The signed driver is **not** published here. To build a self-contained executable, place it at:

```
driver\drv.sys
```

This is the old 2016 signed `RTCore64.sys` (14 024 bytes, signer `CN="MICRO-STAR INTERNATIONAL CO., LTD."`,
also known as the PPLKiller copy). If the file is present, `build.cmd` embeds it as the managed resource
`AppDrv`; if it is missing, the exe still builds and falls back to a `drv.sys` next to the exe or in
`driver\drv.sys` next to the exe.

`driver\` and `*.sys` are git-ignored.

Project layout:

```
CrossfireESP\
  build.cmd, run.cmd, cleanup.cmd, app.manifest, README.md, STATUS.md
  driver\drv.sys            (local only, embedded at build time)
  src\
    Program.cs              entry point, args, single-instance mutex, elevation relaunch, picker flow
    Picker.cs               dark themed startup picker (Visuals / Aimbot / Colors, key capture)
    Aimbot.cs               external mouse aimbot + FOV targeting + mouse-based recoil control
    DriverHost.cs           transient service/file lifecycle, legacy RTCore64 stop/restore
    KernelRw.cs             kernel R/W primitive: PTE bank, one-shot slots, process/module/region APIs
    Memory.cs               ProcessMemory (kernel backend), modules, PEB, regions, process lookup
    Scanner.cs              signature scan + LEA xref global resolver, validators
    Engine.cs               reader thread: attach, resolve globals, build snapshots
    Config.cs               apphost.ini load/save
    Overlay.cs              layered overlay window + message pump
    Renderer.cs             ESP drawing into a 32bpp PArgb bitmap
    Hotkeys.cs is in Program.cs (GetAsyncKeyState polling)
    Math3D.cs, Demo.cs, Log.cs, Native.cs
    ScanTest.cs, KTest.cs, Diag.cs   test / diagnostic modes
  tools\                    research probes (RtProbe, TsProbe, XhProbe, PhysScan, RtTest) — not part of dist
  dist\                     build output and test logs (git-ignored)
```

## 2. Run

Put the signed image at `driver\drv.sys`, run `build.cmd`, then:

| Command | What it does |
|---|---|
| `run.cmd` | One-click launcher: builds `AppHost.exe` on first use, elevates once via UAC, stops/deletes a stale `winapphlp` helper service if no `AppHost.exe` is running, stages the driver file under its neutral name if needed and starts `AppHost.exe`. On exit the helper service and file are removed again. Before **Done**, close MSI Afterburner and RivaTuner Statistics Server (RTSS) completely from the notification area/tray: they keep the `RTCore64` device busy and RTSS is hooked into the game. The tool never closes them for you (that crashed the game once); the picker shows a warning and returns until they are gone. |
| `cleanup.cmd` | Self-elevating one-click cleanup: stops/deletes the `winapphlp` service and deletes `winapphlp.sys` if an interrupted run left them behind. Close `AppHost.exe` first. |
| `dist\AppHost.exe` | Same, self-elevates via UAC if started non-elevated. If the staged driver file is absent, the app writes it itself; some AV products block loading a driver written by the same process (`StartService error 225`), in which case use `run.cmd` or copy `driver\drv.sys` to `%SystemRoot%\System32\drivers\winapphlp.sys` elevated once. |
| Picker → **Done** | Dark themed picker with **Visuals**, **Aimbot** and **Colors** tabs (toggle switches, sliders, box-style/target selectors, colour swatches, key-capture dialog). Saves the selected features to `dist\apphost.ini` and starts the reader + overlay. The driver is **not** loaded while the picker is open or while `crossfire.exe` is not running. |
| Picker → **Exit** | Quits without touching the driver. |
| `AppHost.exe --no-picker` | Skip the picker and start with the saved `apphost.ini`. |
| `AppHost.exe --demo` | Show the overlay with synthetic animated players. No game, no driver, no memory reads. Good for checking rendering/hotkeys and configuring colours. |
| `AppHost.exe --selftest` | Math/config/demo unit tests (writes `selftest.log`). No driver. |
| `AppHost.exe --scantest` | Scanner test against a synthetic module in a helper process using the usermode reader. No real game. |
| `AppHost.exe --ktest` | Kernel backend self-test on its own process and a throwaway child (writes `ktest.log`). Elevates and loads the driver. |
| `AppHost.exe --kscantest` | Scanner test through the kernel backend against a synthetic helper process (writes `kscantest.log`). Elevates and loads the driver. |
| `--config <path>` | Use a different INI file (default `apphost.ini` next to the exe). |
| `--console` | Attach a console for live log output. |
| `--help` | Usage. |

**Recommended order in game:** close MSI Afterburner / RTSS (tray icon → Exit), start the game and
log in with the tool closed, let XIGNCODE3 startup checks finish and enter a match, then start
`AppHost.exe` via `run.cmd` and press **Done**. When the game exits, the tool unloads the driver,
restores the MSI `RTCore64` service and closes itself automatically; to stop it while the game is
still open, hold **END** for about one second. After exiting, restart Afterburner / RTSS yourself if
you want the OSD back.

**Elevation matters.** `patcher_cf.exe` requires administrator and starts the game at High integrity.
`AppHost.exe` needs administrator rights for the kernel backend and self-elevates when needed. The
legacy usermode diagnostic `--diag` is kept only for offline/non-game use: it refuses to run when
`crossfire.exe` is running.

**Display mode.** The overlay uses `UpdateLayeredWindow` (DWM) and simply tracks the game's client
rectangle (`GetClientRect` + `ClientToScreen`) with per-monitor DPI awareness. It never calls
`SetWindowLongPtr`/`SetWindowPos` on the game, so it does not resize, restyle or move the game window.
In windowed and borderless modes the overlay is composed on top; in exclusive fullscreen the game's
swap chain may cover any external overlay. It is only shown while a window of the game process is in
the foreground and not minimised.

**Exit.** Hold **END** for about one second (F12 saves the INI first if you want to keep your toggles).
On clean exit the tool stops and deletes its service and restores the MSI `RTCore64` service.

## 3. Hotkeys

| Key | Toggle | Key | Toggle |
|---|---|---|---|
| F1 | master switch | F7 | head marker (filled circle) |
| F2 | boxes | F8 | skeleton (bones) |
| F3 | names | F9 | FOV circle |
| F4 | health bars | F10 | radar |
| F5 | distance | F11 | on-screen status text |
| F6 | tracelines | F12 | save `apphost.ini` |

Hotkeys are polled with `GetAsyncKeyState`; no keyboard hooks are installed.

## 3.1 Aimbot, FOV circle and recoil control

All three are configured in the **Aimbot** tab of the picker (and in `[aimbot]` / `[colors]` in
`apphost.ini`). They are off or cosmetic by default: `aim_enabled=0`, `draw_fov=1` (75 px gold
circle), `recoil_mode=0` (off). Aimbot and recoil only act when the local player is alive, and aim
targets are living enemies only.

* **FOV circle** – drawn around the centre of the game client (same centre the aimbot uses) with
  radius `fov_size` in client pixels and colour `fov` (Colors tab). `draw_fov=0` hides it. It is also
  shown in `--demo` for previewing.
* **Aimbot** – when `aim_enabled=1` and the **aim key** is held, the tool picks the enemy closest to
  the screen centre inside the FOV circle and moves the real mouse toward it with `SendInput` relative
  moves (no game memory writes, no injection). Details:
  * `aim_key`: any keyboard key or mouse button, chosen with the key-capture dialog in the picker
    (`1` = left mouse, `2` = right mouse, `4` = middle, `5`/`6` = Mouse 4/5, or a virtual-key code;
    names such as `lmb`, `rmb`, `mouse5` are also accepted in the ini).
  * `aim_target`: `0` = head centre (93 % of body height from the feet), `1` = chest (68 % of body
    height from the feet).
  * `aim_smooth`: 1 (fastest) to 20 (slowest). The aim velocity ramps toward `error / (smooth + 1)`
    (in px per 1/60 s frame) with a soft acceleration limit (`4 px/frame²`), a stronger braking limit
    (`8 px/frame²`) when slowing down near the target, and a reverse-direction damp (`×0.2`) so the
    crosshair settles without ringing. Speed is capped at 60 px per 1/60 s frame, fractional pixels
    are accumulated, and motion stops inside a 1.5 px deadzone. The ramp is frame-time independent
    (30/60/120 fps settle the same way); tune `aim_smooth` together with your in-game sensitivity.
  * `aim_lead_ms` (default `70`, 0–200) and `aim_lead_scale` (default `1`, 0–2.5): moving targets are
    led along their smoothed velocity for `min(snapshot age, aim_lead_ms) × aim_lead_scale`. Set
    `aim_lead_scale=0` to disable lead, or lower it if the crosshair overshoots strafing enemies.
  * Teammates, the local player and dead players are never targeted (the engine does not even list
    them in the snapshot; the aimbot also checks `IsEnemy` and `Health > 0` itself). Every frame
    picks the living enemy strictly nearest to the crosshair centre inside the FOV circle (no
    hysteresis), so a nearer enemy entering the circle takes over immediately. Snapshots older than
    400 ms are ignored instead of pulling toward a stale position.
  * While firing with recoil **Light**, the aim ramp doubles (`×2`) and a gentle extra downward pull
    (~20 px/s) is applied continuously on top of the base Light recoil, even on frames where the
    aim slide emits no pixel. It resets immediately when the target is lost or fire is released.
  * Reload handling is input-based: pressing `reload_key` (default `R` = `82`) pauses the downward
    recoil pull and combat boost for `reload_pause_ms` (default `1800`, 0 = off). The aim itself
    keeps tracking. Local death or a focus/alt-tab gap resets all aim/recoil/reload state at once.
  * It only runs when the game window is the foreground window; `SendInput` moves the desktop mouse,
    so it is intended for windowed / borderless mode like the overlay. If your in-game sensitivity is
    high, raise `aim_smooth` toward 2–4; use 1 for the fastest snap.
  * There is no visibility/occlusion check (it only has the same player list as the ESP), so it can
    pull toward enemies behind cover.
* **Recoil compensation** – two modes only (`recoil_mode`): `0` = **Off** (the mouse is never moved
  for recoil) and `1` = **Light** (while the left mouse button / fire is held and the game is
  foreground, the tool nudges the mouse down gently by `12 px/s`, with fractional-pixel accumulation
  and no tuning slider). Pressing the reload key pauses the downward pull for `reload_pause_ms`.
  Combined with aim, the additional ~20 px/s pull described above applies while aiming and firing a
  target. This is a mouse-based compensation, not true memory no-recoil, and it does not write game
  memory; per-weapon recoil profiles are not implemented because the weapon-ID offset has not been
  verified on this build. The legacy `recoil_control` key is still read for old INI files.
* **Colours** – the Colors tab has swatches (native colour picker) for Enemy, Name, Traceline, Head
  marker and FOV circle, plus a "Reset colours" button. Ally colours are gone because teammates are
  never drawn.
* **Footprint / detection** – an aimbot that moves your mouse is far more obvious in-game and to
  anti-cheat / reports than a pure overlay. The same disposable-account rules apply; nothing here is
  undetectable.

## 3.2 Stealth / exposure (what the tool does and what it cannot hide)

Nothing here makes the tool undetectable. Within that limit the tool is built to leave the smallest
footprint it can while still reading the protected game:

* **Neutral names:** exe `AppHost.exe`, picker title/class `AppHost`, config `apphost.ini`, overlay
  window class `WindowsForms10.Window.8.app.0.141b42a_r6_ad1` (empty title, `WS_EX_TOOLWINDOW`,
  `WS_EX_NOACTIVATE`, `WS_EX_TRANSPARENT`), mutex `Local\{A4F1C0E7-…}`, service `winapphlp`
  ("WinApp Helper"), driver file `%SystemRoot%\System32\drivers\winapphlp.sys`, log
  `%TEMP%\~ah_<pid>.log`. No autostart, no registry entries, no network traffic.
* **On-demand driver:** the driver is only loaded when `crossfire.exe` is actually running and the
  reader attaches; while waiting for the game, or while the picker is open, no service/driver is
  loaded. When the game process disappears, the reader closes the device, unloads the driver and
  restarts the MSI `RTCore64` service.
* **Self-cleaning:** the service is created with demand start, then stopped and deleted on clean exit
  (also on driver-test exit). If a previous run was killed, the next run cleans up the leftover service
  stops it or, if MSI Afterburner / RTSS is still running, leaves it alone and waits. The tool
  **never terminates** Afterburner/RTSS processes: RTSS injects its OSD hook into CrossFire, and
  killing it while the game is running crashed `crossfire.exe` (C0000005, 2026-12-28). The picker
  warns and asks you to close them from the tray, then re-opens; `--no-picker` shows the same
  warning and the reader attaches automatically once they are closed. Restart them yourself after
  the tool has exited if you want the OSD back. The MSI `RTCore64` service is restarted when the
  tool unloads/exits.
* **Staged driver file:** `run.cmd` writes the signed image once to
  `%SystemRoot%\System32\drivers\winapphlp.sys` and leaves it there. It is needed for every launch and
  avoids AV blocking the load (error 225). Delete it manually after testing if you want no driver file
  on disk (it will be re-staged on the next `run.cmd`).
* **No writes to the game, no injection, no hooks, no DLLs, no usermode attach to the game** (the
  legacy `--diag`/usermode paths are for synthetic/offline tests only).
* No status/branding panel by default (`show_status=0`); the status panel lists diagnostics and
  hotkeys, so only enable it (F11) for testing, never in a real match.

What cannot be hidden:

* While attached, a kernel driver is loaded and enumerable by the kernel and by anti-cheat. It has a
  publicly known old MSI signature (`RTCore64.sys`), even though the file and service names are neutral.
  Service creation/start and the device `\\.\RTCore64` are observable events.
* XIGNCODE3 can enumerate processes and topmost overlay windows. A topmost layered window rendered
  over the game (box outlines, tracelines, radar, names) is visible to desktop capture and to any
  window scanner.
* `%TEMP%\~ah_<pid>.log` (plain-text log), `dist\apphost.ini` and the staged driver file remain on disk.
* Kernel-mode remapping of page-table entries is inherently risky; a bug in the primitive can bugcheck
  the machine (see `STATUS.md` for the crash history and fixes).

Operational advice (reduces exposure, does not eliminate it):

1. Use disposable accounts only. Assume any account used with the tool can be banned.
2. Start the tool after XIGNCODE startup, once you are in a match; exit it (hold END) before leaving
   the match or closing the game.
3. Use windowed or borderless mode, never exclusive fullscreen.
4. Do not stream, record or screen-share while the overlay is up.
5. Never run other cheat tools, injectors, debuggers, DMA software or memory scanners alongside it.
6. Keep cosmetics modest: tracelines, skeleton and radar make the cheat obvious to spectators/reports.
7. After testing, delete the staged driver file and `%TEMP%\~ah_*.log` if you want no leftovers.

## 4. Config (`apphost.ini`, next to the exe; created by the picker / on first run)

```ini
[general]
data_hz=20           # reader thread frequency (low rate keeps kernel page reads cheap)
render_fps=60        # overlay refresh rate
show_status=0        # on-screen status/hotkey panel (F11); off by default, keep off in real games

[esp]                # enemies only: teammates and dead players are never drawn
master=1
boxes=1
box_style=1          # 0=full box, 1=corner brackets, 2=filled + outline
box_thickness=1.5
names=1
health=1
distance=1
tracelines=0
head_marker=0
skeleton=1
max_distance=0       # metres, 0 = unlimited

[radar]
radar=0
radar_range=50       # metres
radar_size=150

[aimbot]
aim_enabled=1        # hold aim_key to pull the mouse toward a living enemy
aim_key=5            # 1=LMB 2=RMB 4=MMB 5/6=Mouse4/5, or any virtual-key code
aim_smooth=3         # 1 = fastest .. 20 = slowest
aim_target=0         # 0=head 1=chest
draw_fov=1           # draw the FOV circle around the screen centre
fov_size=75          # circle radius in client pixels
recoil_mode=0        # 0=off, 1=light (gentle mouse nudge while firing)
aim_lead_ms=70       # max snapshot age (ms) used to lead moving targets
aim_lead_scale=1     # 0=no lead, 1=full velocity lead (up to 2.5)
reload_key=82        # VK code of reload (R=82); 0=off
reload_pause_ms=1800 # pause downward recoil pull after pressing reload

[colors]             # RRGGBB
enemy=FF4040
name=FFFFFF
line=FFFFFF
head=FFFFFF
fov=F0B43C

[offsets]            # see section 6
...
```

Colours can also be given as `R,G,B`. Team values seen in the game: `1` = GR, `2` = BL. Old keys
(`team_filter`, `show_allies`, `borderless_fullscreen`, `recoil_control`, `recoil_strength`) are
ignored (recoil_control is mapped to Off/Light for compatibility) because ESP and aim are always
enemies-only and the game window is never modified. World units are inches (`head_height=72` =
6 ft); distances are converted with `0.0254 m` per unit and `eye_height=64` is the camera height
fallback above the feet.

## 5. How it works

```
Picker (WinForms, once)  ->  apphost.ini
Reader thread (data_hz)                         Render thread (render_fps)
  process-list check for crossfire.exe            wait for snapshot
  DriverHost.EnsureLoaded() -> \\.\RTCore64       find game window of that PID (largest visible client)
  KernelRw.Open() (ntoskrnl, PsInitialSystemProcess, hide from PEB)
  FindProcess -> EPROCESS {DTB, Peb, ImageFileName}
  EnumerateModules via PEB                          hide unless foreground & not minimised
  ResolveGlobals() -> shell global, drawprim        Renderer.Draw() into 32bpp PArgb bitmap
  BuildSnapshot() -> immutable Snapshot             copy bits to DIB, UpdateLayeredWindow
  game exits -> ReleaseKernel() (unload driver)
```

### 5.1 Kernel read primitive (`KernelRw.cs`)

Why: XIGNCODE3 strips the read right from usermode handles (see section 7), so game memory is read
from kernel mode via a signed driver exposing the well-known `RTCore64` device:

* `DriverHost` stops the hardened 2024 `RTCore64` service if running, loads the embedded old-signed
  image as service `winapphlp` from `winapphlp.sys`, and opens `\\.\RTCore64`.
* The driver gives physical-memory reads/writes by address (no arbitrary kernel virtual read). To read
  a game virtual address the tool resolves `ntoskrnl` and `PsInitialSystemProcess`, walks the
  `ActiveProcessLinks` list, finds the target `EPROCESS` (`ImageFileName`, `UniqueProcessId`, `DTB` at
  `+0x28`, `Peb` at `+0x2E0`), walks the process's 4-level page tables itself, and remaps the target
  physical page.
* **One-shot PTE slots / banks** (written after the BSOD #5 root cause):
  * `KernelRw` allocates a 2 MB committed "bank" with one touched anchor page (which materialises its
    page-table page) and 511 never-accessed demand-zero slot pages.
  * Each read finds the slot PTE, points it at the target PFN, reads the slot once, and immediately
    restores the demand-zero PTE. `VirtualProtect` is **never** called on a forged PTE (doing that
    made the Memory Manager account a foreign PFN and bugchecked with `0xA` in
    `nt!MiResolveTransitionFault`).
  * Used slot pages are never touched again; when a bank is full it is released with `VirtualFree`
    (which flushes the TLB) and a new bank is created. Reads never leave a forged mapping behind.
* `QueryRegion` reports non-resident pages (zero/demand-zero PTEs such as `0x0000200000000080`) as
  committed rather than free, so validation of untouched zero pages works; reads from non-resident
  pages fail cleanly, and `TranslateUncached` accepts transition PTEs (`IsResidentLeaf`: bit 0 set, or
  bit 11 set with bit 10 clear).
* Tested on this machine's Windows build 26200: `PsInitialSystemProcess 0xfc7af0`,
  `ActiveProcessHead 0xf06a30`, `MmPteBase 0xfc64d0`, `EPROCESS.DTB=0x28`, `UniqueProcessId=0x1D0`,
  `ActiveProcessLinks=0x1D8`, `ImageFileName=0x338`, `Peb=0x2E0`. `--ktest` validates the primitive
  on its own process and a child process, including multi-page reads, tail-of-page reads, unmapped
  addresses, page-table walks and PE header parsing.
* **Hard safety rules learned the hard way:** never call ThrottleStop's `MapPhys` IOCTL
  (`0x8000645C`) — it bugchecked twice with `0x4E PFN_LIST_CORRUPT`; never probe unknown IOCTL
  addresses (a bad address bugchecks instantly); never call `VirtualProtect` on forged PTEs; always
  close the device handle before stopping/unloading the driver; live-game tests only with disposable
  accounts and explicit confirmation.

### 5.2 Runtime global resolution

The on-disk `crossfire.exe` / `CShell_x64.dll` are Themida-packed (`.themida`/`.boot` sections, no
readable strings), so no static signature or static offset can be derived from the files. Both
globals are therefore resolved from the **live process image** at run time (using the kernel reader):

1. Find the registration string (`IClientShell.Default` in `CShell_x64.dll`, `ILTDrawPrim.Default` in
   `crossfire.exe`) in readable committed regions of the module.
2. Find `lea reg, [rip+disp32]` instructions (`48/4C 8D modrm disp32`, mod=00 rm=101) in executable
   regions whose target is that string.
3. In the bytes following each such LEA, find the next RIP-relative LEA (normally
   `lea rdx, [rip+global]`, followed by `call qword ptr [rax+20h]`) whose target lies inside the
   module and is not the string itself. That target is the address of the global pointer variable.
4. Score every candidate and validate it by reading through it:
   * shell candidate: `[global]` is a readable user pointer; `ingame` is 0/1; `Local_ID` is in
     `-1..63`; the entity slot table holds zeros or user pointers.
   * drawprim candidate: `[global]` is readable; view and projection matrices are finite with a
     plausible magnitude signature (translation terms present, projection has `m[3][3]==0` and
     `m[2][3]!=0`); viewport is inside sane bounds.
5. Candidates scoring ≥4 validation points are accepted; the log lists all candidates and scores
   (`candidate <module>+0xRVA reg=rdx score=.. validated(score=..)`).

`--scantest` and `--kscantest` exercise exactly this code path against a synthetic module in a helper
process, including decoy LEAs that must lose.

If a build ever changes the registration idiom, or you already know the global RVAs, set
`shell_global_rva` / `drawprim_global_rva` in `[offsets]`. A non-zero configured RVA is tried first
and must pass the same validator; if it fails, the scanner runs anyway.

### 5.3 World-to-screen

Replicates `XMVector3Project(pos, 0, 0, vp.W, vp.H, vp.MinZ, vp.MaxZ, proj, view, identity)` exactly
(row-vector D3D convention: `p' = p * view * proj`, divide by `w`, `x = (ndc.x+1)*W/2`,
`y = (1-ndc.y)*H/2`, `z = ndc.z*(maxZ-minZ)+minZ`), requiring `w > 0` and `ndc.z <= 1`.
The drawn overlay maps the render viewport onto the client area with a uniform scale, so letterboxed
render targets still line up.

Box geometry follows the public x64 reference projects: `h = |foot.y - head.y| * 1.15`,
`w = 0.6h`, `y = head.y - 0.15h`; thickness scales with distance
(`clamp(1.5 - metres/50, 0.6, 1.2)`); distance is `|Δpos| / 100` metres.

## 6. Offsets

Defaults are the generic x64 CrossFire layout published in 2025 community projects
(`TheRyoSaeba/CrossfireManager`, `kaiquedupix-max/BrasaCheats-CrossFire` "generic" profile). They are
**not** proven against this 2026 NA build (version 1507) — see section 7. Every value can be
overridden in `[offsets]`:

| Key | Default | Meaning |
|---|---|---|
| `shell_global_rva` | 0 (auto) | RVA in `CShell_x64.dll` of the pointer variable holding `LTClientShell*` |
| `drawprim_global_rva` | 0 (auto) | RVA in `crossfire.exe` of the pointer variable holding `LT_DRAWPRIM*` |
| `entity_slots` | 0x10 | `LTClientShell`: `pPlayer* [24]` |
| `clnt_base`, `shell_health`, `clnt_yaw` | 0x460, 0x2DC, 0x1EA4 | parsed and kept for reference / future use; not needed for ESP |
| `local_id` | 0x4DC | `LTClientShell`: local player `ClientID` (int32) |
| `in_game` | 0x4F4 | `LTClientShell`: in-match flag (int32) |
| `max_players` | 24 | slot count |
| `player_object` | 0x8 | `pPlayer`: `obj*` |
| `player_clientid` | 0x10 | `pPlayer`: `int8` |
| `player_team` | 0x11 | `pPlayer`: `int8` (1=GR, 2=BL) |
| `player_name` | 0x12 | `pPlayer`: 14-byte name |
| `player_charfx` | 0x20 | `pPlayer`: `pCharacterFx*` |
| `player_health` | 0x4C | `pPlayer`: `int32` health |
| `obj_foot` | 0x8 | `obj`: `D3DXVECTOR3` foot/position |
| `obj_head` | 0x14 | `obj`: `D3DXVECTOR3` head (fallback when no bone matrix is readable) |
| `obj_abs` | 0x1BC | `obj`: `D3DXVECTOR3` absolute position (distance/radar) |
| `obj_bones` | 0x2978 | `obj`: **pointer** to the bone matrix array (`D3DXMATRIX[100]`, 0x40 bytes each) |
| `bone_stride` | 0x40 | bone matrix size |
| `charfx_dead` | 0x760 | `pCharacterFx`: `int8` dead flag (`use_dead_flag=0` ignores it) |
| `dp_view` | 0x2C70 | `ILTDrawPrim`: view `D3DXMATRIX` |
| `dp_proj` | 0x2CB0 | `ILTDrawPrim`: projection `D3DXMATRIX` |
| `dp_viewport` | 0x2CF0 | `ILTDrawPrim`: `D3DVIEWPORT9` (`DWORD X,Y,W,H; float MinZ,MaxZ`) |

Derived constants in code: head bone index 6 (position = matrix elements `_14,_24,_34`, i.e. byte
offsets 12/28/44 of the 0x40-byte matrix); skeleton bones
`6,5,4,3,1,21,22,23,25,26,27,14,15,16,17,7,8,9,10` (upper body, both arms, both legs) and the pairs
drawn between them (see `Renderer.BoneA/BoneB`).

The Brasa "BR profile" constants were deliberately **not** used: that profile is gated on different
module sizes (`0x041D5000` / `0x0A753000`) and this NA install has `SizeOfImage` `0x4365000`
(`crossfire.exe`) / `0xad24000` (`CShell_x64.dll`).

## 7. What has been verified — and what has not

Verified on this machine (2026-12-27):

* `build.cmd` compiles cleanly with the in-box `csc.exe` (C# 5, x64, manifest embedded, driver resource
  embedded, WinForms picker included).
* `--selftest`: PASS — W2S (centre / +X / +Y / behind camera / beyond far plane), config
  generation + round-trip, default offsets, demo snapshot projection.
* `--scantest` (usermode, synthetic helper process): SCAN TEST PASSED.
* `--ktest` (kernel backend on its own process + throwaway child): KTEST PASSED — `KernelRw.Open`
  (ntoskrnl base, PTE base, max PFN), `EPROCESS.Peb` matches `NtQueryInformationProcess`, self
  `ProcessMemory.Open` with DTB/EPROCESS, PEB module list (self + kernel32 + ntdll), multi-page read,
  tail-of-page read at `va+0x2FF0`, `TryReadU64`, `QueryRegion`, buffer intact after kernel reads,
  unmapped read fails cleanly and the next read works, `ReadPeInfo`, child `cmd.exe` reads equal
  usermode RPM.
* `--kscantest` (kernel backend + synthetic helper process): SCAN TEST PASSED — shell scan
  (`rva=0x8000`), drawprim scan (`rva=0x8800`), config-RVA fast path validation (`shell=8 drawprim=9`).
* Driver lifecycle: `DriverHost` loads the embedded image as `winapphlp`, stops the MSI `RTCore64`
  service first and restarts it on exit; after tests the `winapphlp` service is gone, the staged file
  was not deleted by design, and no new bugcheck dump appeared. The last minidump is BSOD #5
  (`122726-13234-01.dmp`, 20:30:19), which was fixed by the bank rewrite.
* Picker smoke test: dark themed "AppHost" picker with Visuals / Aimbot / Colors tabs, toggle
  switches, sliders, colour swatches, key-capture dialog and Done/Exit. Automated click test: toggled
  Enable aimbot, cycled Target to Chest, captured key `F` (aim_key=70), Done saved `dist\apphost.ini`
  with all new fields; while the picker is open and after Done with no game running, `winapphlp` is
  **not** loaded and `RTCore64` stays running; holding END exits cleanly (code 0) with the log ending
  in `stopped` and no service left behind. UI screenshots of all three tabs were checked.
* `--demo`: overlay renders names, corner boxes, health bars, distances, head markers, tracelines, the
  gold 150 px FOV circle at screen centre and the status panel correctly on the real 1920×1080 desktop
  (visually checked by screenshot).
* Self-test now also covers `[aimbot]` config round-trip and key-name parsing/formatting.
* **Not yet tested live:** the aimbot's actual mouse movement (`SendInput`) inside the game, the
  sensitivity/smoothing feel, and recoil control. These only run when `crossfire.exe` is in the
  foreground and in-game, so they need the first live test below. The FOV circle and attachment are
  the same code paths already tested offline.

**Live game status (2026-12-27): NOT YET TESTED with the kernel backend.** What is known from the
previous day's usermode attempt (2026-12-26, game in lobby, elevated High-IL process):

```
OpenProcess(0x410) ok; RPM(PEB,16)=False bytes=0 err=5      (also 0x10, 0x400, 0x1000, 0x1F0FFF)
Toolhelp snapshot err=5 (Access is denied) -> 0 modules
NtQueryInformationProcess ok peb=0x3C2000, read PEB[0..0x40] ok=False lastErr=5
VirtualQueryEx regions=14262 readable=7566 exec+readable=347 image bases=163
RPM sample: regions=400 ok=0 fail=400 (all error 5, even prot=0x2 PAGE_READONLY data pages)
```

`OpenProcess` and `VirtualQueryEx` work, but every usermode `ReadProcessMemory` fails with
`ERROR_ACCESS_DENIED (5)` and Toolhelp is denied; the PEB page cannot be read. That is why the kernel
backend exists. With the usermode build running next to the live game, the client also disconnected
with `Disallowed program`. **Do not use usermode `--diag` or a usermode attach against the live game.**

Still unverified and to be checked in the first live test with a disposable account:

* Whether the kernel backend attaches to the live game and reads `crossfire.exe`/`CShell_x64.dll`
  despite XIGNCODE3 (expected: yes; device creation / loaded driver may still be noticed).
* Whether XIGNCODE3 / Z8Games reacts to the loaded driver, the neutral process/window, or the staged
  driver file (kick/ban/disconnect). Use a disposable account and expect a possible ban.
* Whether the 2026 NA build still uses the generic `LTClientShell` / `pPlayer` / `obj` / `ILTDrawPrim`
  layouts listed above. The global *pointers* are found dynamically, but field offsets inside the
  structures are fixed defaults. If `~ah_<pid>.log` shows both globals validated but the status never
  reaches in-game with entities, the structure offsets have drifted and `[offsets]` must be updated
  from a fresh read of this build.
* Actual ESP alignment/rendering over the live game window, and hotkey behaviour in-game.
* Aimbot target selection and mouse movement with the real player list (start with `aim_enabled=0`
  until the ESP and FOV circle are verified, then enable it with a safe aim key and tune Smooth), and
  whether `SendInput` relative moves are accepted at the current in-game mouse sensitivity.
* Recoil control feel/strength against real weapon recoil.

## 8. Troubleshooting

| Symptom | Check |
|---|---|
| `StartService error 225` / driver does not load | AV blocked loading a driver written by the same process. Run `run.cmd` once (it copies `driver\drv.sys` to `C:\Windows\System32\drivers\winapphlp.sys` from a separate shell) or copy the file there elevated yourself, then start `AppHost.exe`. |
| "kernel driver not available" / device open fails | Check `%TEMP%\~ah_<pid>.log`; ensure `winapphlp.sys` is staged and the tool is elevated. `DriverHost` stops MSI's `RTCore64` first; close MSI Afterburner / RTSS from the tray if it is still running — the reader retries automatically every second and attaches as soon as they are closed. Restore with `sc start RTCore64` if needed. |
| Game crashed / "CROSS FIRE ERROR" right after clicking Done | Make sure MSI Afterburner and RTSS were closed by you **before** Done. Earlier builds killed them from outside while RTSS was hooked into the game, which caused a `C0000005` crash in `crossfire.exe` (fixed: the tool no longer terminates processes; the picker refuses to continue until they are closed). Check the latest `Report\x64\*.DMP` timestamp and the log; no BSOD is involved. |
| Picker never appears / tool exits immediately | Check for an already-running `AppHost.exe` (single-instance mutex) and `%TEMP%\~ah_fatal.log`. Approve the UAC prompt. |
| Log shows `Opened crossfire.exe pid=…` but no modules | The kernel backend should not hit XIGNCODE's usermode denial; if it does, run `--ktest` first to confirm the primitive on this machine/boot, then re-check the live log. |
| "CShell_x64.dll not in module list" | Game still starting/loading; module list is retried every 1.5 s. |
| "global scan failed" | Open the log: it lists string hits, LEA xrefs and candidates with scores. If the idiom is intact but validation fails, structure offsets probably changed — supply RVAs or fix `[offsets]`. |
| Globals resolved, but "in menu" forever in a match | `in_game` / `local_id` offsets drifted, or local player slot lookup failed (check `players` count in the log/status). |
| Boxes offset or missing while some appear | `entity_slots`, `player_*`, `obj_*`, or bone pointer offsets drifted; try `use_dead_flag=0`. |
| Skeleton/box still visible after a player dies | The engine now combines HP with the 1-byte `CharacFX` dead flag (`charfx_dead=0x760`, `use_dead_flag=1`) every tick; check the log for `alive slot=N ... dead hp=... deadFlag=1` lines. If no `dead` line appears when an enemy dies, `charfx_dead` is wrong for this build (try `use_dead_flag=0` to confirm HP-only). |
| Server disconnect `[Reason : Disallowed program]` | XIGNCODE3/server-side program check. The render/aim changes only read game memory and do not write; the likely triggers are the kernel read driver (`RTCore64` / `winapphlp`) or another blacklisted process on the machine (debuggers, Cheat Engine/System Informer, etc.). The tool now removes its service/file on every normal exit; if a previous run was interrupted run `cleanup.cmd` (or reboot) so nothing stays loaded while you play without the tool. Kicks/bans remain possible on this approach — use disposable accounts. |
| Overlay invisible | Use windowed/borderless mode; make sure the game window is the foreground window; check `Game window: hwnd=…` in the log. |
| Aimbot does not move the mouse | Check `aim_enabled=1`, the aim key is actually held, the game window is foreground and in a match, and the target is inside the FOV circle. If the game ignores `SendInput` or sensitivity is extreme, raise/lower `aim_smooth` or test in borderless mode. If it overshoots moving targets, lower `aim_lead_scale` (0 disables lead). |
| Recoil pull stopped unexpectedly | `reload_key` (default R) pauses the downward pull for `reload_pause_ms` after a reload press; set `reload_pause_ms=0` or `reload_key=0` to disable that pause. |
| FOV circle missing | Enable `draw_fov=1` in the Aimbot tab; it is drawn only while in a match (or in `--demo`). |
| `UpdateLayeredWindow failed` in log | Overlay surface creation issue; restart the tool. |
| Machine bugchecked while using an old build | The current `KernelRw` bank design fixes BSODs #4/#5 (`0x50` slot-PTE and `0xA` VirtualProtect-on-forged-PTE). Do not resurrect the old code; never call `VirtualProtect` on forged PTEs. |

Runtime artefacts: `dist\AppHost.exe`, `dist\apphost.ini`, test logs `dist\ktest.log`,
`dist\kscantest.log`, `dist\selftest.log`, `dist\scantest.log`, live log `%TEMP%\~ah_<pid>.log`,
fatal fallback `%TEMP%\~ah_fatal.log`, staged driver `%SystemRoot%\System32\drivers\winapphlp.sys`
(see `STATUS.md` for the development and crash history).
