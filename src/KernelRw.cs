using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace CFESP
{
    public sealed class KernelProcess
    {
        public ulong Eprocess;
        public int Pid;
        public ulong Dtb;
        public string Name = "";
    }

    /// <summary>
    /// Kernel VA read/write + arbitrary physical-page mapping through the OLD 2016 vulnerable MSI
    /// RTCore64.sys (PPLKiller copy, service "RTold"). Why this exists: XIGNCODE3 denies the usual
    /// usermode attach (OpenProcess/ReadProcessMemory/Toolhelp) against the live game, so every game
    /// read here goes through:
    ///   1) IOCTL 0x80002048 / 0x8000204c : 4-byte kernel VA read / write (no probe, no SEH).
    ///   2) One-shot PTE slots : a freshly committed 2 MB "bank" (512 pages) has a materialized PT
    ///      page (one anchor page touched) and 511 untouched pages whose PTE is the demand-zero
    ///      entry. The PTE of an untouched page is pointed at a foreign physical frame, the page
    ///      is read ONCE (no stale TLB entry can exist for a never-accessed page), and the PTE is
    ///      put back to its demand-zero value. VirtualProtect is NEVER called on a forged PTE: the
    ///      Memory Manager accounts the PFN found in the PTE, so calling VirtualProtect while the
    ///      PTE is forged corrupts PFN/share accounting and eventually crashes the machine
    ///      (observed 2026-12-27, bugcheck 0xA in nt!MiResolveTransitionFault on a page that had
    ///      been read through a forged slot). A used slot page is never touched again; when all
    ///      511 slots of a bank are spent, the whole reservation is released (which flushes every
    ///      stale TLB entry) and a new bank is created.
    ///   3) The game's own page tables (from its EPROCESS.DirectoryTableBase) are walked through
    ///      physical reads, so game VA -> PFN translation never calls a kernel API.
    ///
    /// Safety rules baked in (after 5 BSODs in research):
    ///   * PTE base is randomized per boot on build 26200; it is read at runtime from MmPteBase
    ///     (ntoskrnl+0xFC64D0, ALMOSTRO) and cross-checked against the patched imm64 in
    ///     MmGetPhysicalAddress and the source global. The on-disk 0xFFFFF68000000000 is NEVER used.
    ///   * IOCTL addresses are only kernel image slots (validated header), pool pointers taken from
    ///     the ActiveProcessLinks list, PTEs of our own bank pages, or physical frames read from
    ///     live page tables (validated against installed RAM).
    ///   * Forged PTEs are only ever written over demand-zero PTEs of pages that have never been
    ///     accessed, and are restored immediately after a single read.
    /// </summary>
    public sealed class KernelRw : IDisposable
    {
        private const uint GENERIC_READ = 0x80000000;
        private const uint GENERIC_WRITE = 0x40000000;
        private const uint OPEN_EXISTING = 3;
        public const uint IOCTL_READ = 0x80002048;
        public const uint IOCTL_WRITE = 0x8000204c;

        // ntoskrnl build 26200 RVAs (verified against the installed kernel image and live).
        private const ulong PS_INITIAL_SYSTEM_PROCESS_RVA = 0xfc7af0UL;
        private const ulong ACTIVE_PROCESS_HEAD_RVA = 0xf06a30UL;
        private const ulong PTE_BASE_ALMOSTRO_RVA = 0xfc64d0UL;
        private const ulong PTE_BASE_SRC_RVA = 0xe38da8UL;
        private const ulong MGPA_PTE_IMM_RVA = 0x2644ddUL;
        // EPROCESS offsets for 26200, validated at runtime from the System process.
        private const int OFF_DTB = 0x28;
        private const int OFF_PID = 0x1D0;
        private const int OFF_LINKS = 0x1D8;
        private const int OFF_NAME = 0x338;
        // EPROCESS.Peb on 26200. Validated at runtime against NtQueryInformationProcess(self).
        // Measured 2026-12-27 on build 26200: the exact PEB pointer sits at EPROCESS+0x2E0
        // (0x550 holds a small flag/refcount value, not a pointer).
        public const int OFF_PEB = 0x2E0;

        private const ulong PFN_MASK = 0x000FFFFFFFFFF000UL;
        private const ulong PTE_NX = 0x8000000000000005UL; // NX | user | present, read-only
        private const int SLOT_COUNT = 256;                // max pages per ReadVirtual batch
        private const int SLOT_SIZE = 0x1000;
        private const int BANK_PAGES = 512;                // one 2 MB page-table region
        private const int BANK_SIZE = 0x200000;
        private const int BANK_RESERVE = 0x400000;         // reserve extra to align to 2 MB
        private const int XLAT_TTL_MS = 1500;
        private const uint MEM_COMMIT = 0x1000;
        private const uint MEM_DECOMMIT = 0x4000;
        private const uint MEM_RESERVE = 0x2000;
        private const uint MEM_RELEASE = 0x8000;
        private const uint PAGE_NOACCESS = 0x01;

        private struct Xlat { public ulong Val; public int Tick; }
        private struct XKey : IEquatable<XKey>
        {
            public ulong Dtb;
            public ulong Va;
            public bool Equals(XKey o) { return Dtb == o.Dtb && Va == o.Va; }
            public override bool Equals(object o) { return o is XKey && Equals((XKey)o); }
            public override int GetHashCode() { return unchecked((int)(Dtb * 0x9E3779B97F4A7C15UL ^ (Va * 0xBF58476D1CE4E5B9UL) >> 32)); }
        }

        private sealed class Bank
        {
            public IntPtr Reserve;      // base returned by VirtualAlloc (MEM_RESERVE)
            public IntPtr Base;         // 2 MB aligned committed base
            public ulong PteBaseAddr;   // PTE address of Base
            public ulong OrigPte;       // demand-zero PTE every untouched page of the bank has
            public int Next;            // next unused slot index (1..511; page 0 is the anchor)
        }

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr CreateFileW(string name, uint access, uint share, IntPtr sa, uint creation, uint flags, IntPtr template);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DeviceIoControl(IntPtr h, uint code, IntPtr inBuf, int inSize, IntPtr outBuf, int outSize, out int bytesReturned, IntPtr overlapped);

        [DllImport("kernel32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(IntPtr h);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr VirtualAlloc(IntPtr addr, UIntPtr size, uint allocType, uint protect);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool VirtualFree(IntPtr addr, UIntPtr size, uint freeType);

        [DllImport("psapi.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool EnumDeviceDrivers(IntPtr[] bases, uint cb, out uint needed);

        [DllImport("psapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern uint GetDeviceDriverBaseNameW(IntPtr imageBase, StringBuilder name, int size);

        [DllImport("kernel32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetPhysicallyInstalledSystemMemory(out ulong totalKb);

        private IntPtr _dev = new IntPtr(-1);
        private IntPtr _buf;
        private ulong _kbase;
        private ulong _pteBase;
        private ulong _maxPfn = 0x4000000UL;
        private readonly Dictionary<XKey, Xlat> _xlat = new Dictionary<XKey, Xlat>();
        private readonly List<Bank> _banks = new List<Bank>();
        private Bank _curBank;
        private readonly ulong[] _batchPfn = new ulong[SLOT_COUNT];
        private readonly IntPtr[] _batchVa = new IntPtr[SLOT_COUNT];
        private readonly ulong[] _batchPte = new ulong[SLOT_COUNT];
        private readonly ulong[] _batchOrig = new ulong[SLOT_COUNT];
        private readonly object _lock = new object();
        private bool _open;

        /// <summary>Monotonic count of one-shot slot page acquisitions (1 per kernel page read).</summary>
        public long SlotAcquires;

        public string LastError = "";
        public ulong KernelBase { get { return _kbase; } }
        public ulong PteBase { get { return _pteBase; } }
        public bool IsOpen { get { return _open; } }
        public ulong MaxPfn { get { return _maxPfn; } }
        public ulong BankBase { get { return _curBank == null || _curBank.Base == IntPtr.Zero ? 0UL : unchecked((ulong)_curBank.Base.ToInt64()); } }

        // ------------------------------------------------------------------
        // Open / validate / dispose
        // ------------------------------------------------------------------

        public bool Open()
        {
            lock (_lock)
            {
                if (_open) return true;
                LastError = "";
                try
                {
                    // Make sure the device belongs to the old read primitive before opening it: the
                    // 2024 RTCore64 service (MSI Afterburner) exposes the same device name but is
                    // hardened, so DriverHost stops it and loads the embedded image under a neutral
                    // service/file name (and restores everything on exit).
                    if (!DriverHost.EnsureLoaded())
                    {
                        LastError = "kernel device unavailable (" + DriverHost.LastError + ")";
                        return false;
                    }
                    _dev = CreateFileW("\\\\.\\RTCore64", GENERIC_READ | GENERIC_WRITE, 0, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
                    if (_dev == new IntPtr(-1) || _dev == IntPtr.Zero)
                    {
                        LastError = "cannot open kernel device (err=" + Marshal.GetLastWin32Error() + ")";
                        _dev = new IntPtr(-1);
                        return false;
                    }
                    _buf = Marshal.AllocHGlobal(0x40);
                    if (_buf == IntPtr.Zero) { LastError = "AllocHGlobal failed"; CleanupLocked(); return false; }
                    _open = true; // device is usable for KRead/KWrite from here on

                    _kbase = FindNtoskrnlBase();
                    if (_kbase == 0) { LastError = "ntoskrnl base not found"; CleanupLocked(); return false; }
                    uint mz, lfanew, sig;
                    if (!KRead32(_kbase, out mz) || (ushort)mz != 0x5A4D
                        || !KRead32(_kbase + 0x3C, out lfanew) || lfanew == 0 || lfanew > 0x400
                        || !KRead32(_kbase + lfanew, out sig) || sig != 0x4550)
                    {
                        LastError = "ntoskrnl PE header check failed";
                        CleanupLocked();
                        return false;
                    }

                    // Runtime page-table base. On 26200 MmPteBase is randomized per boot; the .data
                    // mirror is overwritten by INIT with unrelated data, so only these three must agree:
                    ulong gAlmostro, gSrc, imm;
                    if (!KRead64(_kbase + PTE_BASE_ALMOSTRO_RVA, out gAlmostro)
                        || !KRead64(_kbase + PTE_BASE_SRC_RVA, out gSrc)
                        || !KRead64(_kbase + MGPA_PTE_IMM_RVA, out imm))
                    {
                        LastError = "cannot read PTE base globals (" + LastError + ")";
                        CleanupLocked();
                        return false;
                    }
                    if (!IsKernelPointer(gAlmostro) || (gAlmostro & 0x1FFFFFFFUL) != 0 || gAlmostro != gSrc || gAlmostro != imm)
                    {
                        LastError = "runtime PTE base failed validation (almostro=0x" + gAlmostro.ToString("X") + " src=0x" + gSrc.ToString("X") + " imm=0x" + imm.ToString("X") + ")";
                        CleanupLocked();
                        return false;
                    }
                    _pteBase = gAlmostro;

                    try
                    {
                        ulong totalKb;
                        // Physical address space can extend ABOVE installed RAM because RAM that
                        // overlaps MMIO/firmware holes is remapped higher (observed PFN 0x453FC4 on
                        // a 16 GiB machine whose RAM ends at PFN 0x400000). Keep a 4 GiB margin so
                        // real RAM frames are never rejected, while still rejecting absurd PFNs.
                        if (GetPhysicallyInstalledSystemMemory(out totalKb) && totalKb > 0) _maxPfn = totalKb / 4 + 0x100000UL;
                    }
                    catch { }
                    _xlat.Clear();

                    // Materialize the first bank and validate the demand-zero PTE assumption.
                    Bank first = CreateBankLocked();
                    if (first == null) { CleanupLocked(); return false; }
                    _banks.Add(first);
                    _curBank = first;
                    return true;
                }
                catch (Exception ex)
                {
                    LastError = "KernelRw.Open exception: " + ex.Message;
                    CleanupLocked();
                    return false;
                }
            }
        }

        public void Dispose()
        {
            lock (_lock)
            {
                CleanupLocked();
            }
        }

        private void CleanupLocked()
        {
            _open = false;
            for (int i = 0; i < _banks.Count; i++)
            {
                try { VirtualFree(_banks[i].Reserve, UIntPtr.Zero, MEM_RELEASE); } catch { }
            }
            _banks.Clear();
            _curBank = null;
            if (_buf != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(_buf);
                _buf = IntPtr.Zero;
            }
            if (_dev != new IntPtr(-1) && _dev != IntPtr.Zero) { CloseHandle(_dev); }
            _dev = new IntPtr(-1);
            _xlat.Clear();
        }

        public void ClearXlat() { _xlat.Clear(); }

        // ------------------------------------------------------------------
        // One-shot PTE banks
        // ------------------------------------------------------------------

        private Bank CreateBankLocked()
        {
            IntPtr reserve = VirtualAlloc(IntPtr.Zero, new UIntPtr((uint)BANK_RESERVE), MEM_RESERVE, 0x04);
            if (reserve == IntPtr.Zero) { LastError = "VirtualAlloc bank reserve failed err=" + Marshal.GetLastWin32Error(); return null; }
            ulong rb = unchecked((ulong)reserve.ToInt64());
            ulong aligned = (rb + (ulong)(BANK_SIZE - 1)) & ~(ulong)(BANK_SIZE - 1);
            // Commit and touch ONLY the anchor page (index 0). This forces the page-table page for
            // the whole 2 MB region to exist; every slot page is committed on demand in
            // AcquireSlot and decommitted in ReleaseSlot, so a slot VA is never mapped twice
            // (stale TLB entries can never return an old physical frame).
            IntPtr anchor = VirtualAlloc(new IntPtr(unchecked((long)aligned)), new UIntPtr((uint)SLOT_SIZE), MEM_COMMIT, 0x04);
            if (anchor == IntPtr.Zero)
            {
                LastError = "VirtualAlloc bank anchor commit failed err=" + Marshal.GetLastWin32Error();
                VirtualFree(reserve, UIntPtr.Zero, MEM_RELEASE);
                return null;
            }
            Marshal.WriteByte(anchor, 0, 0x5A);
            ulong pteAddr = unchecked(_pteBase + ((aligned >> 12) * 8UL));
            ulong o0 = 0;
            if (!KRead64(pteAddr, out o0) || (o0 & 1) == 0)
            {
                LastError = "bank anchor PTE validation failed (pte0=0x" + o0.ToString("X") + ")";
                VirtualFree(reserve, UIntPtr.Zero, MEM_RELEASE);
                return null;
            }
            Bank b = new Bank();
            b.Reserve = reserve;
            b.Base = anchor;
            b.PteBaseAddr = pteAddr;
            b.OrigPte = 0;
            b.Next = 1; // page 0 is the touched anchor
            return b;
        }

        private bool AcquireSlot(out IntPtr slotVa, out ulong pteAddr, out ulong origPte)
        {
            slotVa = IntPtr.Zero; pteAddr = 0; origPte = 0;
            if (_curBank == null || _curBank.Next >= BANK_PAGES)
            {
                // Banks are never freed/reused: a fresh 2 MB VA range per 511 slots keeps any
                // stale TLB translation from a previously forged PTE out of the picture.
                Bank nb = CreateBankLocked();
                if (nb == null) return false;
                _banks.Add(nb);
                _curBank = nb;
            }
            Bank b = _curBank;
            int idx = b.Next;
            IntPtr va = new IntPtr(b.Base.ToInt64() + (long)idx * SLOT_SIZE);
            if (VirtualAlloc(va, new UIntPtr((uint)SLOT_SIZE), MEM_COMMIT, 0x04) != va)
            {
                LastError = "VirtualAlloc slot commit failed err=" + Marshal.GetLastWin32Error();
                return false;
            }
            ulong pa = b.PteBaseAddr + (ulong)(idx * 8);
            ulong orig = 0;
            if (!KRead64(pa, out orig))
            {
                VirtualFree(va, new UIntPtr((uint)SLOT_SIZE), MEM_DECOMMIT);
                return false;
            }
            b.Next = idx + 1;
            slotVa = va; pteAddr = pa; origPte = orig;
            SlotAcquires++;
            return true;
        }

        /// <summary>Restore the original (non-present demand-zero) PTE and drop the slot page.</summary>
        private void ReleaseSlot(IntPtr slotVa, ulong pteAddr, ulong origPte)
        {
            KWrite64(pteAddr, origPte);
            VirtualFree(slotVa, new UIntPtr((uint)SLOT_SIZE), MEM_DECOMMIT);
        }

        /// <summary>Legacy hook: banks stay reserved until Close().</summary>
        private void RecycleFullBanks()
        {
        }

        // ------------------------------------------------------------------
        // Kernel VA read/write (IOCTLs) -- kernel addresses only
        // ------------------------------------------------------------------

        private static bool IsKernelPointer(ulong p)
        {
            return p >= 0xFFFF800000000000UL && p <= 0xFFFFFFFFFFFFFFF0UL;
        }

        private void ResetBuf()
        {
            for (int i = 0; i < 0x30; i++) Marshal.WriteByte(_buf, i, 0);
        }

        public bool KRead32(ulong addr, out uint value)
        {
            value = 0;
            if (_dev == new IntPtr(-1) || _buf == IntPtr.Zero) return false;
            if (!IsKernelPointer(addr)) { LastError = "KRead32 refused non-kernel address 0x" + addr.ToString("X"); return false; }
            lock (_lock)
            {
                ResetBuf();
                Marshal.WriteInt64(_buf, 0x08, unchecked((long)addr));
                Marshal.WriteInt32(_buf, 0x14, 0);
                Marshal.WriteInt32(_buf, 0x18, 4);
                int br;
                if (!DeviceIoControl(_dev, IOCTL_READ, _buf, 0x30, _buf, 0x30, out br, IntPtr.Zero))
                {
                    LastError = "KRead32(0x" + addr.ToString("X") + ") err=" + Marshal.GetLastWin32Error();
                    return false;
                }
                value = unchecked((uint)Marshal.ReadInt32(_buf, 0x1C));
                return true;
            }
        }

        public bool KRead64(ulong addr, out ulong value)
        {
            value = 0;
            if (!IsKernelPointer(addr)) return false;
            uint lo, hi;
            if (!KRead32(addr, out lo)) return false;
            if (!KRead32(addr + 4, out hi)) return false;
            value = ((ulong)hi << 32) | lo;
            return true;
        }

        public bool KWrite32(ulong addr, uint value)
        {
            if (_dev == new IntPtr(-1) || _buf == IntPtr.Zero) return false;
            if (!IsKernelPointer(addr)) { LastError = "KWrite32 refused non-kernel address 0x" + addr.ToString("X"); return false; }
            lock (_lock)
            {
                ResetBuf();
                Marshal.WriteInt64(_buf, 0x08, unchecked((long)addr));
                Marshal.WriteInt32(_buf, 0x14, 0);
                Marshal.WriteInt32(_buf, 0x18, 4);
                Marshal.WriteInt32(_buf, 0x1C, unchecked((int)value));
                int br;
                if (!DeviceIoControl(_dev, IOCTL_WRITE, _buf, 0x30, _buf, 0x30, out br, IntPtr.Zero))
                {
                    LastError = "KWrite32(0x" + addr.ToString("X") + ") err=" + Marshal.GetLastWin32Error();
                    return false;
                }
                return true;
            }
        }

        // 8-byte write as two 32-bit writes: high dword first, then low dword (which carries present).
        public bool KWrite64(ulong addr, ulong value)
        {
            if (!IsKernelPointer(addr)) return false;
            if (!KWrite32(addr + 4, (uint)(value >> 32))) return false;
            return KWrite32(addr, (uint)value);
        }

        // ------------------------------------------------------------------
        // Physical frame access through one-shot slots
        // ------------------------------------------------------------------

        private bool PhysReadU64(ulong paddr, out ulong v)
        {
            v = 0;
            int off = (int)(paddr & 0xFFF);
            if (off > SLOT_SIZE - 8)
            {
                byte[] tmp = new byte[8];
                if (!PhysReadBytes(paddr, tmp, 0, 8)) return false;
                v = BitConverter.ToUInt64(tmp, 0);
                return true;
            }
            ulong pfn = paddr >> 12;
            if (pfn == 0 || pfn >= _maxPfn) return false;
            IntPtr sva; ulong spa, sorig;
            if (!AcquireSlot(out sva, out spa, out sorig)) return false;
            bool ok = false;
            try
            {
                if (!KWrite64(spa, (pfn << 12) | PTE_NX)) return false;
                v = unchecked((ulong)Marshal.ReadInt64(IntPtr.Add(sva, off)));
                ok = true;
            }
            finally
            {
                ReleaseSlot(sva, spa, sorig);
            }
            return ok;
        }

        private bool PhysReadBytes(ulong paddr, byte[] dst, int dstOff, int len)
        {
            while (len > 0)
            {
                ulong page = paddr & ~0xFFFUL;
                int off = (int)(paddr & 0xFFF);
                int n = Math.Min(len, SLOT_SIZE - off);
                ulong pfn = page >> 12;
                if (pfn == 0 || pfn >= _maxPfn) return false;
                IntPtr sva; ulong spa, sorig;
                if (!AcquireSlot(out sva, out spa, out sorig)) return false;
                bool ok = false;
                try
                {
                    if (!KWrite64(spa, (pfn << 12) | PTE_NX)) return false;
                    Marshal.Copy(IntPtr.Add(sva, off), dst, dstOff, n);
                    ok = true;
                }
                finally
                {
                    ReleaseSlot(sva, spa, sorig);
                }
                if (!ok) return false;
                paddr += (ulong)n; dstOff += n; len -= n;
            }
            return true;
        }

        // ------------------------------------------------------------------
        // Page-table walk of a foreign process (DTB -> PFN), no kernel API
        // ------------------------------------------------------------------

        private ulong CheckPfn(ulong pfn)
        {
            return (pfn != 0 && pfn < _maxPfn) ? pfn : 0;
        }

        private ulong TranslateUncached(ulong dtb, ulong page)
        {
            ulong dtbPage = dtb & PFN_MASK;
            if (dtbPage == 0 || dtbPage >= (_maxPfn << 12)) return 0;
            ulong e;
            if (!PhysReadU64(dtbPage + (((page >> 39) & 0x1FFUL) * 8UL), out e)) return 0;
            if ((e & 1) == 0) return 0;
            if (!PhysReadU64((e & PFN_MASK) + (((page >> 30) & 0x1FFUL) * 8UL), out e)) return 0;
            if ((e & 1) == 0) return 0;
            if ((e & 0x80UL) != 0) return CheckPfn(((e & PFN_MASK) >> 12) + ((page >> 12) & 0x3FFFFUL)); // 1 GB page
            if (!PhysReadU64((e & PFN_MASK) + (((page >> 21) & 0x1FFUL) * 8UL), out e)) return 0;
            if ((e & 1) == 0) return 0;
            if ((e & 0x80UL) != 0) return CheckPfn(((e & PFN_MASK) >> 12) + ((page >> 12) & 0x1FFUL)); // 2 MB page
            if (!PhysReadU64((e & PFN_MASK) + (((page >> 12) & 0x1FFUL) * 8UL), out e)) return 0;
            // Present page: PFN field is bits 12..51. Non-present transition PTE (bit 11 set,
            // prototype bit 10 clear): bit 45 is a software flag, clear it before extracting PFN.
            if ((e & 1) != 0) return CheckPfn((e & PFN_MASK) >> 12);
            if ((e & 0xC00UL) == 0x800UL) return CheckPfn((e & 0x000FDFFFFFFFF000UL) >> 12);
            return 0;
        }

        /// <summary>Resolve the raw leaf PTE for a VA (0 when an upper level is not present). Diagnostics only.</summary>
        public bool GetLeafPte(ulong dtb, ulong va, out ulong pte)
        {
            pte = 0;
            lock (_lock)
            {
                if (!_open) return false;
                ulong page = va & ~0xFFFUL;
                ulong dtbPage = dtb & PFN_MASK;
                if (dtbPage == 0 || dtbPage >= (_maxPfn << 12)) return false;
                ulong e;
                if (!PhysReadU64(dtbPage + (((page >> 39) & 0x1FFUL) * 8UL), out e) || (e & 1) == 0) return false;
                if (!PhysReadU64((e & PFN_MASK) + (((page >> 30) & 0x1FFUL) * 8UL), out e) || (e & 1) == 0) return false;
                if ((e & 0x80UL) != 0) { pte = e; return true; }
                if (!PhysReadU64((e & PFN_MASK) + (((page >> 21) & 0x1FFUL) * 8UL), out e) || (e & 1) == 0) return false;
                if ((e & 0x80UL) != 0) { pte = e; return true; }
                // Leaf entry is returned raw even when not present (prototype / transition / paged).
                if (!PhysReadU64((e & PFN_MASK) + (((page >> 12) & 0x1FFUL) * 8UL), out e)) return false;
                pte = e;
                return true;
            }
        }

        private bool Translate(ulong dtb, ulong vaPage, out ulong pfn)
        {
            pfn = 0;
            int now = Environment.TickCount;
            XKey key;
            key.Dtb = dtb & PFN_MASK;
            key.Va = vaPage;
            Xlat x;
            if (_xlat.TryGetValue(key, out x))
            {
                int age = unchecked(now - x.Tick);
                if (age >= 0 && age < XLAT_TTL_MS)
                {
                    if (x.Val == ulong.MaxValue) return false;
                    pfn = x.Val;
                    return true;
                }
            }
            ulong res = TranslateUncached(dtb, vaPage);
            if (_xlat.Count > (1 << 18)) _xlat.Clear();
            x.Val = res == 0 ? ulong.MaxValue : res;
            x.Tick = now;
            _xlat[key] = x;
            if (res == 0) return false;
            pfn = res;
            return true;
        }

        /// <summary>
        /// Read foreign-process virtual memory: walk its page tables to PFNs, point one-shot slot
        /// pages at up to 256 pages, copy, then restore every slot PTE to its demand-zero entry.
        /// Returns false if any byte in the range is not backed by a present page.
        /// </summary>
        public bool ReadVirtual(ulong dtb, ulong address, byte[] buffer, int offset, int size)
        {
            if (!_open) return false;
            if (buffer == null || size < 0 || offset < 0 || offset + size > buffer.Length) return false;
            if (size == 0) return true;
            if (address < 0x10000UL || (dtb & PFN_MASK) == 0) return false;
            lock (_lock)
            {
                bool result = true;
                int done = 0;
                try
                {
                    while (done < size)
                    {
                        ulong cur = address + (ulong)done;
                        int pageOff = (int)(cur & 0xFFF);
                        long remain = (long)size - done;
                        int pages = (int)((pageOff + remain + SLOT_SIZE - 1) / SLOT_SIZE);
                        if (pages > SLOT_COUNT) pages = SLOT_COUNT;
                        ulong basePage = cur & ~0xFFFUL;
                        for (int i = 0; i < pages; i++)
                        {
                            ulong pfn;
                            if (!Translate(dtb, basePage + (ulong)((long)i * SLOT_SIZE), out pfn)) { result = false; break; }
                            _batchPfn[i] = pfn;
                        }
                        if (!result) break;
                        // Acquire one untouched slot page per target page (slots may span banks).
                        for (int i = 0; i < pages; i++)
                        {
                            IntPtr sva; ulong spa, sorig;
                            if (!AcquireSlot(out sva, out spa, out sorig)) { result = false; break; }
                            _batchVa[i] = sva; _batchPte[i] = spa; _batchOrig[i] = sorig;
                        }
                        if (!result) break;
                        int written = 0;
                        try
                        {
                            for (int i = 0; i < pages; i++)
                            {
                                if (!KWrite64(_batchPte[i], (_batchPfn[i] << 12) | PTE_NX)) { result = false; break; }
                                written++;
                            }
                            if (!result) break;
                            int copyLen = (int)Math.Min(remain, (long)(pages * SLOT_SIZE) - pageOff);
                            int left = copyLen, pos = 0, idx = 0, off = pageOff;
                            while (left > 0)
                            {
                                int n = Math.Min(left, SLOT_SIZE - off);
                                Marshal.Copy(IntPtr.Add(_batchVa[idx], off), buffer, offset + done + pos, n);
                                left -= n; pos += n; idx++; off = 0;
                            }
                            done += copyLen;
                        }
                        finally
                        {
                            for (int i = 0; i < written; i++) ReleaseSlot(_batchVa[i], _batchPte[i], _batchOrig[i]);
                        }
                    }
                }
                finally
                {
                    RecycleFullBanks();
                }
                return result;
            }
        }

        // ------------------------------------------------------------------
        // Page-table image discovery fallback (loader entries can sit on non-resident pages)
        // ------------------------------------------------------------------

        public delegate bool PresentPageCallback(ulong va, ulong physAddr);

        /// <summary>
        /// Map one physical frame (4 KB aligned) into a one-shot slot and copy bytes out of it.
        /// Caller must hold _lock (or be inside a method that does).
        /// </summary>
        private bool MapPhysCopyLocked(ulong paddrAligned, byte[] dst, int off, int len)
        {
            ulong pfn = paddrAligned >> 12;
            if (pfn == 0 || pfn >= _maxPfn) return false;
            IntPtr sva; ulong spa, sorig;
            if (!AcquireSlot(out sva, out spa, out sorig)) return false;
            bool ok = false;
            try
            {
                if (!KWrite64(spa, paddrAligned | PTE_NX)) return false;
                Marshal.Copy(sva, dst, off, len);
                ok = true;
            }
            finally
            {
                ReleaseSlot(sva, spa, sorig);
            }
            return ok;
        }

        /// <summary>Read up to 4 KB from a physical frame (used by the image-base fallback finder).</summary>
        public bool ReadPhysFrame(ulong paddrAligned, byte[] dst, int len)
        {
            lock (_lock)
            {
                if (!_open) return false;
                return MapPhysCopyLocked(paddrAligned & ~0xFFFUL, dst, 0, Math.Min(len, SLOT_SIZE));
            }
        }

        /// <summary>
        /// Walk the process page tables (physical reads only) and report every resident page that
        /// starts a run of resident pages inside [start, end). Large-page regions are reported at
        /// their first page. Returns true when the callback asked to stop.
        /// </summary>
        public bool ScanRunStarts(ulong dtb, ulong start, ulong end, PresentPageCallback cb)
        {
            ScanPdMapFail = ScanPtMapFail = ScanLeaf = 0;
            lock (_lock)
            {
                if (!_open) { ScanError = "not open"; return false; }
                bool stopped = false;
                try
                {
                    ulong s = start & ~0xFFFUL, e = (end + 0xFFFUL) & ~0xFFFUL;
                    if (e <= s) return false;
                    ulong dtbBase = dtb & PFN_MASK;
                    byte[] pd = new byte[0x1000];
                    byte[] pt = new byte[0x1000];
                    int i4First = (int)((s >> 39) & 0x1FFUL);
                    int i4Last = (int)(((e - 1) >> 39) & 0x1FFUL);
                    for (int i4 = i4First; i4 <= i4Last && !stopped; i4++)
                    {
                        ulong e4;
                        if (!PhysReadU64(dtbBase + (ulong)i4 * 8UL, out e4) || (e4 & 1) == 0) continue;
                        ulong pdptBase = e4 & PFN_MASK;
                        ulong va4 = (ulong)i4 << 39;
                        for (int i3 = 0; i3 < 512 && !stopped; i3++)
                        {
                            ulong va3 = va4 | ((ulong)i3 << 30);
                            if (va3 >= e || va3 + 0x40000000UL <= s) continue;
                            ulong e3;
                            if (!PhysReadU64(pdptBase + (ulong)i3 * 8UL, out e3) || (e3 & 1) == 0) continue;
                            if ((e3 & 0x80UL) != 0)
                            {
                                if (va3 >= s && cb(va3, e3 & PFN_MASK)) stopped = true;
                                continue;
                            }
                            if (!MapPhysCopyLocked(e3 & PFN_MASK, pd, 0, 0x1000)) { ScanPdMapFail++; continue; }
                            for (int i2 = 0; i2 < 512 && !stopped; i2++)
                            {
                                ulong va2 = va3 | ((ulong)i2 << 21);
                                if (va2 >= e || va2 + 0x200000UL <= s) continue;
                                ulong e2 = BitConverter.ToUInt64(pd, i2 * 8);
                                if ((e2 & 1) == 0) continue;
                                if ((e2 & 0x80UL) != 0)
                                {
                                    if (va2 >= s && cb(va2, e2 & PFN_MASK)) stopped = true;
                                    continue;
                                }
                                if (!MapPhysCopyLocked(e2 & PFN_MASK, pt, 0, 0x1000)) { ScanPtMapFail++; continue; }
                                bool prev = false; // first page of each PT is treated as a possible run start
                                for (int i1 = 0; i1 < 512 && !stopped; i1++)
                                {
                                    ulong pte = BitConverter.ToUInt64(pt, i1 * 8);
                                    bool pres = IsResidentLeaf(pte);
                                    if (pres && !prev)
                                    {
                                        ulong va = va2 | ((ulong)i1 << 12);
                                        ulong phys = ((pte & 0x800UL) != 0 && (pte & 1) == 0)
                                            ? (pte & 0x000FDFFFFFFFF000UL) : (pte & PFN_MASK);
                                        if (va >= s && va < e && cb(va, phys)) stopped = true;
                                    }
                                    prev = pres;
                                }
                            }
                        }
                    }
                }
                catch (Exception ex) { ScanError = ex.ToString(); }
                return stopped;
            }
        }

        public string ScanError = "";
        public string DebugBank { get { return _curBank == null ? "null" : ("next=" + _curBank.Next + " banks=" + _banks.Count + " lastErr=" + LastError); } }
        public int ScanPdMapFail, ScanPtMapFail, ScanLeaf;

        /// <summary>
        /// Region view for the scanner (replaces VirtualQueryEx on an unreadable process): returns
        /// the run of consecutive resident pages starting at address with the same protection.
        /// Non-resident pages (zero / demand-zero / paged-out PTEs) are reported as a committed
        /// read-only run so callers never mistake untouched committed memory for free memory.
        /// </summary>
        public bool QueryRegion(ulong dtb, ulong address, out ulong baseAddr, out ulong size, out uint protect, out uint state)
        {
            baseAddr = address & ~0xFFFUL;
            size = SLOT_SIZE;
            protect = Native.PAGE_NOACCESS;
            state = 0x10000; // MEM_FREE
            if (!_open || address < 0x10000UL) return false;
            lock (_lock)
            {
                try
                {
                    ulong e4, e3, e2;
                    ulong pml4 = (dtb & PFN_MASK) + (((address >> 39) & 0x1FFUL) * 8UL);
                    if (!PhysReadU64(pml4, out e4) || (e4 & 1) == 0) return true;
                    if (!PhysReadU64((e4 & PFN_MASK) + (((address >> 30) & 0x1FFUL) * 8UL), out e3) || (e3 & 1) == 0) return true;
                    if ((e3 & 0x80UL) != 0) // 1 GB page
                    {
                        baseAddr = address & ~0x3FFFFFFFUL; size = 0x40000000UL; protect = ProtFromPte(e3); state = MEM_COMMIT;
                        return true;
                    }
                    if (!PhysReadU64((e3 & PFN_MASK) + (((address >> 21) & 0x1FFUL) * 8UL), out e2) || (e2 & 1) == 0) return true;
                    if ((e2 & 0x80UL) != 0) // 2 MB page
                    {
                        baseAddr = address & ~0x1FFFFFUL; size = 0x200000UL; protect = ProtFromPte(e2); state = MEM_COMMIT;
                        return true;
                    }
                    int idx = (int)((address >> 12) & 0x1FFUL);
                    ulong ptPfn = (e2 & PFN_MASK) >> 12;
                    if (ptPfn == 0 || ptPfn >= _maxPfn) return true;
                    IntPtr sva; ulong spa, sorig;
                    if (!AcquireSlot(out sva, out spa, out sorig)) return false;
                    try
                    {
                        if (!KWrite64(spa, (ptPfn << 12) | PTE_NX)) return false;
                        ulong pte = unchecked((ulong)Marshal.ReadInt64(IntPtr.Add(sva, idx * 8)));
                        uint p;
                        int count = 1;
                        if (IsResidentLeaf(pte))
                        {
                            // Present or transition page: readable at its real protection.
                            p = ProtFromPte(pte);
                            for (int j = idx + 1; j < 512; j++)
                            {
                                ulong q = unchecked((ulong)Marshal.ReadInt64(IntPtr.Add(sva, j * 8)));
                                if (!IsResidentLeaf(q) || ProtFromPte(q) != p) break;
                                count++;
                            }
                            size = (ulong)count * SLOT_SIZE;
                            protect = p;
                            state = MEM_COMMIT;
                            return true;
                        }
                        // Non-resident page: a zero PTE (untouched demand-zero page inside a
                        // committed VAD) or a demand-zero / paged-out / prototype PTE. VirtualQueryEx
                        // reports MEM_COMMIT here; a raw present-bit test wrongly called these pages
                        // free, which broke validation of uninitialized objects and would misreport
                        // untouched game data. They are reported committed/read-only (a Read() of a
                        // non-resident page simply fails; it is never dereferenced).
                        for (int j = idx + 1; j < 512; j++)
                        {
                            ulong q = unchecked((ulong)Marshal.ReadInt64(IntPtr.Add(sva, j * 8)));
                            if (IsResidentLeaf(q)) break;
                            count++;
                        }
                        size = (ulong)count * SLOT_SIZE;
                        protect = Native.PAGE_READONLY;
                        state = MEM_COMMIT;
                        return true;
                    }
                    finally
                    {
                        ReleaseSlot(sva, spa, sorig);
                    }
                }
                catch { }
                return true;
            }
        }

        /// <summary>Leaf PTE points at a resident physical frame: present (bit 0) or transition (bit 11 set, prototype bit 10 clear).</summary>
        private static bool IsResidentLeaf(ulong pte)
        {
            if ((pte & 1) != 0) return true;
            return (pte & 0x800UL) != 0 && (pte & 0x400UL) == 0;
        }

        private static uint ProtFromPte(ulong pte)
        {
            bool rw = (pte & 2) != 0;
            bool exec = (pte & 0x8000000000000000UL) == 0;
            if (exec) return rw ? Native.PAGE_EXECUTE_READWRITE : Native.PAGE_EXECUTE_READ;
            return rw ? Native.PAGE_READWRITE : Native.PAGE_READONLY;
        }

        // ------------------------------------------------------------------
        // Process discovery (ActiveProcessLinks walk)
        // ------------------------------------------------------------------

        private static bool IsPoolPointer(ulong p)
        {
            return p >= 0xFFFF800000000000UL && p < 0xFFFFF00000000000UL && (p & 7) == 0;
        }

        private string ReadAnsiZ(ulong addr, int max)
        {
            byte[] b = new byte[(max + 3) & ~3];
            for (int i = 0; i < b.Length; i += 4)
            {
                uint v;
                if (!KRead32(addr + (ulong)i, out v)) return "";
                b[i] = (byte)v; b[i + 1] = (byte)(v >> 8); b[i + 2] = (byte)(v >> 16); b[i + 3] = (byte)(v >> 24);
            }
            int len = 0;
            while (len < max && b[len] != 0) len++;
            return Encoding.ASCII.GetString(b, 0, len);
        }

        /// <summary>Find a live process by image name (e.g. "crossfire.exe") or by PID.</summary>
        public bool FindProcess(string name, int pid, out KernelProcess found)
        {
            found = null;
            if (!_open) { LastError = "KernelRw not open"; return false; }
            lock (_lock)
            {
                ulong sysPtr;
                if (!KRead64(_kbase + PS_INITIAL_SYSTEM_PROCESS_RVA, out sysPtr) || !IsPoolPointer(sysPtr)) { LastError = "bad PsInitialSystemProcess"; return false; }
                ulong sysPid;
                if (!KRead64(sysPtr + OFF_PID, out sysPid) || sysPid != 4) { LastError = "System EPROCESS validation failed"; return false; }
                ulong listHead = _kbase + ACTIVE_PROCESS_HEAD_RVA;
                ulong node = sysPtr;
                for (int guard = 0; guard < 4096; guard++)
                {
                    if (!IsPoolPointer(node)) { LastError = "ActiveProcessLinks walk hit a non-pool pointer"; return false; }
                    ulong p;
                    if (!KRead64(node + OFF_PID, out p)) { LastError = "pid read failed"; return false; }
                    string nm = name != null ? ReadAnsiZ(node + OFF_NAME, 15) : "";
                    if ((name == null || string.Equals(nm, name, StringComparison.OrdinalIgnoreCase)) && (pid == 0 || p == (ulong)pid))
                    {
                        ulong dtb;
                        if (!KRead64(node + OFF_DTB, out dtb)) { LastError = "dtb read failed"; return false; }
                        KernelProcess kp = new KernelProcess();
                        kp.Eprocess = node;
                        kp.Pid = (int)p;
                        kp.Dtb = dtb;
                        kp.Name = nm;
                        found = kp;
                        return true;
                    }
                    ulong flink;
                    if (!KRead64(node + OFF_LINKS, out flink)) { LastError = "flink read failed"; return false; }
                    if (flink == listHead || flink == sysPtr + (ulong)OFF_LINKS) break;
                    if (!IsPoolPointer(flink) || (flink & 7) != 0) { LastError = "bad ActiveProcessLinks flink 0x" + flink.ToString("X"); return false; }
                    node = unchecked(flink - (ulong)OFF_LINKS);
                }
                LastError = "process not found (name=" + (name ?? "<any>") + " pid=" + pid + ")";
                return false;
            }
        }

        /// <summary>Read and validate EPROCESS.Peb against the kernel's own view for our process.</summary>
        public bool ValidatePebOffset(out ulong selfPeb)
        {
            selfPeb = 0;
            try
            {
                int myPid = System.Diagnostics.Process.GetCurrentProcess().Id;
                KernelProcess me;
                if (!FindProcess(null, myPid, out me)) return false;
                ulong fromEp;
                if (!KRead64(me.Eprocess + OFF_PEB, out fromEp)) return false;
                Native.PROCESS_BASIC_INFORMATION pbi = new Native.PROCESS_BASIC_INFORMATION();
                int retLen;
                int status = Native.NtQueryInformationProcess(new IntPtr(-1), 0, ref pbi, Marshal.SizeOf(typeof(Native.PROCESS_BASIC_INFORMATION)), out retLen);
                if (status != 0) return false;
                ulong real = unchecked((ulong)pbi.PebBaseAddress.ToInt64());
                selfPeb = real;
                return real != 0 && real == fromEp;
            }
            catch { return false; }
        }

        private static ulong FindNtoskrnlBase()
        {
            try
            {
                uint needed;
                EnumDeviceDrivers(null, 0, out needed);
                int n = (int)(needed / (uint)IntPtr.Size) + 16;
                IntPtr[] bases = new IntPtr[n];
                if (!EnumDeviceDrivers(bases, (uint)(n * IntPtr.Size), out needed)) return 0;
                int cnt = (int)(needed / (uint)IntPtr.Size);
                StringBuilder nm = new StringBuilder(260);
                for (int i = 0; i < cnt && i < 32; i++)
                {
                    nm.Length = 0;
                    GetDeviceDriverBaseNameW(bases[i], nm, nm.Capacity);
                    string s = nm.ToString().ToLowerInvariant();
                    if (s.Contains("ntoskrnl") || s.Contains("ntkrnl")) return unchecked((ulong)bases[i].ToInt64());
                }
            }
            catch { }
            return 0;
        }
    }
}
