# Status and research notes (2026-12-26)

## Working
- `dist\CFESP.exe` builds with the in-box .NET Framework 4.x C# 5 compiler; `--selftest` (10/10),
  `--scantest` and `--demo` pass. The ESP overlay renders correctly in demo mode.

## Blocked: live read
- XIGNCODE3 blocks usermode memory access to `crossfire.exe` even when elevated:
  `OpenProcess` succeeds but `ReadProcessMemory` returns `ERROR_ACCESS_DENIED (5)` for every
  region, `CreateToolhelp32Snapshot` fails with 5, while `VirtualQueryEx` /
  `NtQueryInformationProcess` still work. A plain attach gets the session kicked with
  `Disallowed program`. XIGNCODE's kernel driver is not visible in the module list or `\Device`.

## Probes in `tools\`
- `XhProbe.cs`: checks for `\\.\xhunter1`-style devices (none present while the game ran).
- `RtProbe.cs`: read-only probe for MSI Afterburner's loaded `RTCore64.sys`. Current (2024)
  RTCore64 is hardened: MSR `IA32_LSTAR` reads are rejected with `ERROR_INVALID_PARAMETER` and
  the physical-map IOCTL only accepts PCI BAR / legacy low-memory descriptors; the Legacy driver
  has the same MSR range block. Old CVE-2019-16098 PoC IOCTL layouts do not work on it.

## ThrottleStop driver (tested offline OK, 2026-12-26 10:58)
- ThrottleStop 9.7's signed `ThrottleStop.sys` (service `ThrottleStop`, loaded from
  `%TEMP%`) exposes (IOCTL codes relative to 0x80006430):
  - `0x80006448`: read any MSR (input u32, output u64)
  - `0x8000644c`: write MSR (input {u32 msr; u32 pad; u64 value}; blocks 0x174-0x176, 0xC0000081-0x83)
  - `0x80006498`: read physical memory 1/2/4/8 bytes ({u64 pa}, output size = 1/2/4/8)
  - `0x8000649c`: write physical memory 1/2/4/8 bytes ({u64 pa; value}, input length 8+size)
  - `0x8000645c`: map physical memory into the caller's address space ({u64 pa; u32 size},
    output 4/8-byte user VA); `0x80006460` unmaps it.
  Device name is `\\\\.\\ThrottleStop` (admin/elevated). `tools\TsProbe.cs` verified offline with the
  game closed: device opens, MSR reads return real values (IA32_LSTAR, IA32_GS_BASE), physical
  reads at 0x1000/0x100000 work, and MapPhys maps 4 KiB at 0x1000/0x100000 into the caller's
  address space, reads back the bytes and unmaps cleanly.
  Plan: map physical RAM in chunks, find crossfire.exe's EPROCESS (`ImageFileName`) and its
  DirectoryTableBase, walk page tables in user mode, and feed the ESP engine. Detection
  behaviour in-game still needs to be verified.
