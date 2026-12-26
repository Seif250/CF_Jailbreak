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
    /// Live diagnostic for the attach path: --diag. Writes dist\diag.log step by step so a hang or a
    /// failed step is visible even if the reader thread gets stuck. Read-only.
    /// </summary>
    internal static class Diag
    {
        private static StreamWriter _w;
        private const uint MEM_IMAGE = 0x1000000;
        private const int Chunk = 4 * 1024 * 1024;

        private static void L(string s)
        {
            try { _w.WriteLine(DateTime.Now.ToString("HH:mm:ss.fff") + " " + s); _w.Flush(); } catch { }
        }

        public static int Run()
        {
            string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "diag.log");
            try
            {
                _w = new StreamWriter(path, false, new UTF8Encoding(false));
                _w.AutoFlush = true;
            }
            catch { return 1; }
            try
            {
                RunInner();
            }
            catch (Exception ex)
            {
                L("EXCEPTION: " + ex);
            }
            finally
            {
                try { _w.Dispose(); } catch { }
            }
            return 0;
        }

        private struct Region
        {
            public ulong Base, AllocBase, Size;
            public uint Prot, State, Type;
        }

        private static void RunInner()
        {
            L("diag start, elevated=" + IsElevated());
            int pid = ProcessMemory.FindProcessId("crossfire.exe");
            L("crossfire.exe pid=" + pid);
            if (pid == 0) { L("process not found"); return; }

            // ---- 0) access-mask variants + basic RPM test
            uint[] masks = { 0x410, 0x10, 0x400, 0x1000, 0x1F0FFF };
            for (int i = 0; i < masks.Length; i++)
            {
                IntPtr h = Native.OpenProcess(masks[i], false, pid);
                int oe = Marshal.GetLastWin32Error();
                if (h == IntPtr.Zero) { L("OpenProcess(0x" + masks[i].ToString("X") + ") failed err=" + oe + " (" + ProcessMemory.Win32Message(oe) + ")"); continue; }
                byte[] b = new byte[16];
                IntPtr read;
                bool ok = Native.ReadProcessMemory(h, 0x3C2000UL, b, new IntPtr(16), out read);
                int re = ok ? 0 : Marshal.GetLastWin32Error();
                L("OpenProcess(0x" + masks[i].ToString("X") + ") ok; RPM(PEB,16)=" + ok + " bytes=" + read.ToInt64() + " err=" + re + (ok ? " data=" + Hex(b, 0, 8) : ""));
                Native.CloseHandle(h);
            }
            TestOtherProcesses(masks[0]);

            ProcessMemory mem = new ProcessMemory();
            bool opened = mem.Open(pid);
            L("ProcessMemory.Open ok=" + opened + " err=" + mem.OpenError);
            if (!opened) return;

            // ---- 1) Toolhelp module list
            List<ModuleInfo> th = new List<ModuleInfo>();
            try
            {
                IntPtr snap = Native.CreateToolhelp32Snapshot(Native.TH32CS_SNAPMODULE | Native.TH32CS_SNAPMODULE32, (uint)pid);
                int snapErr = Marshal.GetLastWin32Error();
                L("Toolhelp snapshot handle=0x" + snap.ToInt64().ToString("X") + " err=" + snapErr + " (" + ProcessMemory.Win32Message(snapErr) + ")");
                if (snap != IntPtr.Zero && snap != new IntPtr(-1))
                {
                    Native.MODULEENTRY32 me = new Native.MODULEENTRY32();
                    me.dwSize = (uint)Marshal.SizeOf(typeof(Native.MODULEENTRY32));
                    bool ok = Native.Module32First(snap, ref me);
                    int guard = 0;
                    while (ok && guard++ < 512)
                    {
                        ModuleInfo m = new ModuleInfo();
                        m.Name = me.szModule ?? "";
                        m.Path = me.szExePath ?? "";
                        m.Base = (ulong)me.modBaseAddr.ToInt64();
                        m.Size = me.modBaseSize;
                        if (m.Base != 0) th.Add(m);
                        ok = Native.Module32Next(snap, ref me);
                    }
                    Native.CloseHandle(snap);
                }
            }
            catch (Exception ex) { L("Toolhelp exception: " + ex.Message); }
            L("Toolhelp modules: " + th.Count);
            for (int i = 0; i < th.Count && i < 400; i++)
            {
                if (i < 8 || IsInteresting(th[i].Name))
                    L("  TH " + th[i].Name + " base=0x" + th[i].Base.ToString("X") + " size=0x" + th[i].Size.ToString("X"));
            }

            // ---- 2) PEB module list (manual, step by step)
            List<ModuleInfo> pebList = new List<ModuleInfo>();
            ulong pebAddr = 0;
            try
            {
                Native.PROCESS_BASIC_INFORMATION pbi = new Native.PROCESS_BASIC_INFORMATION();
                int retLen;
                int status = Native.NtQueryInformationProcess(mem.Handle, 0, ref pbi, Marshal.SizeOf(typeof(Native.PROCESS_BASIC_INFORMATION)), out retLen);
                pebAddr = (ulong)pbi.PebBaseAddress.ToInt64();
                L("NtQueryInformationProcess status=0x" + status.ToString("X") + " peb=0x" + pebAddr.ToString("X"));
                byte[] pebBuf = new byte[0x40];
                bool pebRead = mem.Read(pebAddr, pebBuf, pebBuf.Length);
                L("  read PEB[0..0x40] ok=" + pebRead + " lastErr=" + mem.LastError + (pebRead ? " bytes=" + Hex(pebBuf, 0, 0x30) : ""));
                ulong ldr, head;
                bool r1 = mem.TryReadU64(pebAddr + 0x18, out ldr);
                L("  read PEB+0x18 (Ldr) ok=" + r1 + " ldr=0x" + ldr.ToString("X") + " lastErr=" + mem.LastError);
                bool r2 = mem.TryReadU64(ldr + 0x20, out head);
                L("  read Ldr+0x20 (InMemoryOrder head) ok=" + r2 + " head=0x" + head.ToString("X") + " lastErr=" + mem.LastError);
                if (r1 && r2 && ldr != 0 && head != 0)
                {
                    ulong cur = head;
                    for (int i = 0; i < 512; i++)
                    {
                        ulong entryBase = cur - 0x10;
                        byte[] hdr = new byte[0x70];
                        if (!mem.Read(entryBase, hdr, 0x70)) { L("  entry " + i + " read failed @0x" + entryBase.ToString("X") + " lastErr=" + mem.LastError); break; }
                        ulong dllBase = BitConverter.ToUInt64(hdr, 0x30);
                        uint sizeOfImage = BitConverter.ToUInt32(hdr, 0x40);
                        ushort fullLen = BitConverter.ToUInt16(hdr, 0x48);
                        ulong fullBuf = BitConverter.ToUInt64(hdr, 0x50);
                        ushort baseLen = BitConverter.ToUInt16(hdr, 0x58);
                        ulong baseBuf = BitConverter.ToUInt64(hdr, 0x60);
                        string fullName = ReadUni(mem, fullBuf, fullLen);
                        string baseName = ReadUni(mem, baseBuf, baseLen);
                        if (dllBase != 0 && sizeOfImage != 0)
                        {
                            ModuleInfo m = new ModuleInfo();
                            m.Name = baseName.Length > 0 ? baseName : fullName;
                            m.Path = fullName;
                            m.Base = dllBase;
                            m.Size = sizeOfImage;
                            pebList.Add(m);
                        }
                        if (i < 6 || IsInteresting(baseName))
                            L("  PEB[" + i + "] " + baseName + " base=0x" + dllBase.ToString("X") + " size=0x" + sizeOfImage.ToString("X") + " path=" + fullName);
                        ulong next;
                        if (!mem.TryReadU64(cur, out next) || next == 0 || next == head || next == cur) break;
                        cur = next;
                    }
                }
            }
            catch (Exception ex) { L("PEB exception: " + ex.Message); }
            L("PEB modules: " + pebList.Count);

            // ---- 3) enumerate all regions via VirtualQueryEx
            List<Region> regions = new List<Region>();
            ulong addr = 0x10000;
            int regGuard = 0;
            while (addr < 0x7FFFFFFF0000UL && regGuard++ < 500000)
            {
                Native.MEMORY_BASIC_INFORMATION mbi;
                if (Native.VirtualQueryEx(mem.Handle, addr, out mbi, new UIntPtr((uint)Marshal.SizeOf(typeof(Native.MEMORY_BASIC_INFORMATION)))) == UIntPtr.Zero) break;
                Region r = new Region();
                r.Base = (ulong)mbi.BaseAddress.ToInt64();
                r.AllocBase = (ulong)mbi.AllocationBase.ToInt64();
                r.Size = (ulong)mbi.RegionSize.ToInt64();
                r.Prot = mbi.Protect; r.State = mbi.State; r.Type = mbi.Type;
                if (r.Size == 0) break;
                regions.Add(r);
                ulong next = r.Base + r.Size;
                if (next <= addr) break;
                addr = next;
            }
            int readable = 0, execRead = 0, imageRegions = 0, imageBases = 0;
            ulong totalReadable = 0;
            List<Region> imageBaseList = new List<Region>();
            for (int i = 0; i < regions.Count; i++)
            {
                Region r = regions[i];
                if (r.State == Native.MEM_COMMIT && ProcessMemory.IsReadableProtect(r.Prot)) { readable++; totalReadable += r.Size; }
                if (r.State == Native.MEM_COMMIT && ProcessMemory.IsExecutableProtect(r.Prot) && ProcessMemory.IsReadableProtect(r.Prot)) execRead++;
                if (r.Type == MEM_IMAGE) imageRegions++;
                if (r.Type == MEM_IMAGE && r.AllocBase == r.Base && r.State == Native.MEM_COMMIT) { imageBases++; imageBaseList.Add(r); }
            }
            L("regions=" + regions.Count + " readable=" + readable + " (" + (totalReadable / (1024 * 1024)) + " MB) exec+readable=" + execRead
                + " MEM_IMAGE regions=" + imageRegions + " image bases=" + imageBases);

            // ---- 4) RPM statistics across readable regions (first 400 sampled)
            int okCnt = 0, failCnt = 0; ulong okBytes = 0; int sampled = 0;
            Dictionary<int, int> errHist = new Dictionary<int, int>();
            List<string> errExamples = new List<string>();
            for (int i = 0; i < regions.Count && sampled < 400; i++)
            {
                Region r = regions[i];
                if (r.State != Native.MEM_COMMIT || !ProcessMemory.IsReadableProtect(r.Prot)) continue;
                sampled++;
                int want = (int)Math.Min(4096UL, r.Size);
                byte[] b = new byte[want];
                if (mem.Read(r.Base, b, want)) { okCnt++; okBytes += (ulong)want; }
                else
                {
                    failCnt++;
                    int e = mem.LastError;
                    if (!errHist.ContainsKey(e)) errHist[e] = 0;
                    errHist[e]++;
                    if (errExamples.Count < 8) errExamples.Add("0x" + r.Base.ToString("X") + " size=0x" + r.Size.ToString("X") + " prot=0x" + r.Prot.ToString("X") + " type=0x" + r.Type.ToString("X") + " err=" + e);
                }
            }
            L("RPM sample: regions=" + sampled + " ok=" + okCnt + " fail=" + failCnt + " okBytes=" + okBytes);
            foreach (KeyValuePair<int, int> kv in errHist) L("  RPM error " + kv.Key + " count=" + kv.Value);
            for (int i = 0; i < errExamples.Count; i++) L("  RPM fail example: " + errExamples[i]);

            // ---- 5) module discovery from MEM_IMAGE regions
            List<ModuleInfo> imgMods = new List<ModuleInfo>();
            int mzOk = 0;
            for (int i = 0; i < imageBaseList.Count; i++)
            {
                Region r = imageBaseList[i];
                byte[] h = new byte[0x200];
                int want = (int)Math.Min((ulong)h.Length, r.Size);
                if (!mem.Read(r.Base, h, want)) { if (i < 4) L("  image base 0x" + r.Base.ToString("X") + " header read failed err=" + mem.LastError); continue; }
                if (h[0] != (byte)'M' || h[1] != (byte)'Z') continue;
                mzOk++;
                int peOff = (int)BitConverter.ToUInt32(h, 0x3C);
                if (peOff <= 0 || peOff + 0x120 > want || h[peOff] != (byte)'P' || h[peOff + 1] != (byte)'E') continue;
                uint sizeOfImage = BitConverter.ToUInt32(h, peOff + 24 + 56);
                uint numSec = BitConverter.ToUInt16(h, peOff + 6);
                ushort optSize = BitConverter.ToUInt16(h, peOff + 20);
                ushort magic = BitConverter.ToUInt16(h, peOff + 24);
                uint ts = BitConverter.ToUInt32(h, peOff + 8);
                ModuleInfo m = new ModuleInfo();
                m.Name = (sizeOfImage == 0xAD24000 ? "CShell_x64.dll" : sizeOfImage == 0x4365000 ? "crossfire.exe" : "image");
                m.Base = r.Base; m.Size = sizeOfImage;
                imgMods.Add(m);
                if (IsInteresting(m.Name) || i < 6)
                    L("  IMG base=0x" + r.Base.ToString("X") + " regionSize=0x" + r.Size.ToString("X") + " magic=0x" + magic.ToString("X") + " sections=" + numSec
                        + " optSize=0x" + optSize.ToString("X") + " SizeOfImage=0x" + sizeOfImage.ToString("X") + " ts=0x" + ts.ToString("X") + " => " + m.Name);
            }
            L("image bases with MZ=" + mzOk + " parsed=" + imgMods.Count);
            for (int i = 0; i < imgMods.Count; i++)
            {
                if (imgMods[i].Name != "image") L("  FOUND " + imgMods[i].Name + " base=0x" + imgMods[i].Base.ToString("X") + " size=0x" + imgMods[i].Size.ToString("X"));
            }

            // ---- 6) process-wide string search (chunked inside each region)
            string[] needles = { "IClientShell.Default", "ILTDrawPrim.Default" };
            if (okCnt == 0)
            {
                L("RPM sample had zero successes: skipping memory scans (reads are blocked by the game's protection)");
                L("diag done");
                return;
            }
            List<ulong> shellHits = new List<ulong>(), dpHits = new List<ulong>();
            long scanBytes = 0; int scanFails = 0; int scanChunks = 0;
            byte[] buf = new byte[Chunk + 64];
            for (int i = 0; i < regions.Count; i++)
            {
                Region r = regions[i];
                if (r.State != Native.MEM_COMMIT || !ProcessMemory.IsReadableProtect(r.Prot)) continue;
                ulong pos = r.Base, rend = r.Base + r.Size;
                while (pos < rend)
                {
                    ulong remain = rend - pos;
                    int want = (int)Math.Min((ulong)buf.Length, remain);
                    int limit = (int)Math.Min((ulong)Chunk, remain);
                    scanChunks++;
                    if (!mem.Read(pos, buf, want)) { scanFails++; pos += (ulong)limit; continue; }
                    scanBytes += want;
                    for (int ni = 0; ni < needles.Length; ni++)
                    {
                        byte[] pat = Encoding.ASCII.GetBytes(needles[ni]);
                        for (int off = 0; off < limit && off + pat.Length <= want; off++)
                        {
                            if (buf[off] != pat[0]) continue;
                            bool eq = true;
                            for (int k = 1; k < pat.Length; k++) if (buf[off + k] != pat[k]) { eq = false; break; }
                            if (!eq) continue;
                            ulong hit = pos + (ulong)off;
                            List<ulong> lst = ni == 0 ? shellHits : dpHits;
                            if (lst.Count < 32) lst.Add(hit);
                            off += pat.Length - 1;
                        }
                    }
                    pos += (ulong)limit;
                }
            }
            L("memory scan: chunks=" + scanChunks + " readFails=" + scanFails + " bytes=" + scanBytes);
            ReportHits("IClientShell.Default", shellHits, regions, mem);
            ReportHits("ILTDrawPrim.Default", dpHits, regions, mem);
            L("diag done");
        }

        private static void ReportHits(string needle, List<ulong> hits, List<Region> regions, ProcessMemory mem)
        {
            L("needle \"" + needle + "\" hits=" + hits.Count);
            for (int i = 0; i < hits.Count && i < 12; i++)
            {
                ulong hit = hits[i];
                Region r = default(Region);
                for (int k = 0; k < regions.Count; k++) { if (hit >= regions[k].Base && hit < regions[k].Base + regions[k].Size) { r = regions[k]; break; } }
                L("  hit @0x" + hit.ToString("X") + " region=0x" + r.Base.ToString("X") + "+0x" + r.Size.ToString("X") + " prot=0x" + r.Prot.ToString("X") + " type=0x" + r.Type.ToString("X") + " allocBase=0x" + r.AllocBase.ToString("X"));
                // look backwards for the registration LEA (lea r8,[rip+hit]) within 64 bytes and forwards for lea rdx
                byte[] code = new byte[0x70];
                ulong start = hit > 0x80 ? hit - 0x40 : 0;
                if (start != 0 && mem.Read(start, code, code.Length))
                {
                    for (int p = 0; p + 7 <= code.Length; p++)
                    {
                        if ((code[p] & 0xF8) != 0x48 || code[p + 1] != 0x8D) continue;
                        byte modrm = code[p + 2];
                        if ((modrm & 0xC7) != 0x05) continue;
                        int disp = BitConverter.ToInt32(code, p + 3);
                        ulong insn = start + (ulong)p;
                        if (unchecked(insn + 7UL + (ulong)(long)disp) == hit)
                        {
                            L("    xref at 0x" + insn.ToString("X") + " (hit-" + (long)(hit - insn) + "): " + Hex(code, p, 32));
                            DumpLeas(mem, start + (ulong)p + 7, 56);
                        }
                    }
                }
            }
        }

        private static void DumpLeas(ProcessMemory mem, ulong from, int len)
        {
            byte[] code = new byte[len];
            if (!mem.Read(from, code, len)) return;
            for (int i = 0; i + 7 <= len; i++)
            {
                if ((code[i] & 0xF8) != 0x48 || code[i + 1] != 0x8D) continue;
                byte modrm = code[i + 2];
                if ((modrm & 0xC7) != 0x05) continue;
                int disp = BitConverter.ToInt32(code, i + 3);
                ulong target = unchecked(from + (ulong)i + 7UL + (ulong)(long)disp);
                ulong ptr = 0; bool pr = mem.TryReadU64(target, out ptr);
                L("      lea +" + (i + 1) + " reg=" + (((modrm >> 3) & 7) + ((code[i] & 4) != 0 ? 8 : 0)) + " target=0x" + target.ToString("X")
                    + " readPtr=" + pr + " ptr=0x" + ptr.ToString("X"));
            }
        }

        private static void TestOtherProcesses(uint mask)
        {
            // Control test: does RPM work on a normal (non-protected) process from this same elevated context?
            try
            {
                int selfPid = Process.GetCurrentProcess().Id;
                IntPtr h = Native.OpenProcess(mask, false, selfPid);
                if (h != IntPtr.Zero)
                {
                    byte[] b = new byte[16]; IntPtr read;
                    bool ok = Native.ReadProcessMemory(h, (ulong)Process.GetCurrentProcess().MainModule.BaseAddress.ToInt64(), b, new IntPtr(16), out read);
                    L("control OpenProcess(self)+RPM=" + ok + " first2=" + (ok ? Encoding.ASCII.GetString(b, 0, 2) : "?"));
                    Native.CloseHandle(h);
                }
            }
            catch (Exception ex) { L("control test exception: " + ex.Message); }
        }

        private static string Hex(byte[] b, int off, int len)
        {
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < len && off + i < b.Length; i++) sb.Append(b[off + i].ToString("X2"));
            return sb.ToString();
        }

        private static string ReadUni(ProcessMemory mem, ulong buf, int byteLen)
        {
            if (buf == 0 || byteLen <= 0 || byteLen > 1024) return "";
            byte[] raw = new byte[byteLen];
            if (!mem.Read(buf, raw, byteLen)) return "";
            try { return Encoding.Unicode.GetString(raw); } catch { return ""; }
        }

        private static bool IsInteresting(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            string n = name.ToLowerInvariant();
            return n.Contains("cross") || n.Contains("cshell") || n.Contains("object_x64") || n.Contains("xign") || n.Contains("xmag")
                || n.Contains("xcorona") || n.Contains("xnina") || n.Contains("x3") || n.Contains("aegis") || n.Contains("snddrv");
        }

        private static string IsElevated()
        {
            try
            {
                using (System.Security.Principal.WindowsIdentity id = System.Security.Principal.WindowsIdentity.GetCurrent())
                {
                    System.Security.Principal.WindowsPrincipal p = new System.Security.Principal.WindowsPrincipal(id);
                    return p.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator).ToString();
                }
            }
            catch { return "?"; }
        }
    }
}
