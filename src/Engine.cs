using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;

namespace CFESP
{
    public sealed class PlayerSnap
    {
        public string Name = "";
        public int ClientId;
        public int Team;
        public int Health = 100;
        public bool IsAlly;
        public Vec3 Head;
        public Vec3 Foot;
        public Vec3 Abs;
        public float Distance;      // metres
        public bool HasBones;
        public Vec3[] Bones;        // 19 entries in BONE_ORDER, or null
    }

    public sealed class Snapshot
    {
        public long Time;
        public bool Attached;
        public bool InGame;
        public bool LocalValid;
        public int LocalTeam;
        public int LocalId;
        public Vec3 LocalAbs;
        public bool LocalAlive;
        public bool DrawPrimValid;
        public Mat4 View;
        public Mat4 Proj;
        public Viewport Vp;
        public List<PlayerSnap> Players = new List<PlayerSnap>();
        public int EntityCount;      // non-null pPlayer slots found
    }

    /// <summary>Reads the game through the kernel backend and produces immutable snapshots for the renderer.</summary>
    public sealed class Engine
    {
        public const int MaxPlayers = 24;
        public static readonly int[] BoneOrder = { 6, 5, 4, 3, 1, 21, 22, 23, 25, 26, 27, 14, 15, 16, 17, 7, 8, 9, 10 };

        // Kernel backend: XIGNCODE3 denies usermode reads of the live game, so all game access goes
        // through KernelRw (see DriverHost/KernelRw) -> page-table walk -> one-shot PTE slots.
        private readonly ProcessMemory _mem = new ProcessMemory(true);
        private readonly Config _cfg;
        private readonly Offsets _off;
        private ModuleInfo _shellMod;
        private ModuleInfo _exeMod;
        private ulong _shellGlobalVa;
        private ulong _drawprimGlobalVa;
        private bool _globalsResolved;
        private string _status = "starting";
        private volatile Snapshot _current = new Snapshot();
        private int _pid;
        private int _resolveAttempts;

        // Diagnostics visible to the UI / self-test.
        public string ShellGlobalDesc = "-";
        public string DrawPrimGlobalDesc = "-";
        public string FailureDetail = "";
        public long UpdateCount;
        public long PlayersSeenTotal;
        public long LastSnapshotMs;

        public Engine(Config cfg)
        {
            _cfg = cfg;
            _off = cfg.Off;
        }

        public Snapshot Current { get { return _current; } }
        public string Status { get { return _status; } }
        public int Pid { get { return _pid; } }
        public bool GlobalsResolved { get { return _globalsResolved; } }
        public ModuleInfo ShellModule { get { return _shellMod; } }
        public ModuleInfo ExeModule { get { return _exeMod; } }
        public ulong ShellGlobalVa { get { return _shellGlobalVa; } }
        public ulong DrawPrimGlobalVa { get { return _drawprimGlobalVa; } }

        public static bool IsUserPointer(ulong p)
        {
            return p >= 0x10000UL && p < 0x00007FFFFFFFFFFFUL;
        }

        private void SetStatus(string s)
        {
            _status = s;
        }

        // ------------------------------------------------------------------
        // Reader loop (runs on its own thread)
        // ------------------------------------------------------------------

        public void Run(CancellationToken token)
        {
            long nextResolve = 0;
            int sleepMs = 1000;
            while (!token.IsCancellationRequested)
            {
                try
                {
                    if (!_mem.IsOpen)
                    {
                        _pid = _mem.FindProcessIdByName("crossfire.exe");
                        if (_pid == 0)
                        {
                            string le = _mem.LastLookupError ?? "";
                            if (le.Contains("RTCore64")) SetStatus("kernel driver not available (" + le + ")");
                            else SetStatus("waiting for crossfire.exe");
                            _current = new Snapshot();
                            sleepMs = 500;
                            Thread.Sleep(sleepMs);
                            continue;
                        }
                        if (!_mem.Open(_pid))
                        {
                            SetStatus("cannot open pid " + _pid + " via " + _mem.Backend + ": " + _mem.OpenError);
                            FailureDetail = _mem.OpenError;
                            _current = new Snapshot();
                            sleepMs = 2000;
                            Thread.Sleep(sleepMs);
                            continue;
                        }
                        Log.Info("Opened crossfire.exe pid=" + _pid + " via " + _mem.Backend + " dtb=0x" + _mem.Dtb.ToString("X") + " eprocess=0x" + _mem.Eprocess.ToString("X"));
                        _globalsResolved = false;
                        _resolveAttempts = 0;
                        nextResolve = 0;
                    }

                    long now = Environment.TickCount;
                    if (!_globalsResolved && now >= nextResolve)
                    {
                        nextResolve = now + 1500;
                        ResolveGlobals();
                    }

                    if (_globalsResolved)
                    {
                        Snapshot snap = BuildSnapshot();
                        _current = snap;
                        UpdateCount++;
                        LastSnapshotMs = now;
                    }
                    else
                    {
                        _current = new Snapshot();
                    }

                    // If the process died, reopen next iteration.
                    if (_pid != 0 && _mem.FindProcessIdByName("crossfire.exe") == 0)
                    {
                        // Game closed: unload the driver again so nothing is left active while waiting.
                        _pid = 0;
                        _mem.ReleaseKernel();
                        _globalsResolved = false;
                        SetStatus("waiting for crossfire.exe");
                    }
                }
                catch (Exception ex)
                {
                    Log.Error("reader: " + ex.Message);
                    FailureDetail = ex.Message;
                }
                sleepMs = Math.Max(5, 1000 / Math.Max(1, _cfg.DataHz));
                Thread.Sleep(sleepMs);
            }
            _mem.Dispose();
        }

        // ------------------------------------------------------------------
        // Global resolution
        // ------------------------------------------------------------------

        private void ResolveGlobals()
        {
            try
            {
                List<ModuleInfo> mods = _mem.EnumerateModules();
                _shellMod = FindModule(mods, "CShell_x64.dll");
                _exeMod = FindModule(mods, "crossfire.exe");
                if (_shellMod == null)
                {
                    SetStatus("attached pid " + _pid + ", waiting for CShell_x64.dll (" + mods.Count + " modules visible)");
                    FailureDetail = "CShell_x64.dll not in module list";
                    return;
                }
                if (_exeMod == null)
                {
                    SetStatus("attached pid " + _pid + ", waiting for crossfire.exe module");
                    FailureDetail = "crossfire.exe module not in module list";
                    return;
                }
                Log.Info("Modules: " + _shellMod.Name + " base=0x" + _shellMod.Base.ToString("X") + " size=0x" + _shellMod.Size.ToString("X")
                    + " | " + _exeMod.Name + " base=0x" + _exeMod.Base.ToString("X") + " size=0x" + _exeMod.Size.ToString("X"));

                SetStatus("resolving engine globals");
                _resolveAttempts++;
                bool verbose = _resolveAttempts <= 3;
                bool okShell = ResolveCore(_mem, _shellMod, "IClientShell.Default", _off.ShellGlobalRva, ValidateShellGlobal, verbose, out _shellGlobalVa, out ShellGlobalDesc);
                bool okDp = ResolveCore(_mem, _exeMod, "ILTDrawPrim.Default", _off.DrawprimGlobalRva, ValidateDrawPrimGlobal, verbose, out _drawprimGlobalVa, out DrawPrimGlobalDesc);

                if (!okShell || !okDp)
                {
                    _globalsResolved = false;
                    FailureDetail = (!okShell ? "shell global unresolved; " : "") + (!okDp ? "drawprim global unresolved" : "");
                    SetStatus("attached pid " + _pid + ", global scan failed (" + FailureDetail + ")");
                    Log.Warn("Resolve: " + FailureDetail);
                    return;
                }
                _globalsResolved = true;
                FailureDetail = "";
                Log.Info("Resolved shell global " + ShellGlobalDesc + ", drawprim global " + DrawPrimGlobalDesc);
                SetStatus("attached pid " + _pid);
            }
            catch (Exception ex)
            {
                FailureDetail = ex.Message;
                SetStatus("resolve error: " + ex.Message);
                Log.Error("ResolveGlobals: " + ex);
            }
        }

        private static ModuleInfo FindModule(List<ModuleInfo> mods, string name)
        {
            for (int i = 0; i < mods.Count; i++)
            {
                if (string.Equals(mods[i].Name, name, StringComparison.OrdinalIgnoreCase)) return mods[i];
            }
            return null;
        }

        private static bool ResolveCore(ProcessMemory mem, ModuleInfo mod, string needle, ulong cfgRva,
            Func<ulong, int> validator, bool verbose, out ulong globalVa, out string desc)
        {
            globalVa = 0;
            desc = "-";

            // 1) Configured RVA wins if it validates (useful once a build has been fingerprinted).
            if (cfgRva != 0)
            {
                ulong va = mod.Base + cfgRva;
                int vs = validator(va);
                if (vs >= 4)
                {
                    globalVa = va;
                    desc = "config rva 0x" + cfgRva.ToString("X") + " (" + mod.Name + "+0x" + cfgRva.ToString("X") + ", validated " + vs + ")";
                    return true;
                }
                Log.Warn("Configured RVA 0x" + cfgRva.ToString("X") + " for " + needle + " did not validate (score " + vs + "), scanning");
            }

            // 2) Live scan for the registration string inside the owning module.
            List<ModuleInfo> single = new List<ModuleInfo>();
            single.Add(mod);
            System.Diagnostics.Stopwatch sw = System.Diagnostics.Stopwatch.StartNew();
            ScanResult r = Scanner.Resolve(mem, single, needle, validator);
            sw.Stop();
            if (verbose)
            {
                Log.Info("scan " + needle + " in " + mod.Name + " took " + sw.ElapsedMilliseconds + " ms (" + r.Trace.Count + " trace lines)");
                for (int i = 0; i < r.Trace.Count; i++) Log.Info("  scan: " + r.Trace[i].Trim());
                if (r.Trace.Count == 0) Log.Info("  scan: no readable regions were enumerated at all (QueryRegion/Read failed)");
            }
            if (r.GlobalVa == 0)
            {
                Log.Warn(needle + ": " + r.Error);
                return false;
            }
            GlobalCandidate best = r.Candidates[0];
            if (!best.Validated)
            {
                Log.Warn(needle + ": best candidate at " + mod.Name + "+0x" + r.GlobalRva.ToString("X") + " did not validate (score " + best.Score + ")");
                desc = "unvalidated rva 0x" + r.GlobalRva.ToString("X");
                return false;
            }
            globalVa = r.GlobalVa;
            desc = "scanned rva 0x" + r.GlobalRva.ToString("X") + " (" + mod.Name + "+0x" + r.GlobalRva.ToString("X") + ", score " + best.Score + ")";
            return true;
        }

        /// <summary>Score a candidate address holding the LTClientShell* global pointer.</summary>
        public static int ValidateShellGlobal(ulong globalAddr, ProcessMemory mem, Offsets off)
        {
            int score = 0;
            ulong ptr;
            if (!mem.TryReadU64(globalAddr, out ptr)) return 0;
            if (!IsUserPointer(ptr)) return 0;
            if (!mem.IsReadableRegion(ptr)) return 0;
            score += 2;

            byte[] head = new byte[0x500];
            if (!mem.Read(ptr, head, head.Length)) return score;

            int inGame = BitConverter.ToInt32(head, off.InGame);
            int localId = BitConverter.ToInt32(head, off.LocalId);
            if (inGame == 0 || inGame == 1) score += 1;
            if (localId >= -1 && localId < 64) score += 1;
            if ((inGame == 0 || inGame == 1) && localId >= -1 && localId < 64) score += 1;

            // Entity slots: each is either 0 or a user pointer.
            bool slotsPlausible = true;
            bool anySlot = false;
            for (int i = 0; i < off.MaxPlayers; i++)
            {
                ulong p = BitConverter.ToUInt64(head, off.EntitySlots + i * 8);
                if (p != 0)
                {
                    anySlot = true;
                    if (!IsUserPointer(p))
                    {
                        slotsPlausible = false;
                        break;
                    }
                }
            }
            if (slotsPlausible) score += 2;
            if (anySlot) score += 1;
            return score;
        }

        public static int ValidateDrawPrimGlobal(ulong globalAddr, ProcessMemory mem, Offsets off)
        {
            int score = 0;
            ulong ptr;
            if (!mem.TryReadU64(globalAddr, out ptr)) return 0;
            if (!IsUserPointer(ptr) || !mem.IsReadableRegion(ptr)) return 0;
            score += 2;
            byte[] buf = new byte[0x40 + 0x40 + 24];
            if (!mem.Read(ptr + (ulong)off.DpView, buf, buf.Length)) return score;
            float[] f = new float[32];
            for (int i = 0; i < 32; i++) f[i] = BitConverter.ToSingle(buf, i * 4);
            Mat4 view = Mat4.FromArray(f, 0);
            Mat4 proj = Mat4.FromArray(f, 16);
            Viewport vp = new Viewport();
            vp.X = BitConverter.ToInt32(buf, 128);
            vp.Y = BitConverter.ToInt32(buf, 132);
            vp.Width = BitConverter.ToInt32(buf, 136);
            vp.Height = BitConverter.ToInt32(buf, 140);
            vp.MinZ = BitConverter.ToSingle(buf, 144);
            vp.MaxZ = BitConverter.ToSingle(buf, 148);
            if (view.LooksValid) score += 2;
            if (proj.LooksValid) score += 2;
            if (vp.LooksValid) score += 2;
            if (Math.Abs(proj.M15) < 1e-6f && Math.Abs(proj.M11) > 1e-6f) score += 1; // perspective projection signature
            return score;
        }

        private int ValidateShellGlobal(ulong a) { return ValidateShellGlobal(a, _mem, _off); }
        private int ValidateDrawPrimGlobal(ulong a) { return ValidateDrawPrimGlobal(a, _mem, _off); }

        // ------------------------------------------------------------------
        // Snapshot building
        // ------------------------------------------------------------------

        private Snapshot BuildSnapshot()
        {
            Snapshot s = new Snapshot();
            s.Time = Environment.TickCount;
            s.Attached = true;

            // --- shell pointer
            ulong shellPtr;
            if (!_mem.TryReadU64(_shellGlobalVa, out shellPtr) || !IsUserPointer(shellPtr))
            {
                SetStatus("attached pid " + _pid + ", shell pointer not readable");
                return s;
            }
            byte[] shell = new byte[0x500];
            if (!_mem.Read(shellPtr, shell, shell.Length))
            {
                SetStatus("attached pid " + _pid + ", shell read failed");
                return s;
            }
            int inGame = BitConverter.ToInt32(shell, _off.InGame);
            int localId = BitConverter.ToInt32(shell, _off.LocalId);
            s.LocalId = localId;
            s.InGame = inGame != 0;

            // --- drawprim matrices
            ulong dpPtr;
            if (_mem.TryReadU64(_drawprimGlobalVa, out dpPtr) && IsUserPointer(dpPtr))
            {
                byte[] dp = new byte[0x40 + 0x40 + 24];
                if (_mem.Read(dpPtr + (ulong)_off.DpView, dp, dp.Length))
                {
                    float[] f = new float[32];
                    for (int i = 0; i < 32; i++) f[i] = BitConverter.ToSingle(dp, i * 4);
                    Mat4 view = Mat4.FromArray(f, 0);
                    Mat4 proj = Mat4.FromArray(f, 16);
                    Viewport vp = new Viewport();
                    vp.X = BitConverter.ToInt32(dp, 128);
                    vp.Y = BitConverter.ToInt32(dp, 132);
                    vp.Width = BitConverter.ToInt32(dp, 136);
                    vp.Height = BitConverter.ToInt32(dp, 140);
                    vp.MinZ = BitConverter.ToSingle(dp, 144);
                    vp.MaxZ = BitConverter.ToSingle(dp, 148);
                    if (view.LooksValid && proj.LooksValid && vp.LooksValid)
                    {
                        s.View = view; s.Proj = proj; s.Vp = vp; s.DrawPrimValid = true;
                    }
                }
            }

            // --- entity slots
            ulong[] slots = new ulong[MaxPlayers];
            byte[] table = new byte[MaxPlayers * 8];
            if (_mem.Read(shellPtr + (ulong)_off.EntitySlots, table, table.Length))
            {
                for (int i = 0; i < MaxPlayers; i++) slots[i] = BitConverter.ToUInt64(table, i * 8);
            }

            // --- read players
            byte[] pbuf = new byte[_off.PlayerSize < 0x60 ? 0x60 : _off.PlayerSize];
            int localIndex = -1;
            for (int i = 0; i < MaxPlayers; i++)
            {
                if (!IsUserPointer(slots[i])) continue;
                if (!_mem.Read(slots[i], pbuf, pbuf.Length)) continue;
                s.EntityCount++;
                if (Convert.ToSByte(pbuf[_off.PlayerClientId]) == localId && localId >= 0) { localIndex = i; }
            }

            // Local team / position: from local player entry.
            if (localIndex >= 0)
            {
                _mem.Read(slots[localIndex], pbuf, pbuf.Length);
                ulong hObject = BitConverter.ToUInt64(pbuf, _off.PlayerObject);
                s.LocalTeam = Convert.ToSByte(pbuf[_off.PlayerTeam]);
                s.LocalId = localId;
                s.LocalValid = true;
                if (IsUserPointer(hObject))
                {
                    byte[] ob = new byte[16];
                    if (_mem.Read(hObject + (ulong)_off.ObjAbs, ob, 12))
                    {
                        s.LocalAbs = new Vec3(BitConverter.ToSingle(ob, 0), BitConverter.ToSingle(ob, 4), BitConverter.ToSingle(ob, 8));
                    }
                    ulong cfx = BitConverter.ToUInt64(pbuf, _off.PlayerCharFx);
                    byte[] deadBuf = new byte[1];
                    bool dead = false;
                    if (IsUserPointer(cfx) && _mem.Read(cfx + (ulong)_off.CharFxDead, deadBuf, 1)) dead = deadBuf[0] != 0;
                    s.LocalAlive = !_off.UseDeadFlag || !dead;
                }
            }
            else if (localId >= 0)
            {
                s.LocalValid = true;
                s.LocalTeam = 0;
                s.LocalAlive = true;
            }

            if (!s.InGame)
            {
                SetStatus("attached pid " + _pid + " (in menu)");
                return s;
            }
            if (!s.DrawPrimValid)
            {
                SetStatus("attached pid " + _pid + " (in game, drawprim not ready)");
                return s;
            }
            if (!s.LocalValid)
            {
                SetStatus("attached pid " + _pid + " (in game, local player not found)");
                return s;
            }

            bool wantBones = _cfg.Skeleton;

            for (int i = 0; i < MaxPlayers; i++)
            {
                if (!IsUserPointer(slots[i]) || i == localIndex) continue;
                if (!_mem.Read(slots[i], pbuf, pbuf.Length)) continue;

                int cid = Convert.ToSByte(pbuf[_off.PlayerClientId]);
                int team = Convert.ToSByte(pbuf[_off.PlayerTeam]);
                int health = BitConverter.ToInt32(pbuf, _off.PlayerHealth);
                ulong hObject = BitConverter.ToUInt64(pbuf, _off.PlayerObject);
                if (!IsUserPointer(hObject)) continue;
                if (localId >= 0 && cid == localId) continue;

                // dead flag
                ulong cfx = BitConverter.ToUInt64(pbuf, _off.PlayerCharFx);
                byte[] flag = new byte[1];
                bool dead = false;
                if (_off.UseDeadFlag && IsUserPointer(cfx) && _mem.Read(cfx + (ulong)_off.CharFxDead, flag, 1)) dead = flag[0] != 0;
                if (dead) continue;
                if (health <= 0) continue;

                byte[] ob = new byte[0x20];
                if (!_mem.Read(hObject + (ulong)_off.ObjFoot, ob, 0x18)) continue; // foot(0x8..), head(0x14..), abs(0x1BC..)
                Vec3 foot = new Vec3(BitConverter.ToSingle(ob, 0), BitConverter.ToSingle(ob, 4), BitConverter.ToSingle(ob, 8));
                Vec3 objHead = new Vec3(BitConverter.ToSingle(ob, 12), BitConverter.ToSingle(ob, 16), BitConverter.ToSingle(ob, 20));
                byte[] ab = new byte[12];
                Vec3 abs = foot;
                if (_mem.Read(hObject + (ulong)_off.ObjAbs, ab, 12))
                    abs = new Vec3(BitConverter.ToSingle(ab, 0), BitConverter.ToSingle(ab, 4), BitConverter.ToSingle(ab, 8));
                if (!foot.IsFinite || !abs.IsFinite) continue;

                PlayerSnap p = new PlayerSnap();
                p.ClientId = cid;
                p.Team = team;
                p.Health = health;
                p.IsAlly = s.LocalTeam != 0 && team == s.LocalTeam;
                p.Foot = foot;
                p.Abs = abs;
                p.Head = objHead.IsFinite && !objHead.IsZero ? objHead : foot;

                // bone array pointer
                ulong bonePtr;
                Vec3[] bones = null;
                Vec3 headFromBone = new Vec3(0, 0, 0);
                bool haveHeadBone = false;
                bool haveAllBones = false;
                if (_mem.TryReadU64(hObject + (ulong)_off.ObjBones, out bonePtr) && IsUserPointer(bonePtr))
                {
                    int stride = _off.BoneStride;
                    int count = BoneOrder.Length;
                    byte[] mbuf = new byte[0x40];
                    if (wantBones)
                    {
                        bones = new Vec3[count];
                        haveAllBones = true;
                        for (int b = 0; b < count; b++)
                        {
                            if (!_mem.Read(bonePtr + (ulong)((long)BoneOrder[b] * stride), mbuf, 0x40)) { haveAllBones = false; break; }
                            Vec3 bp = new Vec3(BitConverter.ToSingle(mbuf, 12), BitConverter.ToSingle(mbuf, 28), BitConverter.ToSingle(mbuf, 44));
                            if (!bp.IsFinite) { haveAllBones = false; break; }
                            bones[b] = bp;
                        }
                    }
                    if (_mem.Read(bonePtr + (ulong)((long)_off.BoneHead * stride), mbuf, 0x40))
                    {
                        headFromBone = new Vec3(BitConverter.ToSingle(mbuf, 12), BitConverter.ToSingle(mbuf, 28), BitConverter.ToSingle(mbuf, 44));
                        haveHeadBone = headFromBone.IsFinite && !headFromBone.IsZero;
                    }
                }
                if (haveHeadBone) p.Head = headFromBone;
                if (wantBones && haveAllBones)
                {
                    p.Bones = bones;
                    p.HasBones = true;
                }

                if (s.LocalAbs.IsFinite && !s.LocalAbs.IsZero)
                    p.Distance = Vec3.Distance(abs, s.LocalAbs) / 100f;
                else
                    p.Distance = 0f;

                p.Name = DecodeName(pbuf, _off.PlayerName, _off.PlayerNameLen, cid);
                s.Players.Add(p);
            }

            PlayersSeenTotal += s.Players.Count;
            SetStatus("attached pid " + _pid + " | players " + s.Players.Count + " | local " + s.LocalId + " team " + s.LocalTeam);
            return s;
        }

        private static string DecodeName(byte[] buf, int offset, int len, int cid)
        {
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < len && offset + i < buf.Length; i++)
            {
                byte b = buf[offset + i];
                if (b == 0) break;
                if (b >= 0x20 && b < 0x7F) sb.Append((char)b);
                else if (b >= 0x80) sb.Append((char)b); // shown via GDI+ generic fallback font
            }
            string str = sb.ToString().Trim();
            if (str.Length == 0) str = "Player" + cid;
            return str;
        }
    }
}
