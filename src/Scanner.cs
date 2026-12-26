using System;
using System.Collections.Generic;
using System.Text;

namespace CFESP
{
    public sealed class GlobalCandidate
    {
        public string Module = "";
        public ulong GlobalVa;
        public ulong GlobalRva;
        public string Reg = "";
        public int Score;
        public bool Validated;
        public string Note = "";
    }

    public sealed class ScanResult
    {
        public ulong GlobalVa;
        public ulong GlobalRva;
        public bool Validated;
        public bool FromConfig;
        public string ModuleName = "";
        public string Error = "";
        public List<GlobalCandidate> Candidates = new List<GlobalCandidate>();
        public List<string> Trace = new List<string>();
    }

    /// <summary>
    /// Resolves engine globals without a fixed RVA table:
    ///   registration string ("IClientShell.Default") -> RIP-relative LEA xref -> adjacent
    ///   LEA of a global pointer (usually rdx) -> validated pointer.
    /// The same idea the public CrossFire DMA project uses, done on a live process image.
    /// </summary>
    public static class Scanner
    {
        private const int CHUNK = 4 * 1024 * 1024;
        private const int STRING_OVERLAP = 64;
        private const int CODE_OVERLAP = 16;

        public static ScanResult Resolve(ProcessMemory mem, IList<ModuleInfo> modules, string needle, Func<ulong, int> validator)
        {
            ScanResult result = new ScanResult();
            byte[] pattern = Encoding.ASCII.GetBytes(needle);
            List<GlobalCandidate> all = new List<GlobalCandidate>();
            Dictionary<ulong, GlobalCandidate> byVa = new Dictionary<ulong, GlobalCandidate>();

            for (int mi = 0; mi < modules.Count; mi++)
            {
                ModuleInfo mod = modules[mi];
                if (mod.Base == 0 || mod.Size < 0x1000) continue;
                result.Trace.Add("module " + mod.Name + " base=0x" + mod.Base.ToString("X") + " size=0x" + mod.Size.ToString("X"));
                List<ulong> hits = FindStringHits(mem, mod.Base, mod.Size, pattern);
                if (hits.Count == 0)
                {
                    result.Trace.Add("  string \"" + needle + "\": not present in readable regions");
                    continue;
                }
                HashSet<ulong> hitSet = new HashSet<ulong>(hits);
                result.Trace.Add("  string \"" + needle + "\": " + hits.Count + " hit(s): " + JoinHex(hits, 6));

                List<ulong> xrefs = FindLeaXrefs(mem, mod.Base, mod.Size, hitSet);
                result.Trace.Add("  rip-relative LEA xrefs: " + xrefs.Count + (xrefs.Count > 0 ? " -> " + JoinHex(xrefs, 8) : ""));

                for (int xi = 0; xi < xrefs.Count; xi++)
                {
                    ulong xrefVa = xrefs[xi];
                    byte[] code = new byte[48];
                    if (!mem.Read(xrefVa, code, code.Length)) continue;
                    for (int i = 1; i + 7 <= code.Length; i++)
                    {
                        if ((code[i] & 0xF8) != 0x48) continue;
                        if (code[i + 1] != 0x8D) continue;
                        byte modrm = code[i + 2];
                        if ((modrm & 0xC7) != 0x05) continue;
                        int disp = BitConverter.ToInt32(code, i + 3);
                        ulong insnVa = xrefVa + (ulong)i;
                        ulong target = unchecked(insnVa + 7UL + (ulong)(long)disp);
                        if (target < mod.Base || target >= mod.Base + mod.Size) continue;
                        if (hitSet.Contains(target)) continue;

                        int reg = (modrm >> 3) & 7;
                        if ((code[i] & 4) != 0) reg += 8;

                        GlobalCandidate cand;
                        if (!byVa.TryGetValue(target, out cand))
                        {
                            cand = new GlobalCandidate();
                            cand.Module = mod.Name;
                            cand.GlobalVa = target;
                            cand.GlobalRva = target - mod.Base;
                            cand.Reg = RegName(reg);
                            cand.Score = 0;

                            // Adjacent call through the object's vtable (the standard registration idiom):
                            //   lea r8, "I...Default" ; lea rdx, global ; call qword ptr [rax+20h]
                            int after = i + 7;
                            if (after + 3 <= code.Length && code[after] == 0xFF && (code[after + 1] == 0x50 || code[after + 1] == 0x90))
                            {
                                cand.Score += 2;
                                cand.Note += "vtable-call ";
                            }
                            if (reg == 2) cand.Score += 1; // rdx is the usual second argument

                            ulong rbase, rsize;
                            uint prot, state;
                            if (mem.QueryRegion(target, out rbase, out rsize, out prot, out state))
                            {
                                uint p = prot & 0xFF;
                                if (state == Native.MEM_COMMIT && (p == Native.PAGE_READWRITE || p == Native.PAGE_WRITECOPY || p == Native.PAGE_EXECUTE_READWRITE || p == Native.PAGE_EXECUTE_WRITECOPY))
                                {
                                    cand.Score += 1;
                                }
                            }

                            if (validator != null)
                            {
                                int vs = validator(target);
                                if (vs > 0) cand.Score += vs;
                                if (vs >= 4)
                                {
                                    cand.Validated = true;
                                    cand.Note += "validated(score=" + vs + ")";
                                }
                                else
                                {
                                    cand.Note += "unvalidated(" + vs + ")";
                                }
                            }
                            byVa[target] = cand;
                            all.Add(cand);
                        }
                        else if (reg == 2 && !cand.Note.Contains("rdx"))
                        {
                            cand.Score += 1;
                            cand.Note += "rdx";
                        }
                    }
                }
            }

            all.Sort(delegate(GlobalCandidate a, GlobalCandidate b) { return b.Score.CompareTo(a.Score); });
            result.Candidates = all;
            for (int i = 0; i < all.Count; i++)
            {
                GlobalCandidate c = all[i];
                result.Trace.Add("  candidate " + c.Module + "+0x" + c.GlobalRva.ToString("X") + " reg=" + c.Reg + " score=" + c.Score + " " + c.Note);
            }
            if (all.Count > 0)
            {
                result.GlobalVa = all[0].GlobalVa;
                result.GlobalRva = all[0].GlobalRva;
                result.Validated = all[0].Validated;
                result.ModuleName = all[0].Module;
            }
            else
            {
                result.Error = "no candidate found";
            }
            return result;
        }

        public static List<ulong> FindStringHits(ProcessMemory mem, ulong modBase, ulong modSize, byte[] pattern)
        {
            List<ulong> hits = new List<ulong>();
            ulong end = modBase + modSize;
            byte[] buf = new byte[CHUNK + STRING_OVERLAP];
            ulong addr = modBase;
            int guard = 0;
            while (addr < end && guard++ < 100000)
            {
                ulong rbase, rsize;
                uint prot, state;
                if (!mem.QueryRegion(addr, out rbase, out rsize, out prot, out state)) break;
                ulong rend = rbase + rsize;
                if (rend <= addr) break;
                if (rend > end) rend = end;
                if (state == Native.MEM_COMMIT && ProcessMemory.IsReadableProtect(prot))
                {
                    ulong pos = rbase > addr ? rbase : addr;
                    while (pos < rend)
                    {
                        ulong remain = rend - pos;
                        int want = (int)Math.Min((ulong)(CHUNK + STRING_OVERLAP), remain);
                        if (!mem.Read(pos, buf, want))
                        {
                            pos += CHUNK;
                            continue;
                        }
                        int limit = (int)Math.Min((ulong)CHUNK, remain);
                        int last = want - pattern.Length;
                        int i = 0;
                        while (i <= last)
                        {
                            int idx = IndexOf(buf, pattern, i, last + 1);
                            if (idx < 0) break;
                            if (idx >= limit) break;
                            hits.Add(pos + (ulong)idx);
                            if (hits.Count >= 64) return hits;
                            i = idx + 1;
                        }
                        pos += CHUNK;
                    }
                }
                addr = rend;
            }
            return hits;
        }

        public static List<ulong> FindLeaXrefs(ProcessMemory mem, ulong modBase, ulong modSize, HashSet<ulong> targets)
        {
            List<ulong> xrefs = new List<ulong>();
            ulong end = modBase + modSize;
            byte[] buf = new byte[CHUNK + CODE_OVERLAP];
            ulong addr = modBase;
            int guard = 0;
            while (addr < end && guard++ < 100000)
            {
                ulong rbase, rsize;
                uint prot, state;
                if (!mem.QueryRegion(addr, out rbase, out rsize, out prot, out state)) break;
                ulong rend = rbase + rsize;
                if (rend <= addr) break;
                if (rend > end) rend = end;
                if (state == Native.MEM_COMMIT && ProcessMemory.IsExecutableProtect(prot) && ProcessMemory.IsReadableProtect(prot))
                {
                    ulong pos = rbase > addr ? rbase : addr;
                    while (pos < rend)
                    {
                        ulong remain = rend - pos;
                        int want = (int)Math.Min((ulong)(CHUNK + CODE_OVERLAP), remain);
                        if (!mem.Read(pos, buf, want))
                        {
                            pos += CHUNK;
                            continue;
                        }
                        int limit = (int)Math.Min((ulong)CHUNK, remain);
                        int last = want - 7;
                        if (last > limit - 1) last = limit - 1;
                        for (int i = 0; i <= last; i++)
                        {
                            byte rex = buf[i];
                            if ((rex & 0xF8) != 0x48) continue;
                            if (buf[i + 1] != 0x8D) continue;
                            if ((buf[i + 2] & 0xC7) != 0x05) continue;
                            int disp = BitConverter.ToInt32(buf, i + 3);
                            ulong next = pos + (ulong)i + 7UL;
                            ulong target = unchecked(next + (ulong)(long)disp);
                            if (targets.Contains(target))
                            {
                                xrefs.Add(pos + (ulong)i);
                                if (xrefs.Count >= 64) return xrefs;
                            }
                        }
                        pos += CHUNK;
                    }
                }
                addr = rend;
            }
            return xrefs;
        }

        private static int IndexOf(byte[] haystack, byte[] needle, int start, int endExclusive)
        {
            int n = needle.Length;
            int last = endExclusive - n;
            if (last < start) return -1;
            byte first = needle[0];
            for (int i = start; i <= last; i++)
            {
                if (haystack[i] != first) continue;
                int j = 1;
                while (j < n && haystack[i + j] == needle[j]) j++;
                if (j == n) return i;
            }
            return -1;
        }

        private static string RegName(int reg)
        {
            string[] n = { "rax", "rcx", "rdx", "rbx", "rsp", "rbp", "rsi", "rdi", "r8", "r9", "r10", "r11", "r12", "r13", "r14", "r15" };
            if (reg >= 0 && reg < n.Length) return n[reg];
            return "r?";
        }

        private static string JoinHex(List<ulong> values, int max)
        {
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < values.Count && i < max; i++)
            {
                if (i > 0) sb.Append(", ");
                sb.Append("0x").Append(values[i].ToString("X"));
            }
            if (values.Count > max) sb.Append(", ...");
            return sb.ToString();
        }
    }
}
