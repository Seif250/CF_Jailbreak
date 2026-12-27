using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace CFESP
{
    /// <summary>
    /// Offline physical-memory reader / self-test built on the signed ThrottleStop driver
    /// (device \\.\ThrottleStop, admin). Nothing here touches crossfire.exe.
    ///
    /// SAFETY: physical ranges come from the registry resource map
    /// (HKLM\HARDWARE\RESOURCEMAP\System Resources\Physical Memory\.Translated) and only
    /// single 4 KiB pages strictly inside those RAM ranges are ever mapped, one at a time.
    /// The earlier BSOD (PFN_LIST_CORRUPT) was caused by mapping large chunks / addresses
    /// outside the valid RAM ranges; that code path is gone.
    ///
    /// Tests:
    ///  1) parse + log valid physical RAM ranges, sanity-check total
    ///  2) open device, map/read/unmap sample 4 KiB pages inside each range
    ///  3) repeated map/unmap loop (detect mapping-table slot leaks)
    ///  4) scan RAM for our own EPROCESS ImageFileName, derive the EPROCESS offset by
    ///     checking which candidate DTB maps a marker page back to us
    ///  5) find explorer.exe's EPROCESS with the same offset and sanity-check its DTB
    /// </summary>
    internal static class PhysScan
    {
        private const uint GENERIC_READ = 0x80000000;
        private const uint GENERIC_WRITE = 0x40000000;
        private const uint OPEN_EXISTING = 3;
        private const uint FILE_ATTRIBUTE_NORMAL = 0x80;

        private const uint IOCTL_READ_PHYS = 0x80006498;
        private const uint IOCTL_MAP_PHYS = 0x8000645C;
        private const uint IOCTL_UNMAP_PHYS = 0x80006460;

        private const ulong PAGE = 0x1000UL;
        private const ulong PFN_MASK = 0x000FFFFFFFFFF000UL;

        private const uint MEM_COMMIT = 0x1000;
        private const uint MEM_RESERVE = 0x2000;
        private const uint PAGE_READWRITE = 0x04;

        private struct Range
        {
            public ulong Start;
            public ulong End; // exclusive, page aligned
            public ulong Len { get { return End - Start; } }
        }

        private static StreamWriter _log;
        private static IntPtr _dev = new IntPtr(-1);
        private static Range[] _ranges;
        private static ulong _totalRamBytes;

        // discovered EPROCESS layout info
        private static int _imageNameOffset = -1;
        private static ulong _selfDtb;
        private static ulong _selfEprocess;

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr CreateFileW(string n, uint access, uint share, IntPtr sa, uint cd, uint flags, IntPtr tmpl);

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

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        private static extern int RegOpenKeyExW(IntPtr hKey, string subKey, uint options, int samDesired, out IntPtr result);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        private static extern int RegQueryValueExW(IntPtr hKey, string valueName, IntPtr reserved, out uint type, byte[] data, ref uint dataSize);

        [DllImport("advapi32.dll")]
        private static extern int RegCloseKey(IntPtr hKey);

        [StructLayout(LayoutKind.Sequential)]
        private struct MEMORYSTATUSEX
        {
            public uint dwLength;
            public uint dwMemoryLoad;
            public ulong ullTotalPhys;
            public ulong ullAvailPhys;
            public ulong ullTotalPageFile;
            public ulong ullAvailPageFile;
            public ulong ullTotalVirtual;
            public ulong ullAvailVirtual;
            public ulong ullAvailExtendedVirtual;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

        private static void L(string s)
        {
            try { _log.WriteLine(DateTime.Now.ToString("HH:mm:ss.fff") + " " + s); _log.Flush(); } catch { }
        }

        private static int Main(string[] args)
        {
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            try { _log = new StreamWriter(Path.Combine(baseDir, "physscan.log"), false, new UTF8Encoding(false)); _log.AutoFlush = true; } catch { return 1; }
            try { Run(args); }
            catch (Exception ex) { L("EXCEPTION: " + ex); }
            finally
            {
                if (_dev != new IntPtr(-1) && _dev != IntPtr.Zero) CloseHandle(_dev);
                try { _log.Dispose(); } catch { }
            }
            return 0;
        }

        private static void Run(string[] args)
        {
            L("physscan(safe) start elevated=" + IsElevated() + " pid=" + Process.GetCurrentProcess().Id);

            MEMORYSTATUSEX ms = new MEMORYSTATUSEX();
            ms.dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX));
            GlobalMemoryStatusEx(ref ms);
            L("OS totalPhys=0x" + ms.ullTotalPhys.ToString("X") + " (" + (ms.ullTotalPhys / (1024 * 1024)) + " MB) availPhys=0x" + ms.ullAvailPhys.ToString("X"));

            if (!LoadRanges())
            {
                L("FATAL: could not read physical RAM ranges from registry; aborting (will not guess addresses)");
                return;
            }

            _dev = CreateFileW("\\\\.\\ThrottleStop", GENERIC_READ | GENERIC_WRITE, 0, IntPtr.Zero, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, IntPtr.Zero);
            int oerr = Marshal.GetLastWin32Error();
            L("CreateFile(\\\\.\\ThrottleStop) handle=0x" + _dev.ToInt64().ToString("X") + " err=" + oerr);
            if (_dev == new IntPtr(-1) || _dev == IntPtr.Zero) return;

            // marker page in our own address space (page aligned via VirtualAlloc)
            string marker = "CFESP-PHYS-MARKER-" + Guid.NewGuid().ToString("N");
            byte[] markerBytes = Encoding.ASCII.GetBytes(marker);
            IntPtr markerPtr = VirtualAlloc(IntPtr.Zero, new UIntPtr(PAGE), MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
            if (markerPtr == IntPtr.Zero) { L("FATAL: VirtualAlloc marker failed"); return; }
            for (int i = 0; i < (int)PAGE; i++) Marshal.WriteByte(markerPtr, i, 0);
            Marshal.Copy(markerBytes, 0, markerPtr, markerBytes.Length);
            ulong markerAddr = unchecked((ulong)markerPtr.ToInt64());
            _markerAddr = markerAddr;
            L("marker VA=0x" + markerAddr.ToString("X") + " value=" + marker);

            if (!SafeMapProbe()) return;

            if (!argsContain(args, "--probe-only"))
            {
                string selfName = Path.GetFileName(Process.GetCurrentProcess().MainModule.FileName);
                L("self exe name = " + selfName);
                string selfNeedle = selfName + "\0";

                // Pass 1: find our own EPROCESS in the low (<4 GiB) ranges. If not found,
                // scan the high range too. Stop as soon as the marker validates.
                if (!FindSelfImageOffset(selfNeedle, markerBytes, false))
                {
                    L("self not found in low RAM, scanning high range...");
                    if (!FindSelfImageOffset(selfNeedle, markerBytes, true))
                    {
                        L("FAILED: could not locate self EPROCESS");
                        return;
                    }
                }

                // Pass 2: confirm the same ImageFileName offset with explorer.exe
                VerifyProcess("explorer.exe");
            }

            L("physscan done");
            try { VirtualFree(markerPtr, UIntPtr.Zero, 0x8000); } catch { }
        }

        private static bool argsContain(string[] args, string flag)
        {
            for (int i = 0; i < args.Length; i++) if (args[i] == flag) return true;
            return false;
        }

        private static bool IsElevated()
        {
            try
            {
                using (System.Security.Principal.WindowsIdentity id = System.Security.Principal.WindowsIdentity.GetCurrent())
                    return new System.Security.Principal.WindowsPrincipal(id).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
            }
            catch { return false; }
        }

        // ---------- registry physical memory ranges ----------

        private static bool LoadRanges()
        {
            IntPtr hKey;
            int st = RegOpenKeyExW(new IntPtr(unchecked((int)0x80000002)), "HARDWARE\\RESOURCEMAP\\System Resources\\Physical Memory", 0, 0x20019 /* KEY_READ */, out hKey);
            if (st != 0) { L("RegOpenKeyEx failed status=" + st); return false; }
            try
            {
                uint type;
                uint size = 0;
                st = RegQueryValueExW(hKey, ".Translated", IntPtr.Zero, out type, null, ref size);
                if (st != 0 && st != 234) { L("RegQueryValueEx(size) failed status=" + st); return false; }
                L("registry .Translated type=" + type + " (REG_RESOURCE_LIST=8) size=" + size);
                byte[] buf = new byte[size];
                st = RegQueryValueExW(hKey, ".Translated", IntPtr.Zero, out type, buf, ref size);
                if (st != 0) { L("RegQueryValueEx(data) failed status=" + st); return false; }
                return ParseResourceList(buf, (int)size);
            }
            finally { RegCloseKey(hKey); }
        }

        private static bool ParseResourceList(byte[] b, int len)
        {
            if (len < 20) { L("resource list too short"); return false; }
            uint fullCount = BitConverter.ToUInt32(b, 0);
            int off = 4;
            List<Range> list = new List<Range>();
            for (uint f = 0; f < fullCount; f++)
            {
                if (off + 16 > len) { L("resource list truncated (full descriptor)"); break; }
                // INTERFACE_TYPE InterfaceType (4), ULONG BusNumber (4)
                off += 8;
                // CM_PARTIAL_RESOURCE_LIST: Version(2), Revision(2), Count(4)
                uint count = BitConverter.ToUInt32(b, off + 4);
                off += 8;
                for (uint i = 0; i < count; i++)
                {
                    if (off + 20 > len) { L("resource list truncated (partial descriptor)"); break; }
                    byte dtype = b[off];
                    ushort flags = BitConverter.ToUInt16(b, off + 2);
                    ulong start = BitConverter.ToUInt64(b, off + 4);
                    uint rawLen = BitConverter.ToUInt32(b, off + 12);
                    off += 20;

                    ulong plen = 0;
                    if (dtype == 3) // CmResourceTypeMemory
                    {
                        plen = rawLen;
                    }
                    else if (dtype == 7) // CmResourceTypeMemoryLarge
                    {
                        // flags encode how the width-limited length field is scaled
                        if ((flags & 0x0600) == 0x0200) plen = (ulong)rawLen << 8;   // LARGE_40: 256-byte units
                        else if ((flags & 0x0600) == 0x0400) plen = (ulong)rawLen << 16; // LARGE_48: 64 KiB units
                        else if ((flags & 0x0800) != 0) plen = (ulong)rawLen << 32;  // LARGE_64
                        else plen = rawLen;
                    }
                    else continue;

                    if (plen < PAGE) continue;
                    ulong s = start & ~(PAGE - 1);
                    ulong e = (start + plen) & ~(PAGE - 1);
                    if (e <= s) continue;

                    Range r = new Range();
                    r.Start = s;
                    r.End = e;
                    list.Add(r);
                    L("  RAM range: 0x" + s.ToString("X") + " .. 0x" + e.ToString("X") + " len=0x" + (e - s).ToString("X") + " (" + ((e - s) / (1024 * 1024)) + " MB) [type=" + dtype + " flags=0x" + flags.ToString("X") + " rawStart=0x" + start.ToString("X") + " rawLen=0x" + rawLen.ToString("X") + "]");
                }
            }
            _ranges = list.ToArray();
            _totalRamBytes = 0;
            for (int i = 0; i < _ranges.Length; i++) _totalRamBytes += _ranges[i].Len;
            MEMORYSTATUSEX ms = new MEMORYSTATUSEX();
            ms.dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX));
            GlobalMemoryStatusEx(ref ms);
            L("parsed ranges=" + _ranges.Length + " total=0x" + _totalRamBytes.ToString("X") + " (" + (_totalRamBytes / (1024 * 1024)) + " MB), OS totalPhys=" + (ms.ullTotalPhys / (1024 * 1024)) + " MB, delta=" + ((long)_totalRamBytes - (long)ms.ullTotalPhys) + " bytes");
            if (_ranges.Length == 0) return false;
            if (_totalRamBytes > 0x10000000000UL) { L("FATAL: implausible total RAM size"); return false; }
            return true;
        }

        private static bool InRam(ulong pa)
        {
            for (int i = 0; i < _ranges.Length; i++)
                if (pa >= _ranges[i].Start && pa < _ranges[i].End) return true;
            return false;
        }

        // ---------- raw physical reads (8 bytes via IOCTL, no mapping) ----------

        private static bool ReadPhys(ulong pa, int size, out ulong value)
        {
            value = 0;
            IntPtr inb = Marshal.AllocHGlobal(8);
            IntPtr outb = Marshal.AllocHGlobal(8);
            try
            {
                Marshal.WriteInt64(inb, 0, unchecked((long)pa));
                for (int i = 0; i < 8; i++) Marshal.WriteByte(outb, i, 0);
                int br;
                bool ok = DeviceIoControl(_dev, IOCTL_READ_PHYS, inb, 8, outb, size, out br, IntPtr.Zero);
                if (!ok) return false;
                if (size == 1) value = (ulong)Marshal.ReadByte(outb, 0);
                else if (size == 2) value = (ulong)Marshal.ReadInt16(outb, 0);
                else if (size == 4) value = unchecked((uint)Marshal.ReadInt32(outb, 0));
                else value = unchecked((ulong)Marshal.ReadInt64(outb, 0));
                return true;
            }
            finally { Marshal.FreeHGlobal(inb); Marshal.FreeHGlobal(outb); }
        }

        private static ulong ReadPhysQ(ulong pa)
        {
            ulong v;
            if (!ReadPhys(pa, 8, out v)) return 0;
            return v;
        }

        private static bool ReadPhysBytes(ulong pa, byte[] dst, int count)
        {
            int off = 0;
            while (off < count)
            {
                ulong v;
                if (!ReadPhys(pa + (ulong)off, 8, out v)) return false;
                byte[] tmp = BitConverter.GetBytes(v);
                int n = Math.Min(8, count - off);
                Array.Copy(tmp, 0, dst, off, n);
                off += 8;
            }
            return true;
        }

        // ---------- page mapping (single 4 KiB pages inside RAM ranges only) ----------

        private static bool MapPage(ulong pa, out IntPtr va)
        {
            va = IntPtr.Zero;
            if ((pa & (PAGE - 1)) != 0 || !InRam(pa) || !InRam(pa + PAGE - 1)) return false;
            IntPtr inb = Marshal.AllocHGlobal(16);
            IntPtr outb = Marshal.AllocHGlobal(8);
            try
            {
                for (int i = 0; i < 16; i++) Marshal.WriteByte(inb, i, 0);
                for (int i = 0; i < 8; i++) Marshal.WriteByte(outb, i, 0);
                Marshal.WriteInt64(inb, 0, unchecked((long)pa));
                Marshal.WriteInt32(inb, 8, (int)PAGE);
                int br;
                bool ok = DeviceIoControl(_dev, IOCTL_MAP_PHYS, inb, 12, outb, 8, out br, IntPtr.Zero);
                if (!ok) return false;
                ulong v = unchecked((ulong)Marshal.ReadInt64(outb, 0));
                if (v == 0 || v > 0x7FFFFFFFFFFFUL) return false;
                va = new IntPtr(unchecked((long)v));
                return true;
            }
            finally { Marshal.FreeHGlobal(inb); Marshal.FreeHGlobal(outb); }
        }

        private static bool UnmapPage(IntPtr va)
        {
            IntPtr inb = Marshal.AllocHGlobal(8);
            try
            {
                Marshal.WriteInt64(inb, 0, unchecked((long)va.ToInt64()));
                int br;
                return DeviceIoControl(_dev, IOCTL_UNMAP_PHYS, inb, 8, IntPtr.Zero, 0, out br, IntPtr.Zero);
            }
            finally { Marshal.FreeHGlobal(inb); }
        }

        private static unsafe string HexFromPtr(IntPtr va, int n)
        {
            StringBuilder sb = new StringBuilder();
            byte* p = (byte*)va.ToPointer();
            for (int i = 0; i < n; i++) sb.Append(p[i].ToString("X2"));
            return sb.ToString();
        }

        // ---------- safe mapping probes ----------

        private static bool SafeMapProbe()
        {
            L("--- SafeMapProbe: sample one 4 KiB page per range (and midpoint) ---");
            ulong[] pages = new ulong[] { 0x1000, 0x100000, 0x200000, 0x1000000 };
            for (int i = 0; i < pages.Length; i++)
            {
                if (!InRam(pages[i])) continue;
                IntPtr va;
                bool ok = MapPage(pages[i], out va);
                if (!ok) { L("  page 0x" + pages[i].ToString("X") + ": MAP FAILED (err=" + Marshal.GetLastWin32Error() + ")"); continue; }
                string head = HexFromPtr(va, 16);
                bool uok = UnmapPage(va);
                L("  page 0x" + pages[i].ToString("X") + ": map OK va=0x" + va.ToInt64().ToString("X") + " head=" + head + " unmap=" + (uok ? "OK" : "FAILED"));
                if (!uok) { L("FATAL: unmap failed; stopping"); return false; }
            }
            for (int r = 0; r < _ranges.Length; r++)
            {
                Range rg = _ranges[r];
                ulong mid = (rg.Start + (rg.Len / 2)) & ~(PAGE - 1);
                ulong last = rg.End - PAGE;
                ulong[] samples = new ulong[] { rg.Start, mid, last };
                for (int k = 0; k < samples.Length; k++)
                {
                    ulong pa = samples[k];
                    IntPtr va;
                    bool ok = MapPage(pa, out va);
                    if (!ok) { L("  range[" + r + "] pa=0x" + pa.ToString("X") + ": MAP FAILED (err=" + Marshal.GetLastWin32Error() + ")"); continue; }
                    string head = HexFromPtr(va, 16);
                    bool uok = UnmapPage(va);
                    L("  range[" + r + "] pa=0x" + pa.ToString("X") + ": map OK head=" + head + " unmap=" + (uok ? "OK" : "FAILED"));
                    if (!uok) { L("FATAL: unmap failed; stopping"); return false; }
                }
            }

            L("--- repeated map/unmap loop on page 0x100000 (check for slot/VA leaks, 270 iterations) ---");
            int okCount = 0, failCount = 0;
            for (int i = 0; i < 270; i++)
            {
                IntPtr va;
                if (!MapPage(0x100000, out va)) { failCount++; if (failCount <= 3) L("  iter " + i + ": map failed err=" + Marshal.GetLastWin32Error()); continue; }
                byte b = Marshal.ReadByte(va, 0);
                bool uok = UnmapPage(va);
                if (!uok) { L("FATAL: unmap failed at iter " + i + "; aborting"); return false; }
                okCount++;
            }
            L("  loop done: map+unmap ok=" + okCount + " mapFailed=" + failCount);
            if (failCount > 0) { L("WARNING: some maps failed during loop; scanner may skip pages"); }
            return okCount > 0;
        }

        // ---------- page table walk (uses 8-byte physical reads only) ----------

        private static bool Translate(ulong dtb, ulong va, out ulong pa)
        {
            pa = 0;
            if ((dtb & 0xFFF) != 0 || !InRam(dtb)) return false;
            ulong pml4e = ReadPhysQ(dtb + ((va >> 39) & 0x1FFUL) * 8);
            if ((pml4e & 1) == 0) return false;
            ulong pdptBase = pml4e & PFN_MASK;
            if (!InRam(pdptBase)) return false;
            ulong pdpte = ReadPhysQ(pdptBase + ((va >> 30) & 0x1FFUL) * 8);
            if ((pdpte & 1) == 0) return false;
            if ((pdpte & 0x80) != 0) // 1 GiB page
            {
                pa = (pdpte & 0x000FFFFFC0000000UL) + (va & 0x3FFFFFFFUL);
                return true;
            }
            ulong pdBase = pdpte & PFN_MASK;
            if (!InRam(pdBase)) return false;
            ulong pde = ReadPhysQ(pdBase + ((va >> 21) & 0x1FFUL) * 8);
            if ((pde & 1) == 0) return false;
            if ((pde & 0x80) != 0) // 2 MiB page
            {
                pa = (pde & 0x000FFFFFFFE00000UL) + (va & 0x1FFFFFUL);
                return true;
            }
            ulong ptBase = pde & PFN_MASK;
            if (!InRam(ptBase)) return false;
            ulong pte = ReadPhysQ(ptBase + ((va >> 12) & 0x1FFUL) * 8);
            if ((pte & 1) == 0) return false;
            pa = (pte & PFN_MASK) + (va & 0xFFFUL);
            return true;
        }

        // ---------- physical page scanning ----------

        private delegate bool HitHandler(ulong pa);

        // Scans [start,end) page by page: map 4 KiB, search, unmap. Stops early when handler
        // returns true. Returns the matched PA (or 0) if stopped early.
        private static unsafe bool ScanRangeForPattern(Range rg, byte[] pat, HitHandler handler, string label, out ulong matchedPa)
        {
            matchedPa = 0;
            int plen = pat.Length;
            byte p0 = pat[0];
            Stopwatch sw = Stopwatch.StartNew();
            long pages = 0, mapFail = 0;
            for (ulong pa = rg.Start; pa < rg.End; pa += PAGE)
            {
                IntPtr va;
                if (!MapPage(pa, out va)) { mapFail++; continue; }
                byte* p = (byte*)va.ToPointer();
                int hitOff = -1;
                int last = (int)PAGE - plen;
                for (int i = 0; i <= last; i++)
                {
                    if (p[i] != p0) continue;
                    int j = 1;
                    while (j < plen && p[i + j] == pat[j]) j++;
                    if (j == plen) { hitOff = i; break; }
                }
                if (hitOff >= 0)
                {
                    ulong hitPa = pa + (ulong)hitOff;
                    // copy nothing: handler only uses physical reads, not this mapping
                    bool uok = UnmapPage(va);
                    if (!uok) { L("FATAL: unmap failed at pa=0x" + pa.ToString("X") + "; aborting scan"); return false; }
                    L("  [" + label + "] pattern hit at PA=0x" + hitPa.ToString("X") + " (page 0x" + pa.ToString("X") + ")");
                    if (handler(hitPa)) { matchedPa = hitPa; sw.Stop(); L("  [" + label + "] matched, scanned " + pages + " pages in " + sw.ElapsedMilliseconds + " ms, mapFail=" + mapFail); return true; }
                    pages++;
                    continue;
                }
                bool umok = UnmapPage(va);
                if (!umok) { L("FATAL: unmap failed at pa=0x" + pa.ToString("X") + "; aborting scan"); return false; }
                pages++;
                if ((pages & 0x3FFF) == 0)
                    L("  [" + label + "] progress: " + pages + " pages scanned, current pa=0x" + pa.ToString("X") + ", mapFail=" + mapFail + ", elapsed=" + sw.ElapsedMilliseconds + " ms");
            }
            sw.Stop();
            L("  [" + label + "] range done: pages=" + pages + " mapFail=" + mapFail + " elapsed=" + sw.ElapsedMilliseconds + " ms");
            return false;
        }

        private static bool ScanRangesForPattern(bool highRange, byte[] pat, HitHandler handler, string label, out ulong matchedPa)
        {
            matchedPa = 0;
            for (int r = 0; r < _ranges.Length; r++)
            {
                Range rg = _ranges[r];
                bool isHigh = rg.Start >= 0x100000000UL;
                if (isHigh != highRange) continue;
                L("scanning range 0x" + rg.Start.ToString("X") + "..0x" + rg.End.ToString("X") + " (" + (rg.Len / (1024 * 1024)) + " MB) for '" + label + "'...");
                if (ScanRangeForPattern(rg, pat, handler, label, out matchedPa)) return true;
            }
            return false;
        }

        // ---------- EPROCESS discovery ----------

        private static bool SelfHitHandler(ulong A, byte[] expected24)
        {
            for (int e = 8; e <= 0x1000; e += 8)
            {
                if (A < (ulong)e + 0x30) continue;
                ulong B = A - (ulong)e;
                ulong dtb = ReadPhysQ(B + 0x28);
                if ((dtb & 0xFFF) != 0 || !InRam(dtb)) continue;
                ulong mpa;
                if (!Translate(dtb, _markerAddr, out mpa)) continue;
                byte[] got = new byte[24];
                if (!ReadPhysBytes(mpa, got, 24)) continue;
                bool eq = true;
                for (int i = 0; i < 24; i++) if (got[i] != expected24[i]) { eq = false; break; }
                if (!eq) continue;
                _imageNameOffset = e;
                _selfDtb = dtb;
                _selfEprocess = B;
                L("  *** SELF MATCH: ImageFileName PA=0x" + A.ToString("X") + " => ImageFileName offset E=0x" + e.ToString("X") + " EPROCESS=0x" + B.ToString("X") + " DTB=0x" + dtb.ToString("X") + " markerPA=0x" + mpa.ToString("X"));
                return true;
            }
            return false;
        }

        private static ulong _markerAddr;

        private static bool FindSelfImageOffset(string needle, byte[] markerBytes, bool high)
        {
            byte[] pat = Encoding.ASCII.GetBytes(needle);
            byte[] expected = new byte[24];
            Array.Copy(markerBytes, 0, expected, 0, 24);
            HitHandler h = delegate(ulong hitPa) { return SelfHitHandler(hitPa, expected); };
            ulong mpa;
            bool found = ScanRangesForPattern(high ? true : false, pat, h, "self:" + needle.TrimEnd('\0'), out mpa);
            if (found)
                L("found self EPROCESS; markerVA=0x" + _markerAddr.ToString("X"));
            return found;
        }

        private static bool VerifyProcess(string imageName)
        {
            if (_imageNameOffset <= 0) return false;
            byte[] pat = Encoding.ASCII.GetBytes(imageName + "\0");
            ulong foundB = 0, foundDtb = 0, foundA = 0;
            HitHandler h = delegate(ulong A)
            {
                if (A < (ulong)_imageNameOffset + 0x30) return false;
                ulong B = A - (ulong)_imageNameOffset;
                ulong dtb = ReadPhysQ(B + 0x28);
                if ((dtb & 0xFFF) != 0 || !InRam(dtb) || dtb == _selfDtb) return false;
                // sanity: DTB page must contain a plausible user PML4 (>=2 present entries with valid PFNs)
                int present = 0;
                for (int i = 0; i < 256; i++)
                {
                    ulong e = ReadPhysQ(dtb + (ulong)i * 8);
                    if ((e & 1) == 0) continue;
                    ulong pfn = e & PFN_MASK;
                    if (pfn == 0 || !InRam(pfn)) return false;
                    present++;
                }
                if (present < 2) return false;
                foundB = B; foundDtb = dtb; foundA = A;
                L("  '" + imageName + "' candidate: ImageFileName PA=0x" + A.ToString("X") + " EPROCESS=0x" + B.ToString("X") + " DTB=0x" + dtb.ToString("X") + " presentUserPML4Es=" + present);
                return true;
            };
            ulong mpa;
            bool ok = ScanRangesForPattern(false, pat, h, "verify:" + imageName, out mpa);
            if (!ok)
            {
                L("  '" + imageName + "' not found in low RAM; trying high range...");
                ok = ScanRangesForPattern(true, pat, h, "verify:" + imageName, out mpa);
            }
            if (ok)
                L("VERIFIED: '" + imageName + "' uses the same ImageFileName offset E=0x" + _imageNameOffset.ToString("X") + " (EPROCESS=0x" + foundB.ToString("X") + " DTB=0x" + foundDtb.ToString("X") + ")");
            else
                L("  '" + imageName + "' verify FAILED");
            return ok;
        }
    }
}
