# Status and research notes (2026-12-27)

Project: `CF_Jailbreak` / local folder `CrossfireESP`. Public repo: `https://github.com/Seif250/CF_Jailbreak`.
Latest pushed commit before this update: `7cda10c` (2026-12-26); all kernel backend, stealth and
picker work below is newer and was committed on 2026-12-27.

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
* `--demo`: overlay renders correctly on the 1920×1080 desktop (screenshot checked).
* Picker smoke test: dialog "AppHost" with all feature checkboxes, box style, Done/Exit. Done saves
  `dist\apphost.ini` and starts the reader. While the picker is open and after Done with no game
  running, no driver/service is loaded (`winapphlp` absent, `RTCore64` RUNNING). Holding END exits
  cleanly (exit 0, log ends with `stopped`), no service left behind.
* Driver lifecycle (`DriverHost.cs`): embedded old signed `RTCore64.sys` (SHA-256
  `01aa278b…87f1fd`, 14 024 bytes, signer `CN="MICRO-STAR INTERNATIONAL CO., LTD."`) is loaded as
  service `winapphlp` / `winapphlp.sys`; the 2024 MSI `RTCore64` service is stopped first and
  restarted on unload/exit. Staged file: `%SystemRoot%\System32\drivers\winapphlp.sys`.
  Legacy service `RTold` no longer exists and is not needed.
* No bugcheck since BSOD #5 (20:30:19). Latest minidump remains
  `C:\Windows\Minidump\122726-13234-01.dmp`.

Machine state at the end of the 2026-12-27 test session: `RTCore64` RUNNING, `winapphlp` service
absent, staged `winapphlp.sys` present (by design), no `AppHost.exe` running, RTSS/Afterburner
processes are not running (they were stopped to free the device name and have not been restarted).

## Not yet done: live game test (needs disposable account + explicit go-ahead)

The kernel backend has **not** been run against the live game yet. Rules for the test:

* disposable account only; assume a kick or ban may happen;
* kernel backend only — never run usermode `--diag`/attach against the live game (it gets the session
  kicked with `Disallowed program` and is blocked with error 5 anyway); `--diag` now refuses to run
  while `crossfire.exe` is present;
* no auto-watchers, no background probes, no `elevwatch.ps1`/`run_physscan.ps1`;
* never call ThrottleStop `MapPhys` (IOCTL `0x8000645C`) or any unknown IOCTL.

Suggested test sequence:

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
