using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace CFESP
{
    /// <summary>
    /// End-to-end test of the runtime global scanner against a synthetic "module" in a child process.
    /// The child (--scanhost) allocates one RWX region that mimics the registration idiom:
    ///   lea r8, "IClientShell.Default" ; lea rdx, [rip+global] ; call qword ptr [rax+20h]
    /// and the parent resolves it with the same Scanner/validators used on the real game.
    /// </summary>
    internal static class ScanTest
    {
        private const int RegionSize = 0x10000;
        private const uint MEM_COMMIT = 0x1000, MEM_RESERVE = 0x2000, PAGE_EXECUTE_READWRITE = 0x40;

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr VirtualAlloc(IntPtr lpAddress, UIntPtr dwSize, uint flAllocationType, uint flProtect);

        private static void W8(ulong addr, long v) { Marshal.WriteInt64(new IntPtr((long)addr), v); }
        private static void W4(ulong addr, int v) { Marshal.WriteInt32(new IntPtr((long)addr), v); }
        private static void WF(ulong addr, float v) { byte[] b = BitConverter.GetBytes(v); Marshal.Copy(b, 0, new IntPtr((long)addr), 4); }
        private static void WB(ulong addr, byte v) { Marshal.WriteByte(new IntPtr((long)addr), v); }

        public static int RunScanHost(string infoPath)
        {
            IntPtr mem = VirtualAlloc(IntPtr.Zero, (UIntPtr)RegionSize, MEM_COMMIT | MEM_RESERVE, PAGE_EXECUTE_READWRITE);
            if (mem == IntPtr.Zero) return 1;
            ulong b = (ulong)mem.ToInt64();

            // ---- fake LTClientShell object stored INLINE at the lea rdx target
            // (vtable pointer at +0, entity slots at +0x10, LocalId +0x4DC, InGame +0x4F4)
            const int PlayerObjOff = 0x6000, ShellGlobalOff = 0x8000;
            W8(b + ShellGlobalOff + 0, (long)(b + 0x9000)); // fake vtable pointer
            W4(b + ShellGlobalOff + 0x4DC, 1);              // Local_ID
            W4(b + ShellGlobalOff + 0x4F4, 1);              // ingame
            W8(b + ShellGlobalOff + 0x10, (long)(b + PlayerObjOff)); // entity slot 0

            // ---- fake ILTDrawPrim object stored INLINE at the lea rdx target
            const int DpGlobalOff = 0x8800;
            // view: identity with translation
            WF(b + DpGlobalOff + 0x2C70 + 0 * 4, 1f); WF(b + DpGlobalOff + 0x2C70 + 5 * 4, 1f); WF(b + DpGlobalOff + 0x2C70 + 10 * 4, 1f); WF(b + DpGlobalOff + 0x2C70 + 15 * 4, 1f);
            WF(b + DpGlobalOff + 0x2C70 + 12 * 4, 12f); WF(b + DpGlobalOff + 0x2C70 + 13 * 4, 34f); WF(b + DpGlobalOff + 0x2C70 + 14 * 4, 56f);
            // projection: typical perspective
            WF(b + DpGlobalOff + 0x2CB0 + 0 * 4, 1.299f); WF(b + DpGlobalOff + 0x2CB0 + 5 * 4, 1.732f); WF(b + DpGlobalOff + 0x2CB0 + 10 * 4, 1000.1f);
            WF(b + DpGlobalOff + 0x2CB0 + 11 * 4, 1f); WF(b + DpGlobalOff + 0x2CB0 + 14 * 4, -0.1f);
            // viewport
            W4(b + DpGlobalOff + 0x2CF0 + 0, 0); W4(b + DpGlobalOff + 0x2CF0 + 4, 0); W4(b + DpGlobalOff + 0x2CF0 + 8, 1920); W4(b + DpGlobalOff + 0x2CF0 + 12, 1080);
            WF(b + DpGlobalOff + 0x2CF0 + 16, 0f); WF(b + DpGlobalOff + 0x2CF0 + 20, 1f);

            // ---- registration strings
            const int StrShellOff = 0x1000, StrDpOff = 0x1100;
            byte[] s1 = Encoding.ASCII.GetBytes("IClientShell.Default\0");
            Marshal.Copy(s1, 0, new IntPtr((long)(b + StrShellOff)), s1.Length);
            byte[] s2 = Encoding.ASCII.GetBytes("ILTDrawPrim.Default\0");
            Marshal.Copy(s2, 0, new IntPtr((long)(b + StrDpOff)), s2.Length);

            // ---- code: lea r8,[rip+string]; lea rdx,[rip+global]; call qword ptr [rax+20h]
            const int CodeShellOff = 0x2000, CodeDpOff = 0x2100;
            WriteRegistration(b + CodeShellOff, b + StrShellOff, b + ShellGlobalOff);
            // decoy: same idiom but the global pointer target stays zero (must score lower and not validate)
            WriteRegistration(b + CodeShellOff + 0x20, b + StrShellOff, b + 0x7000);
            WriteRegistration(b + CodeDpOff, b + StrDpOff, b + DpGlobalOff);
            WriteRegistration(b + CodeDpOff + 0x40, b + StrDpOff, b + 0x7008);

            StringBuilder info = new StringBuilder();
            info.AppendLine(Process.GetCurrentProcess().Id.ToString(CultureInfo.InvariantCulture));
            info.AppendLine(b.ToString("X"));
            info.AppendLine(RegionSize.ToString("X"));
            info.AppendLine(ShellGlobalOff.ToString("X"));
            info.AppendLine(DpGlobalOff.ToString("X"));
            File.WriteAllText(infoPath, info.ToString());

            Thread.Sleep(20000);
            return 0;
        }

        // lea r8,[rip+string] ; lea rdx,[rip+global] ; call qword ptr [rax+20h]
        private static void WriteRegistration(ulong at, ulong strAddr, ulong globalAddr)
        {
            WriteLea(at, 0x4C, 0x8D, 0x05, (long)strAddr - (long)(at + 7));
            WriteLea(at + 7, 0x48, 0x8D, 0x15, (long)globalAddr - (long)(at + 14));
            WB(at + 14, 0xFF); WB(at + 15, 0x50); WB(at + 16, 0x20);
        }

        // 48/4C 8D <modrm> disp32  (modrm with mod=00, rm=101 => RIP-relative)
        private static void WriteLea(ulong at, byte rex, byte opcode, byte modrm, long disp)
        {
            WB(at, rex); WB(at + 1, opcode); WB(at + 2, modrm);
            byte[] d = BitConverter.GetBytes((int)disp);
            Marshal.Copy(d, 0, new IntPtr((long)(at + 3)), 4);
        }

        public static int RunScanTest(bool kernel)
        {
            StringBuilder log = new StringBuilder();
            int failed = 0;
            string tmpDir = Path.Combine(Path.GetTempPath(), "cfesp_scantest_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmpDir);
            string infoPath = Path.Combine(tmpDir, "host.txt");
            Process host = null;
            try
            {
                string exe = System.Reflection.Assembly.GetExecutingAssembly().Location;
                host = Process.Start(exe, "--scanhost \"" + infoPath + "\"");
                if (host == null) { log.AppendLine("FAIL could not start scan host"); return 1; }

                string[] lines = null;
                for (int i = 0; i < 100; i++)
                {
                    if (File.Exists(infoPath))
                    {
                        try
                        {
                            string txt = File.ReadAllText(infoPath);
                            if (txt.Contains("\n")) { lines = txt.Split(new char[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries); if (lines.Length >= 5) break; }
                        }
                        catch { }
                    }
                    Thread.Sleep(50);
                }
                if (lines == null || lines.Length < 5) { log.AppendLine("FAIL scan host did not report"); return 1; }

                int pid = int.Parse(lines[0], CultureInfo.InvariantCulture);
                ulong baseAddr = ulong.Parse(lines[1], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                uint size = uint.Parse(lines[2], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                ulong expShell = ulong.Parse(lines[3], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                ulong expDp = ulong.Parse(lines[4], NumberStyles.HexNumber, CultureInfo.InvariantCulture);

                // Independent opener targeting the child host: classic RPM, or the kernel backend
                // (--kscantest) when the RTold driver is running.
                ProcessMemory mem = new ProcessMemory(kernel);
                if (!mem.Open(pid)) { log.AppendLine("FAIL Open(" + pid + ") via " + mem.Backend + ": " + mem.OpenError); return 1; }
                log.AppendLine("scan host pid=" + pid + " base=0x" + baseAddr.ToString("X") + " size=0x" + size.ToString("X") + " backend=" + mem.Backend);

                Offsets off = new Offsets();
                ModuleInfo shellMod = new ModuleInfo();
                shellMod.Name = "CShell_x64.dll"; shellMod.Base = baseAddr; shellMod.Size = size;
                List<ModuleInfo> mods = new List<ModuleInfo>();
                mods.Add(shellMod);

                Stopwatch sw = Stopwatch.StartNew();
                ScanResult r1 = Scanner.Resolve(mem, mods, "IClientShell.Default", delegate(ulong a) { return Engine.ValidateShellGlobal(a, mem, off); });
                sw.Stop();
                long ms1 = sw.ElapsedMilliseconds;
                bool ok1 = r1.GlobalRva == expShell && r1.Validated;
                if (!ok1) failed++;
                log.AppendLine((ok1 ? "PASS" : "FAIL") + " shell scan rva=0x" + r1.GlobalRva.ToString("X") + " expected=0x" + expShell.ToString("X")
                    + " validated=" + r1.Validated + " candidates=" + r1.Candidates.Count + " time=" + ms1 + "ms");
                foreach (string t in r1.Trace) log.AppendLine("   " + t);

                ModuleInfo exeMod = new ModuleInfo();
                exeMod.Name = "crossfire.exe"; exeMod.Base = baseAddr; exeMod.Size = size;
                List<ModuleInfo> mods2 = new List<ModuleInfo>();
                mods2.Add(exeMod);
                sw.Restart();
                ScanResult r2 = Scanner.Resolve(mem, mods2, "ILTDrawPrim.Default", delegate(ulong a) { return Engine.ValidateDrawPrimGlobal(a, mem, off); });
                sw.Stop();
                bool ok2 = r2.GlobalRva == expDp && r2.Validated;
                if (!ok2) failed++;
                log.AppendLine((ok2 ? "PASS" : "FAIL") + " drawprim scan rva=0x" + r2.GlobalRva.ToString("X") + " expected=0x" + expDp.ToString("X")
                    + " validated=" + r2.Validated + " candidates=" + r2.Candidates.Count + " time=" + sw.ElapsedMilliseconds + "ms");
                foreach (string t in r2.Trace) log.AppendLine("   " + t);

                // A validator for the already-resolved global must also score high (config-RVA fast path).
                int v1 = Engine.ValidateShellGlobal(baseAddr + expShell, mem, off);
                int v2 = Engine.ValidateDrawPrimGlobal(baseAddr + expDp, mem, off);
                bool ok3 = v1 >= 4 && v2 >= 4;
                if (!ok3) failed++;
                log.AppendLine((ok3 ? "PASS" : "FAIL") + " config-RVA fast path validation shell=" + v1 + " drawprim=" + v2);

                mem.Dispose();
            }
            catch (Exception ex)
            {
                failed++;
                log.AppendLine("FAIL exception: " + ex);
            }
            finally
            {
                try { if (host != null && !host.HasExited) host.Kill(); } catch { }
                try { Directory.Delete(tmpDir, true); } catch { }
            }

            log.AppendLine(failed == 0 ? "SCAN TEST PASSED" : "SCAN TEST FAILED");
            try { File.WriteAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, kernel ? "kscantest.log" : "scantest.log"), log.ToString(), new UTF8Encoding(false)); } catch { }
            return failed == 0 ? 0 : 1;
        }
    }
}
