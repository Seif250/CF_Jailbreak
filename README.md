# CFESP — external ESP overlay for CrossFire NA (x64)

A read-only external ESP for the 64-bit Z8Games CrossFire client (`crossfire.exe` + `CShell_x64.dll`).
It attaches with `OpenProcess`/`ReadProcessMemory` (no injection, no memory writes), reads the game's
player list and view/projection matrices, and paints a click-through, never-focused, topmost overlay
window on top of the game's client area.

Features: 2D boxes (full / corner / filled), health bars, names, distances, tracelines, head markers,
skeleton (19 bones), team colours and team filter, max-distance filter, optional radar, hotkeys and
an INI config that is generated on first run.

> **Use at your own risk.** CrossFire runs XignCode3 and Z8Games publishes anti-cheat actions against
> ESP/overlay/memory-reading tools. Using this on a live account can get that account banned.
> This project is for learning / private testing. It contains no bypasses, no kernel driver and no
> code to disable or evade XignCode — it is a plain usermode reader + overlay.

---

## 1. Build

No Visual Studio or SDK is needed. The build uses the C# 5 compiler that ships with .NET Framework 4.x:

```bat
build.cmd
```

Output: `dist\CFESP.exe` (x64, winexe, manifest `app.manifest` = asInvoker + PerMonitorV2 DPI aware).

## 2. Run

| Command | What it does |
|---|---|
| `run.cmd` | Attach mode, self-elevates via UAC. Waits for `crossfire.exe`, resolves globals, draws the ESP when you are in a match and the game is the foreground window. |
| `dist\CFESP.exe` (as administrator) | Same as `run.cmd` without the elevation wrapper. |
| `dist\CFESP.exe --demo` | Shows the overlay with synthetic animated players. No game, no memory reads. Good for checking rendering/hotkeys and for configuring colours. |
| `dist\CFESP.exe --selftest` | Writes `dist\selftest.log`: projection math tests, config round-trip, default offsets, demo snapshot sanity. |
| `dist\CFESP.exe --scantest` | Writes `dist\scantest.log`: end-to-end test of the runtime global scanner against a synthetic module in a child process. |
| `dist\CFESP.exe --diag` | Live attach diagnostic, writes `dist\diag.log` (elevated; read-only). Shows what the protection allows: OpenProcess variants, Toolhelp/PEB module lists, RPM statistics per region, image bases seen via `VirtualQueryEx`. |
| `--config <path>` | Use a different INI file. `--console` opens a console for live `CFESP.log` output. |

**Elevation matters.** `patcher_cf.exe` requests `requireAdministrator`, so the game it launches runs at
High integrity. A medium-integrity CFESP then gets *Access denied* from `OpenProcess`. Use `run.cmd`
(or right-click → Run as administrator). The log/status line says so when error 5 occurs.

**Display mode.** The overlay uses `UpdateLayeredWindow`, which composites through the desktop window
manager. Use the game in windowed or borderless mode (DWM); in exclusive fullscreen the overlay may be
covered by the swap chain. The overlay is only shown while a window of the game process is in the
foreground, and it is click-through (`WS_EX_TRANSPARENT | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW`).

**Exit.** Hold **END** for about one second (F12 saves the INI first if you want to keep your toggles).

## 3. Hotkeys

| Key | Toggle | Key | Toggle |
|---|---|---|---|
| F1 | master switch | F7 | head marker (filled circle) |
| F2 | boxes | F8 | skeleton (bones) |
| F3 | names | F9 | team filter (hide teammates) |
| F4 | health bars | F10 | radar |
| F5 | distance | F11 | on-screen status text |
| F6 | tracelines | F12 | save `CFESP.ini` |

Hotkeys are polled with `GetAsyncKeyState`; no keyboard hooks are installed.

## 3.1 Detection-risk reduction (what the tool does and what you should do)

Nothing here makes the tool undetectable: XignCode3 can enumerate processes, windows, open handles and
overlays, and Z8Games bans accounts for ESP use. The honest baseline is "use a spare account". Within
that, the tool is built to leave the smallest footprint a usermode external can:

* No injection, no DLL loading, no memory writes, no hooks, no driver, no network traffic.
* Overlay window: neutral class name `OverlayHostWindow`, empty title, `WS_EX_TOOLWINDOW`
  (hidden from Alt-Tab), `WS_EX_NOACTIVATE` (never steals focus), `WS_EX_TRANSPARENT` (click-through),
  only visible while the game is the foreground window.
* No status/branding panel by default (`show_status=0`); the panel contains diagnostics and the hotkey
  list, so only enable it (F11) for testing, never in a real match.
* Log and config are plain files in `dist\`; no autostart, no registry entries, no services.

Operational advice (reduces exposure, does not eliminate it):

1. Launch the game and log in **without** the overlay running; let the launcher / XignCode startup
   checks finish. Start CFESP only once you are fully loaded into a match.
2. Use windowed or borderless mode, never exclusive fullscreen.
3. Exit CFESP (hold END) before leaving the match / closing the game.
4. Do not stream, record or screen-share while the overlay is up: it is a topmost desktop window and
   will appear in any desktop capture (and the status panel or tracelines make it obvious).
5. Do not run other cheat tools, injectors, debuggers or DMA software alongside it, and do not attach
   debuggers/CE to `crossfire.exe`.
6. If you want to avoid the process name on disk, copy `dist\CFESP.exe` to a neutral name (the tool
   works from any exe name; it looks for `crossfire.exe`). This is cosmetic, not a bypass.
7. Tracelines, skeleton and the radar are cosmetic toggles; over-use makes the cheat obvious to
   spectators/spectator-reports, which is how many bans are triggered.

## 4. Config (`CFESP.ini`, next to the exe)

```ini
[general]
data_hz=120          # reader thread frequency
render_fps=60        # overlay refresh rate
show_status=0        # on-screen status/hotkey panel (F11); off by default, keep off in real games

[esp]
master=1
boxes=1
box_style=1          # 0=full box, 1=corner brackets, 2=filled + outline
box_thickness=1.5
names=1
health=1
distance=1
tracelines=0
head_marker=1
skeleton=0
team_filter=0        # 1 = hide teammates
max_distance=0       # metres, 0 = unlimited
show_allies=1

[radar]
radar=0
radar_range=50
radar_size=150

[colors]             # RRGGBB
enemy=FF4040
ally=50DC78
name=FFFFFF
line=FFFFFF
head=FFFFFF

[offsets]            # see section 6
...
```

Colours can also be given as `R,G,B`. Teammates are coloured with `ally`, enemies with `enemy`.
Team values seen in the game: `1` = GR, `2` = BL.

## 5. How it works

```
Reader thread (data_hz)                         Render thread (render_fps)
  FindProcessId("crossfire.exe")                  wait for snapshot
  OpenProcess(VM_READ|QUERY)                      find game window of that PID (largest visible client)
  EnumerateModules (Toolhelp, PEB fallback)       hide unless it is foreground & not minimised
  ResolveGlobals()  -> shell global, drawprim     Renderer.Draw() into 32bpp PArgb bitmap
  BuildSnapshot()   -> immutable Snapshot         copy bits to DIB, UpdateLayeredWindow
```

### 5.1 Runtime global resolution

The on-disk `crossfire.exe` / `CShell_x64.dll` are Themida-packed (`.themida`/`.boot` sections, no
readable strings), so no static signature or static offset can be derived from the files. Both
globals are therefore resolved from the **live process image** at run time:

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
   (`CFESP.log`: `candidate <module>+0xRVA reg=rdx score=.. validated(score=..)`).

`--scantest` exercises exactly this code path (string scan → LEA xref scan → adjacent LEA → scoring →
validation) against a synthetic module in a helper process, including decoy LEAs that must lose.

If a build ever changes the registration idiom, or you already know the global RVAs, set
`shell_global_rva` / `drawprim_global_rva` in `[offsets]`. A non-zero configured RVA is tried first
and must pass the same validator; if it fails, the scanner runs anyway.

### 5.2 World-to-screen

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

Verified on this machine (2026-12-26):

* `build.cmd` compiles cleanly with the in-box `csc.exe` (C# 5, x64, manifest embedded).
* `--selftest`: 10/10 PASS — W2S (centre / +X / +Y / behind camera / beyond far plane), config
  generation + round-trip with comments, default offsets, demo snapshot projection.
* `--scantest`: PASS — the real scanner + validators resolve both globals in a synthetic module in
  another process (with decoy LEAs present), and the config-RVA fast path validates.
* `--demo`: overlay renders names, corner boxes, health bars, distances, head markers, tracelines and
  the status panel correctly on a real 1920×1080 desktop (visually checked via screenshot).

**Confirmed NOT possible on the live client (2026-12-26, game in lobby, elevated High-IL process):**

`--diag` against the running `crossfire.exe` (pid 16992, CrossFire NA x64) shows XignCode3 blocks
every usermode read path, so this tool cannot attach to the live game:

```
OpenProcess(0x410) ok; RPM(PEB,16)=False bytes=0 err=5      (also 0x10, 0x400, 0x1000, 0x1F0FFF)
control OpenProcess(self)+RPM=True first2=MZ                 (RPM itself works on normal processes)
Toolhelp snapshot err=5 (Access is denied) -> 0 modules
NtQueryInformationProcess ok peb=0x3C2000, read PEB[0..0x40] ok=False lastErr=5
VirtualQueryEx regions=14262 readable=7566 exec+readable=347 image bases=163
RPM sample: regions=400 ok=0 fail=400 (all error 5, even prot=0x2 PAGE_READONLY data pages)
```

Interpretation: `OpenProcess` succeeds (any access mask) and `VirtualQueryEx` / `NtQueryInformationProcess`
work, but the returned handle has no effective read right — every `ReadProcessMemory` fails with
`ERROR_ACCESS_DENIED (5)`, module enumeration via Toolhelp is denied, and the PEB page cannot be read.
Image bases (`0x140000000` crossfire.exe, `0x180000000` CShell_x64.dll, …) are visible only as
`VirtualQueryEx` metadata. No change to this usermode reader can bypass that; reading the process needs
a kernel-mode component or external hardware (DMA), neither of which is part of this project. The CFESP
log stops after `Opened crossfire.exe pid=…` because module enumeration returns nothing.

**Detection is active too.** With CFESP running next to the live game, the game client disconnected the
session with `CrossFire Notification — Disconnected from server. [Reason : Disallowed program]`.
So on this build XignCode3 both denies handle-based reads and flags the process that opens the game.
The overlay/hotkeys worked, but no game data was ever read and the session was kicked. Running it again
on the same account risks a ban; the tool is kept only as a documented usermode reference and for
`--demo`.

**Still unverified** (blocked by the above):

* Whether the 2026 NA build still uses the generic `LTClientShell` / `pPlayer` / `obj` / `ILTDrawPrim`
  layouts listed above. The global *pointers* are found dynamically, but the field offsets inside the
  structures are fixed defaults. If `CFESP.log` shows both globals validated but the status never
  reaches "in game" with entities, the structure offsets have drifted and `[offsets]` must be updated
  from a fresh dump of this build (e.g. compare `local_id`, `in_game`, entity table and matrix offsets
  against memory).
* XignCode3 / Z8Games anti-cheat reactions to this process and its overlay (see warning at the top).

## 8. Troubleshooting

| Symptom | Check |
|---|---|
| log stops right after `Opened crossfire.exe pid=…`, nothing ever appears | Run `CFESP.exe --diag` (elevated) and read `dist\diag.log`. On this build this means XignCode3 denies `CreateToolhelp32Snapshot` (err 5) and every `ReadProcessMemory` (err 5) — the usermode design cannot attach, see section 7. |
| status stuck at "cannot open pid … Access denied" | Run elevated (`run.cmd`). |
| "CShell_x64.dll not in module list" | Game still starting / loading; module list is retried every 1.5 s. |
| "global scan failed" | Open `CFESP.log`: it lists string hits, LEA xrefs and candidates with scores. If the idiom is intact but validation fails, the structure offsets probably changed — supply RVAs or fix `[offsets]`. |
| Globals resolved, but "in menu" forever in a match | `in_game` / `local_id` offsets drifted, or local player slot lookup failed (check `players` count in the log/status). |
| Boxes offset or missing while some appear | `entity_slots`, `player_*`, `obj_*`, or bone pointer offsets drifted; try `use_dead_flag=0`. |
| Overlay invisible | Use windowed/borderless mode; make sure the game window is the foreground window; check `Game window: hwnd=…` in `CFESP.log`. |
| `UpdateLayeredWindow failed` in log | Overlay surface creation issue; restart the tool. |

Files: `src\*.cs`, `app.manifest`, `build.cmd`, `run.cmd`, `README.md`. Runtime artefacts in `dist\`:
`CFESP.exe`, `CFESP.ini`, `CFESP.log` (overwritten each start), `selftest.log`, `scantest.log`.
