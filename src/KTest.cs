using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace CFESP
{
    /// <summary>
    /// Safe end-to-end self-test of the kernel backend (KernelRw + ProcessMemory kernel mode).
    /// Uses only our own process and a throwaway hidden cmd.exe child; never touches the game.
    /// Writes ktest.log next to the exe.
    /// </summary>
    internal static class KTest
    {
        private static readonly StringBuilder Report = new StringBuilder();
        private static FileStream _log;
        private static int _failed;

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr VirtualAlloc(IntPtr addr, UIntPtr size, uint type, uint protect);

        [DllImport("kernel32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool VirtualFree(IntPtr addr, UIntPtr size, uint type);

        private static void L(string s)
        {
            Report.AppendLine(s);
            // Crash-durable: flush every line so a bugcheck never hides where the test stopped.
            if (_log != null)
            {
                try
                {
                    byte[] b = Encoding.UTF8.GetBytes(s + "\r\n");
                    _log.Write(b, 0, b.Length);
                    _log.Flush(true);
                }
                catch { }
            }
        }

        private static void Check(string name, bool ok, string detail)
        {
            if (!ok) _failed++;
            L((ok ? "PASS  " : "FAIL  ") + name + (detail != null ? "  [" + detail + "]" : ""));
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

        public static int Run()
        {
            try
            {
                _log = new FileStream(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ktest.log"),
                    FileMode.Create, FileAccess.Write, FileShare.Read, 4096, FileOptions.WriteThrough);
            }
            catch { _log = null; }
            L("CFESP kernel backend self-test " + DateTime.Now.ToString("s") + " elevated=" + IsElevated() + " pid=" + Process.GetCurrentProcess().Id);
            try { RunInner(); }
            catch (Exception ex) { _failed++; L("EXCEPTION: " + ex); }
            L(_failed == 0 ? "KTEST PASSED" : ("KTEST FAILED (" + _failed + ")"));
            try { if (_log != null) { _log.Flush(true); _log.Dispose(); _log = null; } } catch { }
            return _failed == 0 ? 0 : 1;
        }

        private static void RunInner()
        {
            KernelRw kr = new KernelRw();
            bool open = kr.Open();
            Check("KernelRw.Open", open, open
                ? "ntoskrnl=0x" + kr.KernelBase.ToString("X") + " pteBase=0x" + kr.PteBase.ToString("X") + " maxPfn=0x" + kr.MaxPfn.ToString("X")
                : kr.LastError);
            if (!open) return;
            L("INFO  bankBase=0x" + kr.BankBase.ToString("X"));

            ulong selfPeb;
            bool pebOk = kr.ValidatePebOffset(out selfPeb);
            Check("EPROCESS.Peb (0x" + KernelRw.OFF_PEB.ToString("X") + ") matches NtQueryInformationProcess", pebOk, "peb=0x" + selfPeb.ToString("X"));

            int myPid = Process.GetCurrentProcess().Id;
            ProcessMemory self = new ProcessMemory(true);
            bool so = self.Open(myPid);
            Check("kernel ProcessMemory.Open(self pid=" + myPid + ")", so, so
                ? "dtb=0x" + self.Dtb.ToString("X") + " eprocess=0x" + self.Eprocess.ToString("X")
                : self.OpenError);
            if (!so) { kr.Dispose(); return; }

            // --- module list via EPROCESS.Peb -> PEB.Ldr in the target (kernel page-table reads)
            string selfExeName = Process.GetCurrentProcess().ProcessName + ".exe";
            List<ModuleInfo> mods = self.EnumerateModules();
            ModuleInfo selfMod = null;
            bool k32 = false, ntdll = false;
            StringBuilder nm = new StringBuilder();
            for (int i = 0; i < mods.Count; i++)
            {
                ModuleInfo m = mods[i];
                if (i < 10) { if (nm.Length > 0) nm.Append(", "); nm.Append(m.Name); }
                if (string.Equals(m.Name, selfExeName, StringComparison.OrdinalIgnoreCase)) selfMod = m;
                if (string.Equals(m.Name, "kernel32.dll", StringComparison.OrdinalIgnoreCase)) k32 = true;
                if (string.Equals(m.Name, "ntdll.dll", StringComparison.OrdinalIgnoreCase)) ntdll = true;
            }
            Check("kernel PEB module list (self)", mods.Count >= 10 && selfMod != null && k32 && ntdll,
                "count=" + mods.Count + " self=" + (selfMod != null) + " k32=" + k32 + " ntdll=" + ntdll + " first: " + nm);

            // --- multi-page read of known content in our own address space
            IntPtr buf = VirtualAlloc(IntPtr.Zero, new UIntPtr(0x3000), 0x3000, 0x04);
            if (buf == IntPtr.Zero) { Check("VirtualAlloc pattern", false, "err=" + Marshal.GetLastWin32Error()); self.Dispose(); kr.Dispose(); return; }
            ulong va = unchecked((ulong)buf.ToInt64());
            L("INFO  pattern buffer va=0x" + va.ToString("X"));
            for (int i = 0; i < 0x3000; i++) Marshal.WriteByte(buf, i, (byte)((i * 37 + 11) & 0xFF));
            const int start = 0x20, len = 0x2FD0; // crosses both page boundaries
            byte[] got = new byte[len];
            bool rok = self.Read(va + (ulong)start, got, len);
            bool match = rok;
            if (rok) for (int i = 0; i < len; i++) if (got[i] != (byte)(((start + i) * 37 + 11) & 0xFF)) { match = false; break; }
            Check("kernel Read multi-page pattern (offset 0x20, len 0x2FD0)", rok && match, "read=" + rok + " match=" + match);

            byte[] tail = new byte[0x10];
            // Last 16 bytes of the 3-page allocation (0x3000 bytes): offset 0x2FF0..0x2FFF.
            bool tailok = self.Read(va + 0x2FF0, tail, 0x10);
            bool tailMatch = tailok;
            for (int i = 0; i < 0x10 && tailMatch; i++) if (tail[i] != (byte)(((0x2FF0 + i) * 37 + 11) & 0xFF)) tailMatch = false;
            Check("kernel Read at end of last page (va+0x2FF0 len 0x10)", tailok && tailMatch, "read=" + tailok + " match=" + tailMatch);

            ulong r64;
            bool r64ok = self.TryReadU64(va + 0x100, out r64);
            bool r64match = false;
            if (r64ok)
            {
                ulong exp = 0;
                for (int i = 0; i < 8; i++) exp |= (ulong)(byte)(((0x100 + i) * 37 + 11) & 0xFF) << (8 * i);
                r64match = r64 == exp;
            }
            Check("kernel TryReadU64", r64ok && r64match, "ok=" + r64ok + " val=0x" + r64.ToString("X") + " match=" + r64match);

            // --- QueryRegion on own committed pages
            ulong qb, qs; uint qp, qst;
            bool qok = self.QueryRegion(va + 0x1234, out qb, out qs, out qp, out qst);
            Check("kernel QueryRegion own RW pages", qok && qst == 0x1000 && qp == Native.PAGE_READWRITE && qb == va + 0x1000 && qs >= 0x2000,
                qok ? "base=0x" + qb.ToString("X") + " size=0x" + qs.ToString("X") + " prot=0x" + qp.ToString("X") + " state=0x" + qst.ToString("X") : "failed");

            // --- buffers must not be corrupted by the slot mapping (reads leave the home pages intact)
            bool intact = true;
            for (int i = 0; i < 0x3000; i++) if (Marshal.ReadByte(buf, i) != (byte)((i * 37 + 11) & 0xFF)) { intact = false; break; }
            Check("own pattern buffer intact after kernel reads", intact, "intact=" + intact);

            // --- unmapped VA fails cleanly (no slot left mapped, no crash)
            byte[] probe = new byte[0x10];
            bool bad = self.Read(0x10000UL, probe, 0x10);
            bool stillOk = self.Read(va, tail, 0x10);
            Check("kernel Read of unmapped VA fails cleanly and next read works", !bad && stillOk, "unmappedRead=" + bad + " nextRead=" + stillOk);

            if (selfMod != null)
            {
                PeInfo pi = self.ReadPeInfo(selfMod.Base);
                Check("kernel ReadPeInfo(self module)", pi.SizeOfImage == selfMod.Size && pi.Sections.Count > 0 && pi.TimeDateStamp != 0,
                    "base=0x" + selfMod.Base.ToString("X") + " size=0x" + pi.SizeOfImage.ToString("X") + " sections=" + pi.Sections.Count + " ts=0x" + pi.TimeDateStamp.ToString("X"));
            }

            // --- page-table image finder (fallback for loader entries on non-resident pages)
            {
                Stopwatch swf = Stopwatch.StartNew();
                ModuleInfo nt = null;
                for (int i = 0; i < mods.Count; i++)
                    if (string.Equals(mods[i].Name, "ntdll.dll", StringComparison.OrdinalIgnoreCase)) nt = mods[i];
                ModuleInfo nf = self.FindImageByExportName("ntdll.dll", 0x7F0000000000UL, 0x800000000000UL);
                swf.Stop();
                L("INFO image find " + swf.ElapsedMilliseconds + " ms");
                Check("page-table image finder finds ntdll.dll",
                    nf != null && nt != null && nf.Base == nt.Base && nf.Size == nt.Size,
                    (nf != null ? "found=0x" + nf.Base.ToString("X") + "+0x" + nf.Size.ToString("X") : "not found")
                    + " expected=" + (nt != null ? "0x" + nt.Base.ToString("X") + "+0x" + nt.Size.ToString("X") : "-")
                    + " ms=" + swf.ElapsedMilliseconds);
            }

            // --- cross-process: hidden throwaway cmd.exe child
            Process child = null;
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo("cmd.exe", "/c timeout /t 25 /nobreak >nul");
                psi.CreateNoWindow = true;
                psi.UseShellExecute = false;
                psi.WindowStyle = ProcessWindowStyle.Hidden;
                child = Process.Start(psi);
            }
            catch (Exception ex) { L("spawn child exception: " + ex.Message); }
            if (child == null)
            {
                Check("spawn cmd.exe child", false, "Process.Start failed");
            }
            else
            {
                try
                {
                    Thread.Sleep(1000);
                    int cpid = child.Id;
                    ProcessMemory cm = new ProcessMemory(true);
                    bool co = cm.Open(cpid);
                    Check("kernel ProcessMemory.Open(child cmd.exe pid=" + cpid + ")", co, co
                        ? "dtb=0x" + cm.Dtb.ToString("X") + " eprocess=0x" + cm.Eprocess.ToString("X") : cm.OpenError);
                    if (co)
                    {
                        List<ModuleInfo> cmods = cm.EnumerateModules();
                        ModuleInfo cexe = null;
                        for (int i = 0; i < cmods.Count; i++)
                            if (string.Equals(cmods[i].Name, "cmd.exe", StringComparison.OrdinalIgnoreCase)) cexe = cmods[i];
                        Check("kernel PEB module list (child)", cmods.Count >= 5 && cexe != null,
                            "count=" + cmods.Count + " exe=" + (cexe != null ? "0x" + cexe.Base.ToString("X") : "-"));

                        ProcessMemory um = new ProcessMemory();
                        bool uo = um.Open(cpid);
                        if (cexe != null && uo)
                        {
                            byte[] a = new byte[0x200], b = new byte[0x200];
                            bool ka = cm.Read(cexe.Base, a, 0x200);
                            bool ub = um.Read(cexe.Base, b, 0x200);
                            bool same = ka && ub;
                            if (same) for (int i = 0; i < 0x200; i++) if (a[i] != b[i]) { same = false; break; }
                            Check("child cmd.exe header: kernel read == ReadProcessMemory (0x200 bytes)", same && a[0] == (byte)'M' && a[1] == (byte)'Z',
                                "kernel=" + ka + " usermode=" + ub + " same=" + same + " head=" + BitConverter.ToString(a, 0, 8));

                            ulong qb2, qs2; uint qp2, qst2;
                            bool q2 = cm.QueryRegion(cexe.Base, out qb2, out qs2, out qp2, out qst2);
                            Check("child QueryRegion(module base)", q2 && qst2 == 0x1000 && qb2 <= cexe.Base && qb2 + qs2 > cexe.Base,
                                q2 ? "base=0x" + qb2.ToString("X") + " size=0x" + qs2.ToString("X") + " prot=0x" + qp2.ToString("X") : "failed");

                            // Compare a larger code/read-only chunk (covers region stepping + 4MB-chunk path).
                            ulong rbase, rsize; uint rprot, rstate;
                            if (cm.QueryRegion(cexe.Base, out rbase, out rsize, out rprot, out rstate) && rsize >= 0x1000)
                            {
                                int clen = (int)Math.Min(rsize, 0x8000UL);
                                byte[] ca = new byte[clen], cb = new byte[clen];
                                bool cka = cm.Read(rbase, ca, clen);
                                bool ckb = um.Read(rbase, cb, clen);
                                bool csame = cka && ckb;
                                if (csame) for (int i = 0; i < clen; i++) if (ca[i] != cb[i]) { csame = false; break; }
                                Check("child " + clen + " bytes at region base: kernel == usermode", csame, "kernel=" + cka + " usermode=" + ckb + " same=" + csame);
                            }
                        }
                        else
                        {
                            Check("usermode cross-check available", false, "exe=" + (cexe != null) + " usermodeOpen=" + uo + " " + um.OpenError);
                        }
                        um.Dispose();
                        cm.Dispose();
                    }
                }
                finally
                {
                    try { if (!child.HasExited) child.Kill(); } catch { }
                    try { child.Dispose(); } catch { }
                }
            }

            self.Dispose();
            kr.Dispose();
        }
    }
}
