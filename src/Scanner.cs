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
    ///   registration string ("IClientShell.Default") -> RIP-relative LEA xref -> the real
    ///   interface-creation idiom
    ///       lea r8,  "I....Default"          (4C 8D 05 disp32)
    ///       lea rdx, [rip+global]            (48 8D 15 disp32)
    ///       call    qword ptr [rax+20h]      (FF 50 20)
    ///   -> validated pointer stored in that global.
    /// The interface-name tables look similar (lea rdx, name ; mov [rip+], rdx ; mov dword [rip+], 4)
    /// and are deliberately ignored.
    ///
    /// Reading is page-resilient: the kernel backend can only read resident pages, so a bulk chunk
    /// that crosses one non-resident page fails as a whole. Every failed chunk falls back to reading
    /// one page at a time and simply skipping the unreadable pages instead of skipping 64 KB..4 MB.
    /// </summary>
    public static class Scanner
    {
        private const int CHUNK = 64 * 1024;
        private const int STRING_OVERLAP = 64;
        private const int CODE_OVERLAP = 16;

        public static ScanResult Resolve(ProcessMemory mem, IList<ModuleInfo> modules, string needle, Func<ulong, int> validator)
        {
            ScanResult result = new ScanResult();
            byte[] pattern = Encoding.ASCII.GetBytes(needle);
            List<GlobalCandidate> all = new List<GlobalCandidate>();
            Dictionary<ulong, GlobalCandidate> byVa = new Dictionary<ulong, GlobalCandidate>();

            try { mem.ClearXlat(); } catch { }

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

                int tableSkipped = 0, nonAccessor = 0;
                for (int xi = 0; xi < xrefs.Count; xi++)
                {
                    ulong xrefVa = xrefs[xi];
                    byte[] code = new byte[64];
                    if (!mem.Read(xrefVa, code, code.Length))
                    {
                        if (!ReadRetry(mem, xrefVa, code, code.Length, 3)) continue;
                    }
                    int reg0;
                    if (!DecodeLea(code, 0, out reg0)) continue;

                    // Table-init entry: lea rdx, name ; mov [rip+disp], rdx ; mov dword [rip+disp], 4
                    if (reg0 == 2 && code.Length >= 14 && code[7] == 0x48 && code[8] == 0x89 && code[9] == 0x15)
                    {
                        tableSkipped++;
                        continue;
                    }

                    // Interface-creation call site: name is loaded into r8 (first argument).
                    if (reg0 != 8)
                    {
                        nonAccessor++;
                        continue;
                    }

                    bool foundHere = false;
                    int scanLast = Math.Min(32, code.Length - 7);
                    for (int j = 7; j <= scanLast; j++)
                    {
                        int r2;
                        if (!DecodeLea(code, j, out r2)) continue;
                        if (r2 != 2) continue; // the global is passed in rdx
                        int disp = BitConverter.ToInt32(code, j + 3);
                        ulong insnVa = xrefVa + (ulong)j;
                        ulong target = unchecked(insnVa + 7UL + (ulong)(long)disp);
                        if (target < mod.Base || target >= mod.Base + mod.Size) continue;
                        if (hitSet.Contains(target)) continue;
                        int callAt = FindIfaceCall(code, j + 7, code.Length);
                        if (callAt < 0) continue;

                        GlobalCandidate cand;
                        if (byVa.TryGetValue(target, out cand))
                        {
                            if (!cand.Note.Contains("accessor@" + xrefVa.ToString("X")))
                            {
                                cand.Score += 1;
                                cand.Note += " accessor@" + xrefVa.ToString("X");
                            }
                            foundHere = true;
                            continue;
                        }

                        cand = new GlobalCandidate();
                        cand.Module = mod.Name;
                        cand.GlobalVa = target;
                        cand.GlobalRva = target - mod.Base;
                        cand.Reg = "rdx";
                        cand.Score = 5; // lea r8 name + lea rdx global + call [reg+20h]: the engine's interface accessor
                        cand.Note = "iface-accessor@" + xrefVa.ToString("X") + " ";

                        if (IsWritableData(mem, target)) cand.Score += 1;

                        int vs = 0;
                        if (validator != null)
                        {
                            vs = validator(target);
                            if (vs > 0) cand.Score += vs;
                        }
                        cand.Validated = true; // structural match is unambiguous; data page may just be paged out right now
                        cand.Note += "validator=" + vs + (vs >= 4 ? " (validated)" : " (deferred)");
                        byVa[target] = cand;
                        all.Add(cand);
                        foundHere = true;
                    }
                    if (!foundHere) nonAccessor++;
                }
                if (tableSkipped > 0 || nonAccessor > 0)
                    result.Trace.Add("  xrefs skipped: " + tableSkipped + " table-init, " + nonAccessor + " non-accessor");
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

        private static bool IsWritableData(ProcessMemory mem, ulong addr)
        {
            ulong rbase, rsize;
            uint prot, state;
            if (!mem.QueryRegion(addr, out rbase, out rsize, out prot, out state)) return false;
            if (state != Native.MEM_COMMIT) return false;
            uint p = prot & 0xFF;
            return p == Native.PAGE_READWRITE || p == Native.PAGE_WRITECOPY
                || p == Native.PAGE_EXECUTE_READWRITE || p == Native.PAGE_EXECUTE_WRITECOPY;
        }

        /// <summary>Decode a RIP-relative LEA (48/4C 8D modrm=00 reg rm=101 disp32) at buf[i].</summary>
        private static bool DecodeLea(byte[] buf, int i, out int reg)
        {
            reg = 0;
            if (i < 0 || i + 7 > buf.Length) return false;
            byte rex = buf[i];
            if ((rex & 0xF8) != 0x48) return false; // REX.W (optionally with R/X/B)
            if (buf[i + 1] != 0x8D) return false;
            byte modrm = buf[i + 2];
            if ((modrm & 0xC7) != 0x05) return false; // mod=00, rm=101 -> RIP-relative
            reg = ((modrm >> 3) & 7) + ((rex & 4) != 0 ? 8 : 0);
            return true;
        }

        /// <summary>Find a `call qword ptr [reg+20h]` (FF /2 with disp8 0x20 or disp32 0x20) in buf[start..end).</summary>
        private static int FindIfaceCall(byte[] buf, int start, int end)
        {
            for (int k = start; k + 2 <= end; k++)
            {
                if (buf[k] != 0xFF) continue;
                byte modrm = buf[k + 1];
                if ((modrm & 0x38) != 0x10) continue; // /2 = call
                int mod = (modrm >> 6) & 3;
                if (mod == 1)
                {
                    if (k + 2 < end && buf[k + 2] == 0x20) return k;
                }
                else if (mod == 2)
                {
                    if (k + 5 < end && buf[k + 2] == 0x20 && buf[k + 3] == 0 && buf[k + 4] == 0 && buf[k + 5] == 0) return k;
                }
            }
            return -1;
        }

        private static bool ReadRetry(ProcessMemory mem, ulong addr, byte[] buf, int len, int tries)
        {
            for (int i = 0; i < tries; i++)
            {
                if (mem.Read(addr, buf, len)) return true;
                try { mem.ClearXlat(); } catch { }
            }
            return false;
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
                    int carry = 0;
                    while (pos < rend)
                    {
                        int avail = (int)Math.Min((ulong)CHUNK, rend - pos);
                        if (mem.Read(pos, buf, carry, avail))
                        {
                            int total = carry + avail;
                            ScanStringBuffer(buf, total, pos - (ulong)carry, pattern, hits);
                            carry = Math.Min(STRING_OVERLAP, total);
                            Buffer.BlockCopy(buf, total - carry, buf, 0, carry);
                            pos += (ulong)avail;
                        }
                        else
                        {
                            // Bulk read crossed a non-resident page: read page by page and keep going.
                            ulong pend = pos + (ulong)avail;
                            while (pos < pend)
                            {
                                int n = (int)Math.Min((ulong)4096, pend - pos);
                                if (mem.Read(pos, buf, carry, n))
                                {
                                    int total = carry + n;
                                    ScanStringBuffer(buf, total, pos - (ulong)carry, pattern, hits);
                                    carry = Math.Min(STRING_OVERLAP, total);
                                    Buffer.BlockCopy(buf, total - carry, buf, 0, carry);
                                }
                                else
                                {
                                    carry = 0;
                                }
                                pos += (ulong)n;
                            }
                        }
                        if (hits.Count >= 64) return hits;
                    }
                }
                addr = rend;
            }
            return hits;
        }

        private static void ScanStringBuffer(byte[] buf, int total, ulong baseVa, byte[] pattern, List<ulong> hits)
        {
            int last = total - pattern.Length;
            if (last < 0) return;
            int start = 0;
            while (start <= last)
            {
                int idx = IndexOf(buf, pattern, start, total);
                if (idx < 0 || idx > last) break;
                ulong va = baseVa + (ulong)idx;
                if (!hits.Contains(va))
                {
                    hits.Add(va);
                    if (hits.Count >= 64) return;
                }
                start = idx + 1;
            }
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
                    int carry = 0;
                    while (pos < rend)
                    {
                        int avail = (int)Math.Min((ulong)CHUNK, rend - pos);
                        if (mem.Read(pos, buf, carry, avail))
                        {
                            int total = carry + avail;
                            ScanXrefBuffer(buf, total, pos - (ulong)carry, targets, xrefs);
                            carry = Math.Min(CODE_OVERLAP, total);
                            Buffer.BlockCopy(buf, total - carry, buf, 0, carry);
                            pos += (ulong)avail;
                        }
                        else
                        {
                            ulong pend = pos + (ulong)avail;
                            while (pos < pend)
                            {
                                int n = (int)Math.Min((ulong)4096, pend - pos);
                                if (mem.Read(pos, buf, carry, n))
                                {
                                    int total = carry + n;
                                    ScanXrefBuffer(buf, total, pos - (ulong)carry, targets, xrefs);
                                    carry = Math.Min(CODE_OVERLAP, total);
                                    Buffer.BlockCopy(buf, total - carry, buf, 0, carry);
                                }
                                else
                                {
                                    carry = 0;
                                }
                                pos += (ulong)n;
                            }
                        }
                        if (xrefs.Count >= 256) return xrefs;
                    }
                }
                addr = rend;
            }
            return xrefs;
        }

        private static void ScanXrefBuffer(byte[] buf, int total, ulong baseVa, HashSet<ulong> targets, List<ulong> xrefs)
        {
            int last = total - 7;
            for (int i = 0; i <= last; i++)
            {
                byte rex = buf[i];
                if ((rex & 0xF8) != 0x48) continue;
                if (buf[i + 1] != 0x8D) continue;
                if ((buf[i + 2] & 0xC7) != 0x05) continue;
                int disp = BitConverter.ToInt32(buf, i + 3);
                ulong insnVa = baseVa + (ulong)i;
                ulong target = unchecked(insnVa + 7UL + (ulong)(long)disp);
                if (targets.Contains(target))
                {
                    if (!xrefs.Contains(insnVa)) xrefs.Add(insnVa);
                }
            }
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
