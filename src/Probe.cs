using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace CFESP
{
    /// <summary>
    /// Read-only live diagnostic (`AppHost.exe --probe`, elevated). Attaches to crossfire.exe through
    /// the kernel backend and reports how the scanner sees the game modules: QueryRegion coverage,
    /// read success, registration-string hits (plus shorter/CI variants), LEA xrefs and candidate
    /// globals. Writes probe.log next to the exe. No writes to the game, no overlay, no hotkeys.
    /// </summary>
    internal static class Probe
    {
        private static string _log;

        private static void W(string s)
        {
            try { File.AppendAllText(_log, DateTime.Now.ToString("HH:mm:ss.fff") + " " + s + "\r\n"); } catch { }
        }

        private static string Hex(ulong v) { return "0x" + v.ToString("X"); }

        public static int Run()
        {
            _log = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "probe.log");
            try { File.WriteAllText(_log, ""); } catch { }
            Config cfg = Config.Load(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "apphost.ini"));
            Offsets off = cfg.Off;

            ProcessMemory mem = new ProcessMemory(true);
            try
            {
                int pid = mem.FindProcessIdByName("crossfire.exe");
                W("find crossfire pid=" + pid + " err=" + mem.LastLookupError);
                if (pid == 0) return 1;
                if (!mem.Open(pid)) { W("open failed: " + mem.OpenError); return 1; }
                W("opened pid=" + pid + " dtb=" + Hex(mem.Dtb) + " eprocess=" + Hex(mem.Eprocess));
                PebWalkDebug(mem);
                List<ModuleInfo> mods = mem.EnumerateModules();
                W("modules=" + mods.Count);
                ModuleInfo shell = null, exe = null;
                for (int i = 0; i < mods.Count; i++)
                {
                    ModuleInfo m = mods[i];
                    W("  mod[" + i + "] name='" + m.Name + "' base=" + Hex(m.Base) + " size=" + Hex(m.Size) + " path='" + m.Path + "'");
                    if (string.Equals(m.Name, "CShell_x64.dll", StringComparison.OrdinalIgnoreCase)) shell = m;
                    if (string.Equals(m.Name, "crossfire.exe", StringComparison.OrdinalIgnoreCase)) exe = m;
                }
                if (shell == null || exe == null)
                {
                    W("shell/exe module missing; retry after 800 ms");
                    System.Threading.Thread.Sleep(800);
                    mods = mem.EnumerateModules();
                    W("retry modules=" + mods.Count);
                    for (int i = 0; i < mods.Count; i++)
                    {
                        ModuleInfo m = mods[i];
                        if (string.Equals(m.Name, "CShell_x64.dll", StringComparison.OrdinalIgnoreCase)) { shell = m; W("  found CShell at index " + i); }
                        if (string.Equals(m.Name, "crossfire.exe", StringComparison.OrdinalIgnoreCase)) exe = m;
                    }
                    if (exe == null) { W("exe itself missing"); return 1; }
                    if (shell == null)
                    {
                        W("CShell_x64.dll still not in PEB list; dumping retry names:");
                        StringBuilder ns = new StringBuilder();
                        for (int i = 0; i < mods.Count; i++) ns.Append(i).Append("='").Append(mods[i].Name).Append("' ")
                            .Append(Hex(mods[i].Base)).Append("+").Append(Hex(mods[i].Size)).Append(" | ");
                        W(ns.ToString());
                    }
                }
                if (shell == null)
                {
                    Stopwatch swf = Stopwatch.StartNew();
                    shell = mem.FindImageByExportName("CShell_x64.dll", 0x7F0000000000UL, 0x800000000000UL);
                    W("page-table image finder (CShell_x64.dll): " + (shell != null ? "found base=" + Hex(shell.Base) + " size=" + Hex(shell.Size) : "not found") + " in " + swf.ElapsedMilliseconds + " ms");
                }
                if (shell != null) W("SHELL " + shell.Name + " base=" + Hex(shell.Base) + " size=" + Hex(shell.Size));
                else W("SHELL missing from PEB module list and page-table scan");
                W("EXE   " + exe.Name + " base=" + Hex(exe.Base) + " size=" + Hex(exe.Size));

                // ---- 1. region walk + current read coverage --------------------------------
                if (shell != null) Coverage(mem, shell);
                Coverage(mem, exe);

                // ---- 1b. brute-force pointer scan of writable module data -------------------
                if (shell != null) BruteGlobals(mem, shell, cfg.Off, true, "shell", shell, exe);
                BruteGlobals(mem, exe, cfg.Off, false, "drawprim", shell, exe);

                // ---- 2. string hits (robust read, no skipping) ------------------------------
                string[] needles = { "IClientShell.Default", "ILTDrawPrim.Default", "IClientShell", "ILTDrawPrim", "clientshell", "drawprim", "ClientShellDLL", "DrawPrimDLL", "LTClientShell", "LT DrawPrim" };
                Dictionary<string, List<ulong>> hits = new Dictionary<string, List<ulong>>();
                for (int i = 0; i < needles.Length; i++) hits[needles[i]] = new List<ulong>();
                for (int attempt = 0; attempt < 6; attempt++)
                {
                    for (int i = 0; i < needles.Length; i++) hits[needles[i]].Clear();
                    mem.ClearXlat();
                    if (shell != null) ScanStrings(mem, shell, needles, hits);
                    ScanStrings(mem, exe, needles, hits);
                    W("attempt " + attempt + ": exact shell=" + hits["IClientShell.Default"].Count + " exact drawprim=" + hits["ILTDrawPrim.Default"].Count);
                    if (hits["IClientShell.Default"].Count > 0 && hits["ILTDrawPrim.Default"].Count > 0) break;
                    System.Threading.Thread.Sleep(1500);
                }

                // raw dump of the globals touched by the drawprim registration call site
                W("RAW data around exe+0x10BCF90 (rdx arg of call at exe+0x19DF9)");
                DumpRange(mem, exe.Base + 0x10BCF40, exe.Base + 0x10BCFD0);
                W("RAW data around exe+0x1101B88 (manager ptr read before call)");
                DumpRange(mem, exe.Base + 0x1101B80, exe.Base + 0x1101BE0);
                W("RAW direct object test exe+0x10BCF90+0x2C70 (if LT_DRAWPRIM lives at the lea rdx target)");
                DumpRange(mem, exe.Base + 0x10BCF90 + 0x2C60, exe.Base + 0x10BCF90 + 0x2D10);

                // ---- 1c. accessor pattern scan: lea r8,[rip+str]; lea rdx,[rip+obj]; call [rax+20h]
                if (shell != null) ScanAccessors(mem, shell, "CShell_x64.dll", cfg.Off);
                ScanAccessors(mem, exe, "crossfire.exe", cfg.Off);

                // unique string addresses (case-insensitive matches point at the same string)
                List<ulong> targets = new List<ulong>();
                for (int i = 0; i < needles.Length; i++)
                {
                    W("HITS '" + needles[i] + "' = " + hits[needles[i]].Count);
                    for (int j = 0; j < hits[needles[i]].Count && j < 20; j++)
                    {
                        ulong a = hits[needles[i]][j];
                        if (!targets.Contains(a)) targets.Add(a);
                        W("   " + Hex(a) + (shell != null && a >= shell.Base && a < shell.Base + shell.Size ? " (CShell+0x" + (a - shell.Base).ToString("X") + ")" : "")
                            + (a >= exe.Base && a < exe.Base + exe.Size ? " (exe+0x" + (a - exe.Base).ToString("X") + ")" : "")
                            + " ctx=\"" + Context(mem, a, 48) + "\"");
                        DumpWide(mem, a, 96);
                    }
                }

                // ---- 3. LEA xrefs + nearby candidate globals for each string address --------
                for (int t = 0; t < targets.Count; t++)
                {
                    ulong s = targets[t];
                    W("XREFS for string " + Hex(s));
                    for (int mi = 0; mi < 2; mi++)
                    {
                        ModuleInfo m = mi == 0 ? shell : exe;
                        if (m == null) continue;
                        List<ulong> xr = FindLeaXrefs(mem, m, s);
                        W("   in " + m.Name + ": " + xr.Count);
                        for (int x = 0; x < xr.Count && x < 64; x++)
                        {
                            ulong xa = xr[x];
                            W("     xref " + Hex(xa) + " (" + m.Name + "+0x" + (xa - m.Base).ToString("X") + ")");
                            bool exact = (hits["IClientShell.Default"].Count > 0 && s == hits["IClientShell.Default"][0])
                                || (hits["ILTDrawPrim.Default"].Count > 0 && s == hits["ILTDrawPrim.Default"][0]);
                            byte[] code = new byte[64];
                            if (!mem.Read(xa, code, code.Length)) { W("       code unreadable"); continue; }
                            bool callSite = code[0] == 0x4C && code[1] == 0x8D && code[2] == 0x05;
                            bool tableInit = code[0] == 0x48 && code[1] == 0x8D && code[2] == 0x15 && code[7] == 0x48 && code[8] == 0x89;
                            if (exact && (callSite || !tableInit) && x < 64) HexDump(mem, xa - 160, xa + 224);
                            StringBuilder sb = new StringBuilder();
                            for (int b = 0; b < 24; b++) sb.Append(code[b].ToString("X2")).Append(' ');
                            W("       bytes: " + sb);
                            for (int i = 1; i + 7 <= code.Length; i++)
                            {
                                if ((code[i] & 0xF8) != 0x48) continue;
                                if (code[i + 1] != 0x8D) continue;
                                if ((code[i + 2] & 0xC7) != 0x05) continue;
                                int disp = BitConverter.ToInt32(code, i + 3);
                                ulong tgt = unchecked(xa + (ulong)i + 7UL + (ulong)(long)disp);
                                if (tgt < m.Base || tgt >= m.Base + m.Size) continue;
                                if (tgt == s) continue;
                                int vs = 0; string kind = "?";
                                if (m == shell) { vs = Engine.ValidateShellGlobal(tgt, mem, off); kind = "shell"; }
                                else { vs = Engine.ValidateDrawPrimGlobal(tgt, mem, off); kind = "drawprim"; }
                                StringBuilder bs = new StringBuilder();
                                for (int b = 0; b < 16 && i + b < code.Length; b++) bs.Append(code[i + b].ToString("X2")).Append(' ');
                                W("       lea at +0x" + i.ToString("X") + " -> " + Hex(tgt) + " (" + m.Name + "+0x" + (tgt - m.Base).ToString("X") + ") " + kind + " score=" + vs + " bytes: " + bs);
                            }
                        }
                    }
                }
                // ---- 4. production Scanner.Resolve test --------------------------------------
                if (shell != null)
                {
                    Stopwatch sw = Stopwatch.StartNew();
                    ScanResult sr = Scanner.Resolve(mem, new List<ModuleInfo>(new ModuleInfo[] { shell }), "IClientShell.Default", delegate(ulong a) { return Engine.ValidateShellGlobal(a, mem, cfg.Off); });
                    W("SCANNER shell(IClientShell) in " + sw.ElapsedMilliseconds + " ms -> " + (sr.GlobalVa != 0 ? "va=" + Hex(sr.GlobalVa) + " rva=0x" + sr.GlobalRva.ToString("X") + " validated=" + sr.Validated + " score=" + sr.Candidates[0].Score + " note=" + sr.Candidates[0].Note : "FAILED: " + sr.Error));
                    for (int i = 0; i < sr.Trace.Count; i++) W("  S: " + sr.Trace[i]);
                }
                {
                    Stopwatch sw = Stopwatch.StartNew();
                    ScanResult sr = Scanner.Resolve(mem, new List<ModuleInfo>(new ModuleInfo[] { exe }), "ILTDrawPrim.Default", delegate(ulong a) { return Engine.ValidateDrawPrimGlobal(a, mem, cfg.Off); });
                    W("SCANNER drawprim in " + sw.ElapsedMilliseconds + " ms -> " + (sr.GlobalVa != 0 ? "va=" + Hex(sr.GlobalVa) + " rva=0x" + sr.GlobalRva.ToString("X") + " validated=" + sr.Validated + " score=" + sr.Candidates[0].Score + " note=" + sr.Candidates[0].Note : "FAILED: " + sr.Error));
                    for (int i = 0; i < sr.Trace.Count; i++) W("  S: " + sr.Trace[i]);
                }
                ulong dpg;
                if (TryReadU64At(mem, exe.Base + 0x10BCF90, out dpg))
                    W("DP candidate [exe+0x10BCF90]=" + Hex(dpg) + " ValidateDrawPrimGlobal(exe+0x10BCF90)=" + Engine.ValidateDrawPrimGlobal(exe.Base + 0x10BCF90, mem, cfg.Off));
                else
                    W("DP candidate [exe+0x10BCF90] unreadable");

                // ---- 5. inline-object vs pointer-to-object layout checks ----------------------
                {
                    if (shell != null)
                    {
                        byte[] mz = new byte[2];
                        bool okOld = false;
                        for (int r = 0; r < 3 && !okOld; r++) { okOld = mem.Read(shell.Base, mz, 2); if (!okOld) mem.ClearXlat(); }
                        W("LAYOUT CShell base " + Hex(shell.Base) + " readable=" + okOld + (okOld ? " bytes=" + mz[0].ToString("X2") + " " + mz[1].ToString("X2") : ""));
                    }
                    CheckLayout(mem, cfg.Off, exe.Base + 0x10BCF90, "drawprim exe+0x10BCF90", true);
                    CheckLayout(mem, cfg.Off, exe.Base + 0x10A4EE0, "ILTClient exe+0x10A4EE0", false);
                }
                W("PROBE DONE");
            }
            catch (Exception ex)
            {
                W("EXCEPTION " + ex);
            }
            finally
            {
                try { mem.Dispose(); } catch { }
                try { DriverHost.Unload(); } catch { }
            }
            return 0;
        }

        private static bool TryReadRetry(ProcessMemory mem, ulong addr, byte[] buf, int len)
        {
            for (int r = 0; r < 4; r++)
            {
                if (mem.Read(addr, buf, len)) return true;
                mem.ClearXlat();
            }
            return false;
        }

        private static void DescribeShellAt(ProcessMemory mem, Offsets off, ulong obj, string label)
        {
            byte[] h = new byte[0x500];
            if (!TryReadRetry(mem, obj, h, h.Length)) { W("  " + label + " @" + Hex(obj) + ": unreadable"); return; }
            int ig = BitConverter.ToInt32(h, off.InGame), lid = BitConverter.ToInt32(h, off.LocalId);
            int nz = 0, bad = 0;
            for (int i = 0; i < off.MaxPlayers; i++)
            {
                ulong p = BitConverter.ToUInt64(h, off.EntitySlots + i * 8);
                if (p == 0) continue;
                nz++;
                if (p < 0x10000UL || p >= 0x00007FFFFFFFFFFFUL) bad++;
            }
            W("  " + label + " @" + Hex(obj) + ": InGame=" + ig + " LocalId=" + lid + " slotsNZ=" + nz + " badSlots=" + bad
                + " q0=" + Hex(BitConverter.ToUInt64(h, 0)) + " q1=" + Hex(BitConverter.ToUInt64(h, 8)));
        }

        private static void DescribeDrawPrimAt(ProcessMemory mem, Offsets off, ulong obj, string label)
        {
            byte[] buf = new byte[0x40 + 0x40 + 24];
            if (!TryReadRetry(mem, obj + (ulong)off.DpView, buf, buf.Length)) { W("  " + label + " @" + Hex(obj) + "+DpView: unreadable"); return; }
            float[] f = new float[32];
            for (int i = 0; i < 32; i++) f[i] = BitConverter.ToSingle(buf, i * 4);
            Mat4 view = Mat4.FromArray(f, 0);
            Mat4 proj = Mat4.FromArray(f, 16);
            Viewport vp = new Viewport();
            vp.X = BitConverter.ToInt32(buf, 128); vp.Y = BitConverter.ToInt32(buf, 132);
            vp.Width = BitConverter.ToInt32(buf, 136); vp.Height = BitConverter.ToInt32(buf, 140);
            vp.MinZ = BitConverter.ToSingle(buf, 144); vp.MaxZ = BitConverter.ToSingle(buf, 148);
            W("  " + label + " @" + Hex(obj) + "+DpView: view=" + view.LooksValid + " proj=" + proj.LooksValid + " vp=" + vp.LooksValid
                + " M11=" + proj.M11.ToString("F3") + " M15=" + proj.M15.ToString("F4") + " M5=" + proj.M5.ToString("F3")
                + " vp=[" + vp.X + "," + vp.Y + "," + vp.Width + "," + vp.Height + "," + vp.MinZ.ToString("F2") + "," + vp.MaxZ.ToString("F2") + "]");
        }

        private static void CheckLayout(ProcessMemory mem, Offsets off, ulong g, string label, bool drawprim)
        {
            W("LAYOUT " + label + " g=" + Hex(g));
            byte[] raw = new byte[0x20];
            if (TryReadRetry(mem, g, raw, raw.Length))
            {
                StringBuilder sb = new StringBuilder();
                for (int i = 0; i < 32; i += 8) sb.Append(Hex(BitConverter.ToUInt64(raw, i))).Append(' ');
                W("  raw qwords at g: " + sb);
            }
            else W("  raw at g unreadable");
            ulong p = BitConverter.ToUInt64(raw, 0);
            W("  [g]=" + Hex(p));
            if (drawprim)
            {
                DescribeDrawPrimAt(mem, off, g, "INLINE " + label);
                if (p >= 0x10000UL && p < 0x00007FFFFFFFFFFFUL) DescribeDrawPrimAt(mem, off, p, "DEREF " + label);
            }
            else
            {
                DescribeShellAt(mem, off, g, "INLINE " + label);
                if (p >= 0x10000UL && p < 0x00007FFFFFFFFFFFUL) DescribeShellAt(mem, off, p, "DEREF " + label);
            }
        }

        private static bool TryReadU64At(ProcessMemory mem, ulong addr, out ulong v)
        {
            v = 0;
            byte[] b = new byte[8];
            if (!mem.Read(addr, b, 8)) return false;
            v = BitConverter.ToUInt64(b, 0);
            return true;
        }

        private static void PebWalkDebug(ProcessMemory mem)
        {
            ulong peb = mem.Peb, ldr, head;
            if (!TryReadU64At(mem, peb + 0x18, out ldr) || !TryReadU64At(mem, ldr + 0x20, out head))
            {
                W("pebwalk: header read failed peb=" + Hex(peb));
                return;
            }
            W("pebwalk: peb=" + Hex(peb) + " ldr=" + Hex(ldr) + " head=" + Hex(head));
            ulong cur = head;
            for (int i = 0; i < 512; i++)
            {
                ulong entryBase = cur - 0x10;
                byte[] hdr = new byte[0x70];
                bool hdrOk = mem.Read(entryBase, hdr, 0x70);
                ulong dllBase = 0, fullBuf = 0, baseBuf = 0, next = 0;
                uint size = 0; int fullLen = 0, baseLen = 0;
                bool bBase = TryReadU64At(mem, entryBase + 0x30, out dllBase);
                byte[] sb = new byte[4];
                bool bSize = mem.Read(entryBase + 0x40, sb, 4); if (bSize) size = BitConverter.ToUInt32(sb, 0);
                bool bFLen = mem.Read(entryBase + 0x48, sb, 2); if (bFLen) fullLen = BitConverter.ToUInt16(sb, 0);
                bool bFBuf = TryReadU64At(mem, entryBase + 0x50, out fullBuf);
                bool bBLen = mem.Read(entryBase + 0x58, sb, 2); if (bBLen) baseLen = BitConverter.ToUInt16(sb, 0);
                bool bBBuf = TryReadU64At(mem, entryBase + 0x60, out baseBuf);
                bool bNext = TryReadU64At(mem, cur, out next);
                string name = "";
                if (bBBuf && baseLen > 0 && baseLen <= 1024) { byte[] nb = new byte[baseLen]; if (mem.Read(baseBuf, nb, nb.Length)) name = Encoding.Unicode.GetString(nb); }
                bool fieldsOk = bBase && bSize && bFLen && bFBuf && bBLen && bBBuf && bNext;
                if (!hdrOk || !fieldsOk || i < 3 || i > 100)
                {
                    if (!hdrOk || !fieldsOk || (name.Length > 0 && (name.IndexOf("shell", StringComparison.OrdinalIgnoreCase) >= 0 || name.IndexOf("crossfire", StringComparison.OrdinalIgnoreCase) >= 0)))
                        W("pebwalk[" + i + "] cur=" + Hex(cur) + " hdrOk=" + hdrOk + " fields=" + bBase + "/" + bSize + "/" + bFLen + "/" + bFBuf + "/" + bBLen + "/" + bBBuf + "/" + bNext +
                          " base=" + Hex(dllBase) + " size=" + Hex(size) + " name='" + name + "' (len=" + baseLen + ") next=" + Hex(next));
                }
                if (!bNext || next == 0 || next == head) { W("pebwalk: end at i=" + i + " next=" + Hex(next)); break; }
                cur = next;
            }
        }

        private static int ScoreShellDirect(ProcessMemory mem, Offsets off, ulong obj, out string detail)
        {
            detail = "";
            byte[] h = new byte[0x500];
            if (!mem.Read(obj, h, h.Length)) { detail = "unreadable"; return 0; }
            int score = 0;
            int inGame = BitConverter.ToInt32(h, off.InGame);
            int localId = BitConverter.ToInt32(h, off.LocalId);
            if (inGame == 0 || inGame == 1) score += 1;
            if (localId >= -1 && localId < 64) score += 1;
            if ((inGame == 0 || inGame == 1) && localId >= -1 && localId < 64) score += 1;
            bool plausible = true; int nz = 0;
            for (int i = 0; i < off.MaxPlayers; i++)
            {
                ulong p = BitConverter.ToUInt64(h, off.EntitySlots + i * 8);
                if (p != 0) { nz++; if (p < 0x10000UL || p >= 0x00007FFFFFFFFFFFUL) { plausible = false; break; } }
            }
            if (plausible) score += 2;
            if (nz > 0) score += 1;
            detail = "inGame=" + inGame + " localId=" + localId + " slotsNZ=" + nz + " plausible=" + plausible;
            return score;
        }

        private static int ScoreDrawPrimDirect(ProcessMemory mem, Offsets off, ulong obj, out string detail)
        {
            detail = "";
            byte[] buf = new byte[0x40 + 0x40 + 24];
            if (!mem.Read(obj + (ulong)off.DpView, buf, buf.Length)) { detail = "unreadable"; return 0; }
            float[] f = new float[32];
            for (int i = 0; i < 32; i++) f[i] = BitConverter.ToSingle(buf, i * 4);
            Mat4 view = Mat4.FromArray(f, 0);
            Mat4 proj = Mat4.FromArray(f, 16);
            Viewport vp = new Viewport();
            vp.X = BitConverter.ToInt32(buf, 128); vp.Y = BitConverter.ToInt32(buf, 132);
            vp.Width = BitConverter.ToInt32(buf, 136); vp.Height = BitConverter.ToInt32(buf, 140);
            vp.MinZ = BitConverter.ToSingle(buf, 144); vp.MaxZ = BitConverter.ToSingle(buf, 148);
            int score = 0;
            if (view.LooksValid) score += 2;
            if (proj.LooksValid) score += 2;
            if (vp.LooksValid) score += 2;
            if (Math.Abs(proj.M15) < 1e-6f && Math.Abs(proj.M11) > 1e-6f) score += 1;
            detail = "view=" + view.LooksValid + " proj=" + proj.LooksValid + " vp=" + vp.LooksValid + " M11=" + proj.M11.ToString("F3") + " M15=" + proj.M15.ToString("F4") + " vp=[" + vp.X + "," + vp.Y + "," + vp.Width + "," + vp.Height + "]";
            return score;
        }

        private static void ScanAccessors(ProcessMemory mem, ModuleInfo mod, string label, Offsets off)
        {
            W("ACCESSORS in " + label + " base=" + Hex(mod.Base) + " size=" + Hex(mod.Size));
            const int CH = 64 * 1024;
            byte[] buf = new byte[CH + 32];
            ulong addr = mod.Base, end = mod.Base + mod.Size;
            int guard = 0, matches = 0, pages = 0, pageFails = 0;
            while (addr < end && guard++ < 200000)
            {
                ulong rbase, rsize; uint prot, state;
                if (!mem.QueryRegion(addr, out rbase, out rsize, out prot, out state)) break;
                ulong rend = rbase + rsize; if (rend <= addr) break; if (rend > end) rend = end;
                if (state == Native.MEM_COMMIT && ProcessMemory.IsExecutableProtect(prot) && ProcessMemory.IsReadableProtect(prot))
                {
                    ulong pos = rbase > addr ? rbase : addr;
                    int carry = 0;
                    while (pos < rend)
                    {
                        int want = (int)Math.Min((ulong)CH, rend - pos);
                        if (!mem.Read(pos, buf, carry, want))
                        {
                            // page-by-page fallback
                            ulong p2 = pos; int got = 0;
                            while (p2 < pos + (ulong)want)
                            {
                                int n = (int)Math.Min((ulong)4096, pos + (ulong)want - p2);
                                if (!mem.Read(p2, buf, carry + got, n)) { pageFails++; break; }
                                got += n; p2 += (ulong)n; pages++;
                            }
                            if (got == 0) { pos += 4096; carry = 0; continue; }
                            want = got;
                        }
                        int total = carry + want;
                        for (int i = 0; i + 20 <= total; i++)
                        {
                            if (buf[i] != 0x4C || buf[i + 1] != 0x8D || buf[i + 2] != 0x05) continue;
                            int d1 = BitConverter.ToInt32(buf, i + 3);
                            ulong va1 = pos - (ulong)carry + (ulong)i;
                            ulong strVa = unchecked(va1 + 7UL + (ulong)(long)d1);
                            if (strVa < mod.Base || strVa >= mod.Base + mod.Size) continue;
                            // look for lea rdx, [rip+..] in the next 16 bytes
                            int rd = -1;
                            for (int j = 7; j + 7 <= 24 && i + j + 7 <= total; j++)
                            {
                                if (buf[i + j] == 0x48 && buf[i + j + 1] == 0x8D && buf[i + j + 2] == 0x15) { rd = j; break; }
                            }
                            if (rd < 0) continue;
                            int d2 = BitConverter.ToInt32(buf, i + rd + 3);
                            ulong va2 = va1 + (ulong)rd;
                            ulong objVa = unchecked(va2 + 7UL + (ulong)(long)d2);
                            if (objVa < mod.Base || objVa >= mod.Base + mod.Size) continue;
                            // next bytes should contain a call [reg+20h] (FF 50/90/51/91 20 or FF 90.. 20 00 00 00)
                            bool callOk = false;
                            int k = rd + 7;
                            for (int j = k; j + 2 <= 30 && i + j + 2 <= total; j++)
                            {
                                if (buf[i + j] == 0xFF && (buf[i + j + 1] == 0x50 || buf[i + j + 1] == 0x51 || buf[i + j + 1] == 0x52 || buf[i + j + 1] == 0x53) && buf[i + j + 2] == 0x20) { callOk = true; break; }
                                if (buf[i + j] == 0xFF && (buf[i + j + 1] & 0xF8) == 0x90 && i + j + 6 <= total && buf[i + j + 2] == 0x20 && buf[i + j + 3] == 0 && buf[i + j + 4] == 0 && buf[i + j + 5] == 0) { callOk = true; break; }
                            }
                            if (!callOk) continue;
                            string str = Context(mem, strVa, 32);
                            string ds, dd; int ss = ScoreShellDirect(mem, off, objVa, out ds); int sd = ScoreDrawPrimDirect(mem, off, objVa, out dd);
                            matches++;
                            W("  accessor at " + Hex(va1) + " (" + label + "+0x" + (va1 - mod.Base).ToString("X") + ") str@" + Hex(strVa) + "='" + str + "' obj=" + Hex(objVa) + " (" + label + "+0x" + (objVa - mod.Base).ToString("X") + ") shell=" + ss + " [" + ds + "] drawprim=" + sd + " [" + dd + "]");
                        }
                        int nc = Math.Min(24, total);
                        Buffer.BlockCopy(buf, total - nc, buf, 0, nc);
                        carry = nc;
                        pos += (ulong)want;
                    }
                }
                addr = rend;
            }
            W("  accessors: matches=" + matches + " pagesRead=" + pages + " pageFails=" + pageFails);
        }

        private static void BruteGlobals(ProcessMemory mem, ModuleInfo mod, Offsets off, bool shellKind, string kind, ModuleInfo shell, ModuleInfo exe)
        {
            W("BRUTE " + kind + " in writable regions of " + mod.Name);
            HashSet<ulong> seen = new HashSet<ulong>();
            int pointers = 0, tried = 0, printed = 0;
            ulong addr = mod.Base, end = mod.Base + mod.Size;
            int guard = 0;
            while (addr < end && guard++ < 200000)
            {
                ulong rbase, rsize; uint prot, state;
                if (!mem.QueryRegion(addr, out rbase, out rsize, out prot, out state)) { W("  query failed at " + Hex(addr)); break; }
                ulong rend = rbase + rsize;
                if (rend <= addr) break;
                if (rend > end) rend = end;
                uint p = prot & 0xFF;
                bool writable = state == Native.MEM_COMMIT && (p == Native.PAGE_READWRITE || p == Native.PAGE_WRITECOPY || p == Native.PAGE_EXECUTE_READWRITE || p == Native.PAGE_EXECUTE_WRITECOPY);
                if (writable)
                {
                    ulong pos = rbase > addr ? rbase : addr;
                    while (pos + 8 <= rend)
                    {
                        int want = (int)Math.Min((ulong)8192, rend - pos);
                        byte[] buf = new byte[want];
                        if (!mem.Read(pos, buf, want))
                        {
                            // page-by-page fallback
                            want = (int)Math.Min((ulong)4096, rend - pos);
                            if (!mem.Read(pos, buf, want)) { pos += 4096; continue; }
                        }
                        for (int o = 0; o + 8 <= want; o += 8)
                        {
                            ulong v = BitConverter.ToUInt64(buf, o);
                            if (v < 0x10000UL || v >= 0x00007FFFFFFFFFFFUL) continue;
                            // skip pointers into the two module images (strings, vtables, code)
                            if (shell != null && InMod(v, shell)) continue;
                            if (InMod(v, exe)) continue;
                            if (!seen.Add(v)) continue;
                            pointers++;
                            if (tried >= 4000) continue;
                            tried++;
                            int sc = shellKind ? Engine.ValidateShellGlobal(v, mem, off) : Engine.ValidateDrawPrimGlobal(v, mem, off);
                            if (sc >= 3)
                            {
                                ulong slot = pos + (ulong)o;
                                string extra = "";
                                if (shellKind)
                                {
                                    byte[] h = new byte[0x500];
                                    if (mem.Read(v, h, h.Length))
                                    {
                                        int ig = BitConverter.ToInt32(h, off.InGame), lid = BitConverter.ToInt32(h, off.LocalId);
                                        int nz = 0;
                                        for (int i = 0; i < off.MaxPlayers; i++) if (BitConverter.ToUInt64(h, off.EntitySlots + i * 8) != 0) nz++;
                                        extra = " inGame=" + ig + " localId=" + lid + " slotsNZ=" + nz;
                                    }
                                }
                                W("  cand " + kind + " slot=" + Hex(slot) + " (mod+0x" + (slot - mod.Base).ToString("X") + ") -> ptr=" + Hex(v) + " score=" + sc + extra);
                                printed++;
                            }
                        }
                        pos += (ulong)want;
                    }
                }
                addr = rend;
            }
            W("  " + kind + ": unique non-module pointers=" + pointers + " tried=" + tried + " printed=" + printed);
        }

        private static bool InMod(ulong v, ModuleInfo m)
        {
            return m != null && v >= m.Base && v < m.Base + m.Size;
        }

        private static void Coverage(ProcessMemory mem, ModuleInfo mod)
        {
            W("COVERAGE " + mod.Name + " base=" + Hex(mod.Base) + " size=" + Hex(mod.Size));
            ulong addr = mod.Base, end = mod.Base + mod.Size;
            int guard = 0, regions = 0, shown = 0, qfail = 0;
            ulong readable = 0, exec = 0, notReadable = 0;
            while (addr < end && guard++ < 200000)
            {
                ulong rbase, rsize; uint prot, state;
                if (!mem.QueryRegion(addr, out rbase, out rsize, out prot, out state))
                {
                    W("  QueryRegion FAILED at " + Hex(addr) + " (after " + regions + " regions)");
                    qfail++;
                    break;
                }
                if (rsize == 0) { W("  zero size at " + Hex(addr)); break; }
                ulong rend = rbase + rsize;
                if (rend <= addr) { W("  stuck at " + Hex(addr) + " rend=" + Hex(rend)); break; }
                if (rend > end) rend = end;
                regions++;
                bool rd = state == Native.MEM_COMMIT && ProcessMemory.IsReadableProtect(prot);
                if (rd) { readable += rend - addr; if (ProcessMemory.IsExecutableProtect(prot)) exec += rend - addr; }
                else notReadable += rend - addr;
                if (shown < 14)
                {
                    W("  region " + Hex(addr) + " size=" + Hex(rend - addr) + " prot=0x" + prot.ToString("X") + " state=0x" + state.ToString("X") + (rd ? " READ" : " skip") + (ProcessMemory.IsExecutableProtect(prot) ? " EXEC" : ""));
                    shown++;
                }
                addr = rend;
            }
            W("  regions=" + regions + " readable=" + readable + " exec=" + exec + " notReadable=" + notReadable + " endReached=" + (addr >= end));

            // Simulate the current Scanner.FindStringHits read pattern: region-size reads, 4MB skip on failure.
            ulong pos = mod.Base; int calls = 0, ok = 0, fail = 0; ulong okBytes = 0;
            byte[] buf = new byte[4 * 1024 * 1024 + 64];
            guard = 0;
            while (pos < end && guard++ < 200000)
            {
                ulong rbase, rsize; uint prot, state;
                if (!mem.QueryRegion(pos, out rbase, out rsize, out prot, out state)) break;
                ulong rend = rbase + rsize; if (rend <= pos) break; if (rend > end) rend = end;
                if (state == Native.MEM_COMMIT && ProcessMemory.IsReadableProtect(prot))
                {
                    ulong p = rbase > pos ? rbase : pos;
                    while (p < rend)
                    {
                        int want = (int)Math.Min(4UL * 1024 * 1024 + 64, rend - p);
                        calls++;
                        if (mem.Read(p, buf, want)) { ok++; okBytes += (ulong)want; p += 4UL * 1024 * 1024; }
                        else { fail++; p += 4UL * 1024 * 1024; }
                    }
                }
                pos = rend;
            }
            W("  legacy scanner read pattern: calls=" + calls + " ok=" + ok + " fail=" + fail + " okBytes=" + okBytes);
        }

        private static void ScanStrings(ProcessMemory mem, ModuleInfo mod, string[] needles, Dictionary<string, List<ulong>> hits)
        {
            Stopwatch sw = Stopwatch.StartNew();
            const int CH = 64 * 1024;
            const int OV = 32;
            byte[] buf = new byte[CH + OV];
            ulong addr = mod.Base, end = mod.Base + mod.Size;
            int guard = 0; int pageFails = 0; ulong readBytes = 0;
            string[] lower = new string[needles.Length];
            for (int i = 0; i < needles.Length; i++) lower[i] = needles[i].ToLowerInvariant();
            while (addr < end && guard++ < 200000)
            {
                ulong rbase, rsize; uint prot, state;
                if (!mem.QueryRegion(addr, out rbase, out rsize, out prot, out state)) { W("  ScanStrings query failed at " + Hex(addr)); break; }
                ulong rend = rbase + rsize; if (rend <= addr) break; if (rend > end) rend = end;
                if (state == Native.MEM_COMMIT && ProcessMemory.IsReadableProtect(prot))
                {
                    ulong pos = rbase > addr ? rbase : addr;
                    int carry = 0;
                    while (pos < rend)
                    {
                        int want = (int)Math.Min((ulong)CH, rend - pos);
                        if (!mem.Read(pos, buf, carry, want))
                        {
                            // fall back to one page at a time so a single non-resident page does not skip the run
                            ulong p2 = pos; int got = 0;
                            while (p2 < pos + (ulong)want)
                            {
                                int n = (int)Math.Min((ulong)4096, pos + (ulong)want - p2);
                                if (!mem.Read(p2, buf, carry + got, n)) { pageFails++; break; }
                                got += n; p2 += (ulong)n;
                            }
                            if (got == 0) { pos += 4096; carry = 0; continue; }
                            want = got;
                        }
                        readBytes += (ulong)want;
                        int total = carry + want;
                        string s = Encoding.GetEncoding(28591).GetString(buf, 0, total).ToLowerInvariant();
                        for (int ni = 0; ni < needles.Length; ni++)
                        {
                            string nl = lower[ni];
                            int p = 0;
                            while ((p = s.IndexOf(nl, p, StringComparison.Ordinal)) >= 0)
                            {
                                int absIdx = p - carry;
                                if (absIdx >= 0)
                                {
                                    ulong va = pos - (ulong)carry + (ulong)p;
                                    List<ulong> list = hits[needles[ni]];
                                    if (!list.Contains(va) && list.Count < 200) list.Add(va);
                                }
                                p++;
                            }
                        }
                        int nc = Math.Min(OV, total);
                        Buffer.BlockCopy(buf, total - nc, buf, 0, nc);
                        carry = nc;
                        pos += (ulong)want;
                    }
                }
                addr = rend;
            }
            sw.Stop();
            W("ScanStrings " + mod.Name + ": " + sw.ElapsedMilliseconds + " ms readBytes=" + readBytes + " pageFails=" + pageFails);
        }

        private static void DumpRange(ProcessMemory mem, ulong start, ulong end)
        {
            for (ulong a = start; a < end; a += 16)
            {
                byte[] b = new byte[16];
                if (mem.Read(a, b, 16)) HexBlock(a, b);
                else W("      " + Hex(a) + ": unreadable");
            }
        }

        private static void HexBlock(ulong start, byte[] b)
        {
            StringBuilder asc = new StringBuilder();
            for (int off = 0; off < b.Length; off += 16)
            {
                StringBuilder hx = new StringBuilder();
                asc.Length = 0;
                for (int j = 0; j < 16 && off + j < b.Length; j++)
                {
                    byte c = b[off + j];
                    hx.Append(c.ToString("X2")).Append(' ');
                    asc.Append(c >= 0x20 && c < 0x7F ? (char)c : '.');
                }
                W("      " + Hex(start + (ulong)off) + ": " + hx.ToString().PadRight(48) + " " + asc);
            }
        }

        private static void HexDump(ProcessMemory mem, ulong start, ulong end)
        {
            if (start >= end || end - start > 1024) return;
            byte[] b = new byte[end - start];
            if (!mem.Read(start, b, b.Length)) { W("      hex: unreadable at " + Hex(start)); return; }
            StringBuilder asc = new StringBuilder();
            for (int off = 0; off < b.Length; off += 16)
            {
                StringBuilder hx = new StringBuilder();
                asc.Length = 0;
                for (int j = 0; j < 16 && off + j < b.Length; j++)
                {
                    byte c = b[off + j];
                    hx.Append(c.ToString("X2")).Append(' ');
                    asc.Append(c >= 0x20 && c < 0x7F ? (char)c : '.');
                }
                W("      " + Hex(start + (ulong)off) + ": " + hx.ToString().PadRight(48) + " " + asc);
            }
        }

        private static void DumpWide(ProcessMemory mem, ulong addr, int before)
        {
            // string tables often sit inside a block of consecutive strings; print a window around it
            ulong start = addr > (ulong)before ? addr - (ulong)before : addr;
            int len = before * 2 + 80;
            byte[] b = new byte[len];
            if (!mem.Read(start, b, len)) { W("      wide: unreadable at " + Hex(start)); return; }
            StringBuilder asc = new StringBuilder();
            for (int i = 0; i < len; i++)
            {
                byte c = b[i];
                asc.Append(c >= 0x20 && c < 0x7F ? (char)c : '.');
            }
            string s = asc.ToString();
            for (int off = 0; off < s.Length; off += 120)
                W("      wide " + Hex(start + (ulong)off) + ": " + s.Substring(off, Math.Min(120, s.Length - off)));
        }

        private static string Context(ProcessMemory mem, ulong addr, int len)
        {
            byte[] b = new byte[len];
            if (!mem.Read(addr, b, len)) return "<unreadable>";
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < len; i++)
            {
                byte c = b[i];
                sb.Append(c >= 0x20 && c < 0x7F ? (char)c : '.');
            }
            return sb.ToString();
        }

        private static List<ulong> FindLeaXrefs(ProcessMemory mem, ModuleInfo mod, ulong strVa)
        {
            List<ulong> res = new List<ulong>();
            const int CH = 64 * 1024;
            byte[] buf = new byte[CH + 16];
            ulong addr = mod.Base, end = mod.Base + mod.Size;
            int guard = 0;
            while (addr < end && guard++ < 200000)
            {
                ulong rbase, rsize; uint prot, state;
                if (!mem.QueryRegion(addr, out rbase, out rsize, out prot, out state)) break;
                ulong rend = rbase + rsize; if (rend <= addr) break; if (rend > end) rend = end;
                if (state == Native.MEM_COMMIT && ProcessMemory.IsExecutableProtect(prot) && ProcessMemory.IsReadableProtect(prot))
                {
                    ulong pos = rbase > addr ? rbase : addr;
                    int carry = 0;
                    while (pos < rend)
                    {
                        int want = (int)Math.Min((ulong)CH, rend - pos);
                        if (!mem.Read(pos, buf, carry, want))
                        {
                            pos += 4096; carry = 0; continue;
                        }
                        int total = carry + want;
                        for (int i = 0; i + 7 <= total; i++)
                        {
                            if ((buf[i] & 0xF8) != 0x48) continue;
                            if (buf[i + 1] != 0x8D) continue;
                            if ((buf[i + 2] & 0xC7) != 0x05) continue;
                            int disp = BitConverter.ToInt32(buf, i + 3);
                            ulong insnVa = pos - (ulong)carry + (ulong)i;
                            ulong tgt = unchecked(insnVa + 7UL + (ulong)(long)disp);
                            if (tgt == strVa)
                            {
                                if (!res.Contains(insnVa) && res.Count < 64) res.Add(insnVa);
                            }
                        }
                        int nc = Math.Min(16, total);
                        Buffer.BlockCopy(buf, total - nc, buf, 0, nc);
                        carry = nc;
                        pos += (ulong)want;
                    }
                }
                addr = rend;
            }
            return res;
        }
    }
}
