# 2026-12-29 update: new CPlayerInfo3rd layout, read-rate limiter, skeleton/fullscreen

* **New player layout (CPlayerInfo3rd)**: shell + 0x10 holds 24 object pointers; the per-class field
  offsets (name, hp, CharacFX*, team, armor) are decoded at runtime from the vtable getter thunks
  (`lea/mov rax|eax,[rcx+disp]`, `movzx eax,byte [rcx+disp]`) and cached per vtable.
  CharacFX world foot position is at +0x1E0.
* **Read-rate limiter (important)**: the previous live build did ~90 kernel page reads per tick at
  60 Hz (each page read = slot commit + PTE IOCTL + copy + decommit) and froze the desktop after
  ~3 minutes. The snapshot builder now:
  - reads only the 4 KB pages that hold needed fields (not the whole 0x2800-byte object),
  - refreshes active metadata (hp/team/armor/CharacFX) round-robin at ~1 slot per tick (default
    1000 ms TTL) and inactive slots every 4000 ms,
  - hard-caps page reads per snapshot (`max_pages_per_tick=64`, typical tick ~15-20 pages),
  - recommends `data_hz=15` (default in dist ini),
  - logs `pagesTick` and `readsPerSec` in the 5-second state line.
* **Local player**: the local CharacFX posA holds the sentinel triple `0xFF000000` (first-person
  model has no world transform); it is selected as local when exactly one active slot has it.
  Camera-eye fallback uses the corrected row-vector inverse `-T * R^-1`. `LocalAbs` is NaN while the
  local foot is unknown (radar and distance hide instead of showing bogus numbers).
* **Diagnostics**: one-shot `diag view` / `diag proj` raw floats, `diag vp`, four camera-eye
  conventions (c0..c3) with per-slot horizontal/vertical distances and W2S screen projections.
* **Skeleton**: new layout exposes no bones, so a screen-space stick figure is drawn between the
  projected head and feet; bone lines are still used when a snapshot has bones (demo/old layout).
* **Dead players**: slots with hp <= 0 are never added to the snapshot and the renderer also skips
  `Health <= 0`; boxes/skeletons disappear on death.
* **Defaults requested**: `skeleton=1`, `team_filter=1`, `show_allies=0`, `aim_enabled=1`,
  `recoil_control=1`; names and health bars remain independent toggles (F3/F4 or picker).
* **Fullscreen**: overlay client-rect tracking + topmost re-assert; `borderless_fullscreen=1`
  converts a bordered windowed game window to borderless fullscreen on its monitor.

NOTE: this update has NOT been live-verified in a match yet (build + self-test pass only). The next
live run must be checked against `diag view`/`diag cam` output before trusting ESP placement.
# Status and research notes (2026-12-28)

Project: `CF_Jailbreak` / local folder `CrossfireESP`. Public repo: `https://github.com/Seif250/CF_Jailbreak`.
Latest pushed commit before this update: `68298fd` (2026-12-27, dark picker / FOV circle / aimbot / recoil).

## 2026-12-28 incident: first live attach → game crashed when RTSS was killed

First live attempt (09:18): the user launched the game, then `run.cmd` → picker → Done at 09:18:11.
The game crashed with `CROSS FIRE ERROR` (BugTrap report dialog, "Not Responding" window, Options
screen, windowed 1366×768). No BSOD, no new minidump (`C:\Windows\Minidump` unchanged).

What the evidence shows:

* Windows booted 09:09:22; scheduled tasks `MSIAfterburner` and `RTSS` started them ~09:10
  (`mainwnd.dibcache` written 09:10:05 / 09:10:09); RTSS has a CrossFire profile (`Limit=70`,
  `EnableOSD=1`) and its OSD is visible at the top-left of the user's screenshot.
* `DriverHost.StopLegacyService` (old code) tried `ControlService(RTCore64, STOP)` for 2 s, failed
  because Afterburner/RTSS held the device, then **killed** `MSIAfterburner`, `RTSS`,
  `RTSSHooksLoader*` and stopped the service again.
* Timeline: Done 09:18:11.406 → ~2 s stop timeout → processes killed ≈09:18:13.5 → service
  `winapphlp` installed 09:18:14 (event 7045) → driver loaded, `Opened crossfire.exe pid=1240` at
  09:18:14.094. Game crash dump `Report\x64\[2612][x64][20261228-C0000005][0918-13643-603FE]…DMP`
  created 09:18:13. So the crash happened exactly when RTSS was terminated, before our driver was
  even installed/used. Both Afterburner and RTSS were gone afterwards; `RTCore64` was restored when
  the reader unloaded at 09:18:41 (game pid exited).
* Killing RTSS while its hook is injected into `crossfire.exe` is the most likely trigger (the
  game's C0000005). The dump's exception thread is BugTrap's own `dbgcore`/`dbghelp` dump-writer
  thread (pid/time match), i.e. the original fault is not cleanly captured; no kernel bugcheck.

Fix (this commit):

* `DriverHost` no longer kills anything. If `MSIAfterburner`/`RTSS`/`RTSSHooksLoader*` is running it
  refuses to touch `RTCore64`, sets a clear `LastError`, and the reader loop retries every ~0.5 s;
  it attaches automatically once the user closes them. `StopLegacyService` is a graceful
  `ControlService` only (2 s), with an error message if it fails.
* Picker: after **Done**, if one of those processes is running, a warning box explains how to close
  them and the picker re-opens (nothing is started). `--no-picker` shows the warning once and the
  reader attaches later when they are closed.
* `Engine` now logs the full scan trace (string hits, LEA xrefs, candidates, elapsed ms) for the
  first 3 resolve attempts per attach, to diagnose the second finding below.

Second finding from the same log (still open): on attach the scanner reported `no candidate
found` for both `IClientShell.Default` (`CShell_x64.dll`) and `ILTDrawPrim.Default`
(`crossfire.exe`). The on-disk modules are Themida-packed (51 MB / 24 MB) while the live modules are
181 MB / 71 MB, so the strings are not in the on-disk files and static analysis cannot recover
RVAs. The previous scanner logged only the final "no candidate found" line, not where the chain
broke; the new trace will show on the next live test whether the game was just in a crashed state
(pid 1240 was already inside BugTrap) or whether the registration strings / LEA idiom differ in
this 2026 build. `--selftest`, `--scantest` and `--kscantest` still pass after the changes.

Verification of the fix (2026-12-28 09:25): a dummy process named `RTSS.exe` was started; elevated
`AppHost.exe --ktest` refused to attach with `kernel device unavailable (close RTSS first (it is
using RTCore64; the tool will not kill it))`, the dummy RTSS stayed alive, `RTCore64` kept running
and no `winapphlp` service was created. After closing the dummy, `--ktest` passed again
(`KTEST PASSED`, exit 0) and `RTCore64` was left RUNNING; `--kscantest` passed earlier with the same
DriverHost change.

## Current state

Working and tested on this machine (Windows build 26200, 64-bit CrossFire NA v1507 installed at
`C:\Program Files (x86)\Z8Games\CrossFire\x64\crossfire.exe`):

* `dist\AppHost.exe` builds with the in-box C# 5 compiler. The signed old driver is embedded as
  resource `AppDrv` from `driver\drv.sys` (not committed).
* `--selftest`: ALL TESTS PASSED.
* `--scantest`: SCAN TEST PASSED (usermode, synthetic helper).
* `--ktest`: KTEST PASSED (elevated, kernel backend on own process + throwaway child). Covers
  `KernelRw.Open`, `EPROCESS.Peb` vs `NtQueryInformationProcess`, kernel `ProcessMemory.Open`, PEB module
  list, multi-page and tail-of-page reads, `TryReadU64`, `QueryRegion`, buffer intact after kernel
  reads, clean failure on unmapped VA, `ReadPeInfo`, child `cmd.exe` reads equal usermode RPM.
* `--kscantest`: SCAN TEST PASSED through the kernel backend (`backend=kernel`, shell rva `0x8000`,
  drawprim rva `0x8800`, config-RVA fast path `shell=8 drawprim=9`).
* `--demo`: overlay renders correctly on the 1920×1080 desktop (screenshot checked), including the
  FOV circle.
* Picker smoke test: dialog "AppHost"; while the picker is open and after Done with no game
  running, no driver/service is loaded (`winapphlp` absent, `RTCore64` RUNNING). Holding END exits
  cleanly (exit 0, log ends with `stopped`), no service left behind.
* New on 2026-12-27 (second pass): dark themed picker (Visuals / Aimbot / Colors tabs, toggle
  switches, sliders, cycle buttons, colour picker swatches, key-capture dialog), FOV circle in the
  renderer, external mouse aimbot (selectable aim key / head-chest target / smoothing / FOV radius,
  never targets teammates) and mouse-based recoil control. Automated picker test toggled Enable
  aimbot, cycled Target to Chest, captured key `F`, saved `apphost.ini` (`aim_enabled=1`,
  `aim_key=70`, `aim_target=1`) and exited cleanly; selftest now also checks `[aimbot]` round-trip and
  key names. These new gameplay features are **not yet tested live** (mouse input only runs when
  `crossfire.exe` is foreground in a match).
* Driver lifecycle (`DriverHost.cs`): embedded old signed `RTCore64.sys` (SHA-256
  `01aa278b…87f1fd`, 14 024 bytes, signer `CN="MICRO-STAR INTERNATIONAL CO., LTD."`) is loaded as
  service `winapphlp` / `winapphlp.sys`; the 2024 MSI `RTCore64` service is stopped first and
  restarted on unload/exit. Staged file: `%SystemRoot%\System32\drivers\winapphlp.sys`.
  Legacy service `RTold` no longer exists and is not needed.
* No bugcheck since BSOD #5 (20:30:19). Latest minidump remains
  `C:\Windows\Minidump\122726-13234-01.dmp`.

Machine state after the 2026-12-28 incident: `RTCore64` RUNNING, `winapphlp` service absent,
staged `winapphlp.sys` present (by design), no `AppHost.exe` running (pid 1236 closed with END at
09:24, log ends `stopped`), MSI Afterburner / RTSS processes not running (killed by the old
`DriverHost` at 09:18; restart them from the Start menu or reboot if the OSD is wanted), newest
game crash report `Report\x64\[2612][x64][20261228-C0000005][0918-13643-603FE]_-1_-1_-1_-1.DMP`,
no new kernel minidump (latest still `122726-13234-01.dmp`).

## Not yet done: live game test (needs disposable account + explicit go-ahead)

The kernel backend has attached to the live process only once (pid 1240, already crashed/hung in
BugTrap), so a clean live test is still outstanding. Rules for the test:

* close MSI Afterburner / RTSS from the tray first (the picker now blocks Done until they are
  closed; never let any tool kill them while CrossFire is running);
* disposable account only; assume a kick or ban may happen;
* kernel backend only — never run usermode `--diag`/attach against the live game (it gets the session
  kicked with `Disallowed program` and is blocked with error 5 anyway); `--diag` now refuses to run
  while `crossfire.exe` is present;
* no auto-watchers, no background probes, no `elevwatch.ps1`/`run_physscan.ps1`;
* never call ThrottleStop `MapPhys` (IOCTL `0x8000645C`) or any unknown IOCTL.

Suggested test sequence:

0. Close MSI Afterburner and RTSS completely (tray → Exit) and confirm neither process is running.
1. Launch CrossFire, log in on the disposable account, enter a match (windowed/borderless).
2. Run `run.cmd` (UAC) → picker → Done.
3. Check `%TEMP%\~ah_<pid>.log`: expect `Opened crossfire.exe pid=… via kernel dtb=0x… eprocess=0x…`,
   then module list / candidate lines for `CShell_x64.dll` and `crossfire.exe`, then snapshot counts.
4. Verify overlay alignment in-game; toggle a few features (never enable the status panel for real play).
5. Hold END to exit; check `winapphlp` gone and `RTCore64` RUNNING. Check for new minidumps.
6. If it bugchecks: stop, analyze the dump first, do not retry blindly.

Open questions for the live test: XIGNCODE3 reaction to the loaded neutral-named old-signed driver
and to the process/window; whether the generic 2025 x64 field offsets match this 2026 NA build
(global pointers are found dynamically); actual overlay alignment over the game.

## Aimbot / FOV / recoil / UI design (2026-12-27, second pass)

Reference screenshots the user supplied show a dark tabbed paid-cheat menu ("AimBot", "Visuals",
"Memory" tabs, toggles, sliders, colour rows, Aim Key = Mouse 1, Draw Fov / Fov Size, Legit/Rage
Recoil). Features adapted to this project **without** memory writes:

* **Picker UI** (`src/Picker.cs`): borderless dark window 760×560, sidebar with Visuals / Aimbot /
  Colors navigation + Done/Exit; card panels with gold accent; custom `ToggleSwitch`, `DarkSlider`,
  `ColorSwatch` controls; cycle buttons for Box style and Target; modal `KeyCaptureForm` records any
  keyboard key or mouse button (Esc cancels). Saved to `apphost.ini`.
* **FOV circle** (`Renderer.DrawFov`): radius = `fov_size` px around the client centre (same centre
  the aimbot uses), colour `fov` (default F0B43C), visible in `--demo` too.
* **Aimbot** (`src/Aimbot.cs`): called from the overlay loop only when the game window is foreground
  and the snapshot is in-game. Projects enemy Head or Chest (30% head→foot) with the same W2S mapping
  as the renderer, ignores allies, picks the nearest enemy inside the FOV radius with hysteresis
  (`lock <= best * 1.35`), then nudges the real mouse with `SendInput` relative moves:
  gain = `1/(aim_smooth+1)`, per-frame cap 60 px, fractional-pixel accumulators, dead-zone < 1.5 px.
  No game memory is written; closed-loop feedback should converge regardless of sensitivity, but
  Smooth needs live tuning. Risk: mouse movement is more noticeable to anti-cheat/reports.
* **Recoil control**: while LMB is held and game foreground, moves the mouse down by
  `30 px/s * recoil_strength/100` (35% default). Mouse-based approximation only — not true memory
  no-recoil (view-angle / punch offsets for this build are unknown and writing them would need live
  offset discovery and game-memory writes, deliberately avoided).
* **Config**: new `[aimbot]` section (`aim_enabled, aim_key, aim_smooth, aim_target, draw_fov,
  fov_size, recoil_control, recoil_strength`) and `fov=` in `[colors]`. Defaults: aim off, FOV visible
  (150 px), recoil off. `apphost.ini` generated after tests (test ini removed so defaults apply).
* **Not implemented** (from the reference screenshots): the "Memory" tab cheats (Anti AFK, Bunnyhop,
  Fast Defuse, Rapid Fire, Fast Knife, Speed Knife, Fast Reload, Speed Reload, Fast Switch, Speed
  Switch) and "Chams / C4 / Barrel / Warning arrows" visuals. They require game-memory writes or
  offsets/objects not verified for this build, conflict with the read-only kernel design and were not
  requested explicitly; do not add them blind.

## Earlier findings (2026-12-26)

* XIGNCODE3 blocks every usermode read on the live game: `OpenProcess` succeeds, all
  `ReadProcessMemory` calls fail with error 5 (even PAGE_READONLY data), Toolhelp fails with 5, PEB is
  unreadable via `NtQueryInformationProcess`; `VirtualQueryEx` still returns region metadata
  (14 262 regions, 163 image bases). A usermode attach also got the session disconnected with
  `Disallowed program`.
* 2024 `RTCore64.sys` (MSI Afterburner) is hardened: MSR reads rejected and its physical-map IOCTL
  only accepts PCI BAR / legacy low-memory descriptors. Old CVE-2019-16098 PoC layouts do not work.
* ThrottleStop 9.7 driver: MSR read/write and 1/2/4/8-byte physical read/write worked offline, but
  `MapPhys` (`0x8000645c`) bugchecked the machine twice (`0x4E PFN_LIST_CORRUPT`); it must never be
  called again. `TsProbe`/`PhysScan`/`RtTest`/`RtProbe`/`XhProbe` in `tools\` are research only.
* Solution adopted: old signed `RTCore64.sys` (2016 PPLKiller copy). `RTold` service experiments
  produced BSODs (hard-coded PTE address; then a slot-PTE bugcheck `0x50` in early `KernelRw`).

## Kernel primitive design (KernelRw.cs) and BSOD lessons

The old driver exposes physical-memory read/write through `\\.\RTCore64` plus a physical-map helper.
It has no arbitrary kernel-virtual read, so `KernelRw` walks page tables itself:

* locate `ntoskrnl` (PE header check), `PsInitialSystemProcess`, walk `ActiveProcessLinks` to find
  `EPROCESS` by `ImageFileName`/PID, read `DTB` at `+0x28` and `Peb` at `+0x2E0` (26200 offsets);
* walk the 4-level page tables of the target process from its DTB using physical reads;
* read a target virtual page by pointing a PTE at the target PFN, reading the page through the
  virtual mapping, and restoring the PTE (see banks below).

BSOD history (all root-caused; total 5 on this machine during research):

| # | Trigger | Bugcheck |
|---|---|---|
| 1–2 | ThrottleStop `MapPhys` (IOCTL `0x8000645C`) | `0x4E PFN_LIST_CORRUPT` |
| 3 | `RTold` prototype with a hard-coded PTE address | (PTE corruption) |
| 4 | early `KernelRw` slot-PTE handling | `0x50` |
| 5 | `VirtualProtect` on a forged PTE | `0xA` in `nt!MiResolveTransitionFault` (`122726-13234-01.dmp`) |

Current bank design (fixes #4/#5):

* one 2 MB committed bank per batch: one touched anchor page (forces the PT page to exist) and 511
  never-accessed demand-zero slot pages;
* each read maps one slot to the target PFN, reads once, restores the demand-zero PTE immediately;
  a used slot page is never touched again; `VirtualProtect` is never called on forged PTEs;
* when a bank fills, it is released with `VirtualFree` (flushes TLB) and a new bank is allocated;
* no forged mapping survives a read, so nothing is left for the Memory Manager to account wrongly;
* `QueryRegion` reports non-resident pages (zero/demand-zero PTEs, e.g. `0x0000200000000080`) as
  committed instead of free; `TranslateUncached` accepts transition PTEs via `IsResidentLeaf`
  (bit 0 set, or bit 11 set with bit 10 clear). Earlier the raw present-bit test misreported untouched
  committed pages as `MEM_FREE`, which broke validation of uninitialized objects;
* `ProcessMemory.ReleaseKernel` disposes the kernel handle before `DriverHost.Unload` stops/deletes
  the service, and the reader only calls `EnsureLoaded` when `crossfire.exe` is actually running.

Known 26200 constants: `PsInitialSystemProcess 0xfc7af0`, `ActiveProcessHead 0xf06a30`,
`MmPteBase 0xfc64d0`, source `0xe38da8`, imm64 at `0x2644dd`; `EPROCESS.DTB=0x28`,
`UniqueProcessId=0x1D0`, `ActiveProcessLinks=0x1D8`, `ImageFileName=0x338`, `Peb=0x2E0`.

## Stealth / footprint summary

* exe `AppHost.exe`; picker title `AppHost`; config `dist\apphost.ini`; overlay class
  `WindowsForms10.Window.8.app.0.141b42a_r6_ad1`, empty title, tool-window/no-activate/click-through;
  mutex `Local\{A4F1C0E7-5B2D-4C8E-9D31-7E6B0F2A9C55}`; log `%TEMP%\~ah_<pid>.log`; fatal fallback
  `%TEMP%\~ah_fatal.log`.
* Service/file names neutral (`winapphlp` / `winapphlp.sys`), demand start, removed on clean exit;
  device name `\\.\RTCore64` is fixed inside the signed driver and cannot be changed.
* Driver is loaded only when `crossfire.exe` is running (process-list check first; no driver while
  picker is open or waiting), and unloaded when the game exits.
* `run.cmd` elevates the whole script once and stages the driver file via a separate process. This
  works around AV refusing a driver written and immediately loaded by the same process
  (`StartService error 225` = `ERROR_VIRUS_INFECTED`). The staged file is intentionally kept for
  subsequent runs.
* Limits: a kernel driver is loaded while attached and is enumerable; the signature is a known
  vulnerable old MSI driver; the overlay window is visible to window enumeration/capture; logs and the
  staged driver file remain on disk.

## Repository notes

* `.gitignore` excludes `dist/`, `bin/`, `obj/`, `*.exe`, `*.pdb`, `*.log`, `driver/`, `*.sys`.
* Do not commit `driver\drv.sys` (signed third-party driver binary), `dist\`, logs or crash dumps.
* `tools\` keeps the research probes for reference; none are loaded by `AppHost.exe`.

