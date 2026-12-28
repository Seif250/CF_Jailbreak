using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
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
        public bool IsEnemy;        // true only when the player is confirmed to be on the other team
        public bool IsAlive { get { return Health > 0; } }
        public Vec3 Head;
        public Vec3 Foot;
        public Vec3 Abs;
        public Vec3 Velocity;       // smoothed world velocity (units/sec) for render prediction
        public float WalkPhase;     // accumulated distance phase for limb swing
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
        public bool HasEye;
        public Vec3 Eye;             // camera eye position (world)
        public bool DrawPrimValid;
        public Mat4 View;
        public Mat4 Proj;
        public Viewport Vp;
        public List<PlayerSnap> Players = new List<PlayerSnap>();
        public int EntityCount;      // non-null pPlayer slots found
        public int ShellLocalId = -1; // LTClientShell.LocalId (0x4DC): local player's slot / ClientID
        public int ActiveCount;      // active slots with hp>0 and a CharacFX pointer
        public int WithFootCount;    // active slots with a plausible world foot position
        public int PoisonCount;      // slots whose CharacFX posA is the local first-person sentinel
        public int LocalBy;          // 0 none, 1 poison sentinel, 2 camera-nearest, 3 shell LocalId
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
        private ModuleInfo _objMod;
        private ulong _shellGlobalVa;
        private ulong _drawprimGlobalVa;
        private bool _globalsResolved;
        private bool _shellResolved;
        private bool _drawprimResolved;
        private string _status = "starting";
        private volatile Snapshot _current = new Snapshot();
        private int _pid;
        private int _resolveAttempts;
        private long _lastStateLogSec = -1;
        private bool _playerDiagDumped;
        private Dictionary<ulong, SlotLayout> _layoutCache = new Dictionary<ulong, SlotLayout>();
        private readonly byte[] _workBuf = new byte[0x8000];
        private readonly byte[] _posBuf = new byte[12];
        private readonly byte[] _hpBuf = new byte[4];
        private readonly byte[] _lidBuf = new byte[4];
        private readonly byte[] _vt8 = new byte[8];
        private readonly byte[] _dpBuf = new byte[0x98];
        private readonly byte[] _shellBuf = new byte[0x1000];
        private readonly byte[] _vtBuf = new byte[0x400];
        private readonly SlotCache[] _slots = new SlotCache[64];
        private readonly ulong[] _slotPtrs = new ulong[64];
        private int _metaCursor;
        private int _localIdxHint = -1;
        private int _localTeamHint = 0;
        private long _tickCounter;
        private int _deadLogs;
        private bool _wasInGame;
        private long _pagesThisTick;
        private long _readsLogTick;
        private long _readsLogBase;
        private volatile bool _gameExited;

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
        public bool GameExited { get { return _gameExited; } }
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
                        _shellResolved = false;
                        _drawprimResolved = false;
                        _shellGlobalVa = 0;
                        _drawprimGlobalVa = 0;
                        ShellGlobalDesc = "-";
                        DrawPrimGlobalDesc = "-";
                        _resolveAttempts = 0;
                        _layoutCache.Clear();
                        ResetSlots();
                        _playerDiagDumped = false;
                        _readsLogTick = 0;
                        _readsLogBase = 0;
                        _gameExited = false;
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
                        // Low-rate state trace so live sessions can be diagnosed from the log alone
                        // (show_status is normally off).
                        long sec = now / 1000;
                        if (sec != _lastStateLogSec)
                        {
                            _lastStateLogSec = sec;
                            if ((sec % 5) == 0)
                            {
                                long readsNow = _mem.KernelPageReads;
                                double rps = 0;
                                if (_readsLogTick != 0)
                                {
                                    long dt = unchecked(now - _readsLogTick);
                                    if (dt > 0) rps = (readsNow - _readsLogBase) * 1000.0 / dt;
                                }
                                _readsLogTick = now;
                                _readsLogBase = readsNow;
                                Log.Info("state: inGame=" + (snap.InGame ? 1 : 0) + " dp=" + (snap.DrawPrimValid ? 1 : 0)
                                    + " localValid=" + (snap.LocalValid ? 1 : 0) + " localId=" + snap.LocalId + " team=" + snap.LocalTeam
                                    + " entities=" + snap.EntityCount + " players=" + snap.Players.Count + " alive=" + (snap.LocalAlive ? 1 : 0)
                                    + " lid=" + snap.ShellLocalId + " active=" + snap.ActiveCount + " withFoot=" + snap.WithFootCount
                                    + " poison=" + snap.PoisonCount + " by=" + snap.LocalBy
                                    + " aimTicks=" + Aimbot.AimTicks + " recoilTicks=" + Aimbot.RecoilTicks + " combatTicks=" + Aimbot.CombatPullTicks
                                    + " pagesTick=" + _pagesThisTick + " readsPerSec=" + rps.ToString("0", CultureInfo.InvariantCulture)
                                    + " | " + _status);
                            }
                        }
                    }
                    else
                    {
                        _current = new Snapshot();
                    }

                    // If the process died, release the kernel backend and tell the overlay to quit too.
                    if (_pid != 0 && _mem.FindProcessIdByName("crossfire.exe") == 0)
                    {
                        // Game closed: unload the driver again so nothing is left active while waiting.
                        _pid = 0;
                        _mem.ReleaseKernel();
                        _globalsResolved = false;
                        _shellResolved = false;
                        _drawprimResolved = false;
                        _shellGlobalVa = 0;
                        _drawprimGlobalVa = 0;
                        _layoutCache.Clear();
                        ResetSlots();
                        _current = new Snapshot();
                        SetStatus("crossfire.exe closed; exiting");
                        Log.Info("crossfire.exe exited; overlay will close");
                        _gameExited = true;
                        break;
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
                ModuleInfo shellFromPeb = FindModule(mods, "CShell_x64.dll");
                if (shellFromPeb != null) _shellMod = shellFromPeb;
                _exeMod = FindModule(mods, "crossfire.exe");
                _objMod = FindModule(mods, "Object_x64.dll");
                if (_exeMod == null)
                {
                    SetStatus("attached pid " + _pid + ", waiting for crossfire.exe module");
                    FailureDetail = "crossfire.exe module not in module list";
                    return;
                }
                // The PEB loader list intermittently hides CShell_x64.dll: an LDR entry on a
                // non-resident heap page cuts the list on both Flink and Blink walks. The page
                // tables still map the image, so fall back to a physical page-table image scan.
                if (_shellMod == null)
                {
                    _shellMod = _mem.FindImageByExportName("CShell_x64.dll", 0x7F0000000000UL, 0x800000000000UL);
                    if (_shellMod != null)
                        Log.Info("CShell missing from PEB list; page-table scan found " + _shellMod.Name + " base=0x" + _shellMod.Base.ToString("X") + " size=0x" + _shellMod.Size.ToString("X"));
                }
                Log.Info("Modules: " + (_shellMod != null ? _shellMod.Name + " base=0x" + _shellMod.Base.ToString("X") + " size=0x" + _shellMod.Size.ToString("X") + " | " : "CShell not found | ")
                    + _exeMod.Name + " base=0x" + _exeMod.Base.ToString("X") + " size=0x" + _exeMod.Size.ToString("X"));

                SetStatus("resolving engine globals");
                _resolveAttempts++;
                bool verbose = _resolveAttempts <= 3;
                try { _mem.ClearXlat(); } catch { }

                // The client shell (LTClientShell: vtable at +0, entity slots at +0x10, LocalId +0x4DC,
                // InGame +0x4F4) is the inline object at the global addressed by the
                // IClientShell.Default accessor in CShell_x64.dll. The drawprim object is resolved the
                // same way from ILTDrawPrim.Default in crossfire.exe. (ILTClient.Default in the exe is
                // a different interface object and must NOT be used as the shell.)
                if (_shellMod != null && !_shellResolved)
                {
                    bool okS = ResolveCore(_mem, _shellMod, "IClientShell.Default", _off.ShellGlobalRva, ValidateShellGlobal, verbose, out _shellGlobalVa, out ShellGlobalDesc);
                    if (okS) _shellResolved = true;
                }
                if (!_drawprimResolved)
                {
                    bool okD = ResolveCore(_mem, _exeMod, "ILTDrawPrim.Default", _off.DrawprimGlobalRva, ValidateDrawPrimGlobal, verbose, out _drawprimGlobalVa, out DrawPrimGlobalDesc);
                    if (okD) _drawprimResolved = true;
                }

                if (!_shellResolved || !_drawprimResolved)
                {
                    _globalsResolved = false;
                    FailureDetail = (!_shellResolved ? "shell global unresolved; " : "") + (!_drawprimResolved ? "drawprim global unresolved" : "");
                    SetStatus("attached pid " + _pid + ", global scan failed (" + FailureDetail + ")");
                    Log.Warn("Resolve: " + FailureDetail);
                    return;
                }
                _globalsResolved = true;
                FailureDetail = "";
                Log.Info("Resolved shell global " + ShellGlobalDesc + ", drawprim global " + DrawPrimGlobalDesc);
                // Remember the resolved RVAs so the next launch is instant (they are re-validated
                // on every launch and a failed validation falls back to a full scan).
                try
                {
                    ulong sRva = _shellGlobalVa - _shellMod.Base, dRva = _drawprimGlobalVa - _exeMod.Base;
                    if (_cfg.Off.ShellGlobalRva != sRva || _cfg.Off.DrawprimGlobalRva != dRva)
                    {
                        _cfg.Off.ShellGlobalRva = sRva;
                        _cfg.Off.DrawprimGlobalRva = dRva;
                        _cfg.Save();
                        Log.Info("saved resolved RVAs: shell=0x" + sRva.ToString("X") + " drawprim=0x" + dRva.ToString("X"));
                    }
                }
                catch { }
                SetStatus("attached pid " + _pid);
            }
            catch (Exception ex)
            {
                FailureDetail = ex.Message;
                SetStatus("resolve error: " + ex.Message);
                Log.Error("ResolveGlobals: " + ex);
            }
        }

        private static string Hex(ulong v) { return "0x" + v.ToString("X"); }

        // Temporary live diagnostic: dump the resolved shell object, entity slots and the
        // ILTClient global so the real field layout can be confirmed against a running match.
        private void DumpShellDiag()
        {
            try
            {
                ulong sh = _shellGlobalVa;
                byte[] h = new byte[0x1400];
                if (_mem.Read(sh, h, h.Length))
                {
                    StringBuilder sb = new StringBuilder();
                    for (int o = 0; o < 0x40; o += 8) sb.Append(Hex(BitConverter.ToUInt64(h, o))).Append(' ');
                    Log.Info("diag shell va=0x" + sh.ToString("X") + " q[0..40]=" + sb.ToString());
                    sb.Length = 0;
                    for (int o = 0; o < 0x520; o += 0x20)
                    {
                        sb.Length = 0;
                        for (int k = 0; k < 4; k++) sb.Append(Hex(BitConverter.ToUInt64(h, o + k * 8))).Append(' ');
                        Log.Info("diag shellhex +" + o.ToString("X3") + " " + sb.ToString());
                    }
                    sb.Length = 0;
                    for (int o = 0x520; o < 0x1400; o += 0x20)
                    {
                        sb.Length = 0;
                        for (int k = 0; k < 4; k++) sb.Append(Hex(BitConverter.ToUInt64(h, o + k * 8))).Append(' ');
                        Log.Info("diag shellhex +" + o.ToString("X3") + " " + sb.ToString());
                    }
                    sb.Length = 0;
                    sb.Append("inGame(4F4)=").Append(BitConverter.ToInt32(h, _off.InGame));
                    sb.Append(" localId(4DC)=").Append(BitConverter.ToInt32(h, _off.LocalId));
                    sb.Append(" clntBase(460)=").Append(Hex(BitConverter.ToUInt64(h, _off.ClntBase)));
                    sb.Append(" health(2DC)=").Append(BitConverter.ToInt32(h, _off.ShellHealth));
                    Log.Info("diag shell fields: " + sb.ToString());
                }
                else Log.Warn("diag shell: read failed at 0x" + sh.ToString("X"));

                byte[] pbuf = new byte[Math.Max(_off.PlayerSize, 0x60)];
                for (int i = 0; i < _off.MaxPlayers; i++)
                {
                    ulong p = BitConverter.ToUInt64(h, _off.EntitySlots + i * 8);
                    if (!IsUserPointer(p)) { Log.Info("diag slot[" + i + "]=" + Hex(p)); continue; }
                    if (!_mem.Read(p, pbuf, pbuf.Length)) { Log.Info("diag slot[" + i + "]=" + Hex(p) + " read failed"); continue; }
                    int cid = unchecked((sbyte)pbuf[_off.PlayerClientId]);
                    int team = unchecked((sbyte)pbuf[_off.PlayerTeam]);
                    int hp = BitConverter.ToInt32(pbuf, _off.PlayerHealth);
                    ulong obj = BitConverter.ToUInt64(pbuf, _off.PlayerObject);
                    ulong fx = BitConverter.ToUInt64(pbuf, _off.PlayerCharFx);
                    char[] nm = new char[_off.PlayerNameLen];
                    for (int k = 0; k < nm.Length; k++) { byte c = pbuf[_off.PlayerName + k]; nm[k] = (c >= 32 && c < 127) ? (char)c : '.'; }
                    string pos = "";
                    if (IsUserPointer(obj))
                    {
                        byte[] ob = new byte[0x2A00];
                        if (_mem.Read(obj, ob, ob.Length))
                        {
                            pos = " abs=(" + BitConverter.ToSingle(ob, _off.ObjAbs).ToString("F1") + "," + BitConverter.ToSingle(ob, _off.ObjAbs + 4).ToString("F1") + "," + BitConverter.ToSingle(ob, _off.ObjAbs + 8).ToString("F1") + ")"
                                + " foot=(" + BitConverter.ToSingle(ob, _off.ObjFoot).ToString("F1") + "," + BitConverter.ToSingle(ob, _off.ObjFoot + 4).ToString("F1") + "," + BitConverter.ToSingle(ob, _off.ObjFoot + 8).ToString("F1") + ")"
                                + " head=(" + BitConverter.ToSingle(ob, _off.ObjHead).ToString("F1") + "," + BitConverter.ToSingle(ob, _off.ObjHead + 4).ToString("F1") + "," + BitConverter.ToSingle(ob, _off.ObjHead + 8).ToString("F1") + ")"
                                + " bones=" + Hex(BitConverter.ToUInt64(ob, _off.ObjBones));
                        }
                    }
                    string deadS = "?";
                    if (IsUserPointer(fx))
                    {
                        byte[] one = new byte[1];
                        if (_mem.Read(fx + (ulong)_off.CharFxDead, one, 1)) deadS = one[0].ToString();
                    }
                    Log.Info("diag slot[" + i + "]=" + Hex(p) + " cid=" + cid + " team=" + team + " hp=" + hp + " name='" + new string(nm) + "' obj=" + Hex(obj) + " fx=" + Hex(fx) + " dead=" + deadS + pos);
                }

                for (int i = 0; i < _off.MaxPlayers; i++)
                {
                    ulong p = BitConverter.ToUInt64(h, _off.EntitySlots + i * 8);
                    if (!IsUserPointer(p)) continue;
                    byte[] rb = new byte[0x40];
                    if (!_mem.Read(p, rb, rb.Length)) continue;
                    StringBuilder rq = new StringBuilder();
                    for (int k = 0; k < 8; k++) rq.Append(Hex(BitConverter.ToUInt64(rb, k * 8))).Append(' ');
                    Log.Info("diag slotobj[" + i + "] @" + Hex(p) + " q0..7=" + rq.ToString());
                    RttiDiagAny("slotobj" + i, BitConverter.ToUInt64(rb, 0));
                    if (i < 24) DeepScanSlotDiag(i, p);
                }
                RttiDiagAny("shell", BitConverter.ToUInt64(h, 0));
                RttiDiagAny("shell+1A8", BitConverter.ToUInt64(h, 0x1A8));
                if (_exeMod != null && _drawprimGlobalVa != 0)
                {
                    byte[] dph = new byte[8];
                    if (_mem.Read(_drawprimGlobalVa, dph, 8)) RttiDiagAny("drawprim", BitConverter.ToUInt64(dph, 0));
                }
                LiveScanDiag(sh);
            }
            catch (Exception ex) { Log.Warn("diag dump: " + ex.Message); }
        }

        private bool ReadUpTo(ulong va, byte[] buf)
        {
            bool all = true;
            for (int off = 0; off < buf.Length; off += 4096)
            {
                int len = Math.Min(4096, buf.Length - off);
                byte[] pg = new byte[len];
                if (_mem.Read(va + (ulong)off, pg, len)) Buffer.BlockCopy(pg, 0, buf, off, len);
                else all = false;
            }
            return all;
        }

        private string PointerScan(byte[] buf, ulong baseVa, int max)
        {
            StringBuilder sb = new StringBuilder();
            int n = 0, total = 0;
            for (int o = 0; o + 8 <= buf.Length; o += 8)
            {
                ulong v = BitConverter.ToUInt64(buf, o);
                if (v < 0x10000UL || v >= 0x00007FFFFFFFFFFFUL || (v & 7) != 0) continue;
                if (v >= baseVa && v < baseVa + (ulong)buf.Length) continue;
                total++;
                if (n >= max) continue;
                byte[] q = new byte[8];
                string q0 = "-";
                if (_mem.Read(v, q, 8)) q0 = Hex(BitConverter.ToUInt64(q, 0));
                sb.Append(" +").Append(o.ToString("X")).Append("=").Append(Hex(v)).Append("/").Append(q0);
                n++;
            }
            return total + ":" + sb.ToString();
        }

        private static string StringScan(byte[] buf, int max, int minLen)
        {
            StringBuilder sb = new StringBuilder();
            int n = 0;
            int i = 0;
            while (i < buf.Length && n < max)
            {
                byte b = buf[i];
                if (b >= 0x20 && b < 0x7F)
                {
                    int s = i;
                    while (i < buf.Length && buf[i] >= 0x20 && buf[i] < 0x7F) i++;
                    int len = i - s;
                    if (len >= minLen && len <= 64)
                    {
                        string str = Encoding.ASCII.GetString(buf, s, len);
                        if (!str.StartsWith("?A") && !str.StartsWith(".?A") && !str.StartsWith("AV"))
                        {
                            sb.Append(" +").Append(s.ToString("X")).Append("='").Append(str).Append('\'');
                            n++;
                        }
                    }
                }
                else i++;
            }
            return n + ":" + sb.ToString();
        }

        // Periodic in-match snapshot written to %TEMP%\opencode\match_*.bin for offline analysis.
        private void DumpMatchStateDiag(int seq)
        {
            try
            {
                string dir = Path.Combine(Path.GetTempPath(), "opencode");
                try { Directory.CreateDirectory(dir); } catch { }
                ulong sh = _shellGlobalVa;
                byte[] shb = new byte[0x20000];
                bool shOk = ReadUpTo(sh, shb);
                File.WriteAllBytes(Path.Combine(dir, "match_shell.bin"), shb);
                Log.Info("diag ms#" + seq + " shell=0x" + sh.ToString("X") + " ok=" + (shOk ? 1 : 0)
                    + " inGame(4F4)=" + BitConverter.ToInt32(shb, _off.InGame)
                    + " localId(4DC)=" + BitConverter.ToInt32(shb, _off.LocalId)
                    + " clnt(460)=0x" + BitConverter.ToUInt64(shb, _off.ClntBase).ToString("X")
                    + " health(2DC)=" + BitConverter.ToInt32(shb, _off.ShellHealth));
                Log.Info("diag ms#" + seq + " shellstr " + StringScan(shb, 24, 5));
                ulong clnt = BitConverter.ToUInt64(shb, _off.ClntBase);
                if (IsUserPointer(clnt))
                {
                    byte[] cb = new byte[0x3000];
                    bool cok = ReadUpTo(clnt, cb);
                    File.WriteAllBytes(Path.Combine(dir, "match_clnt.bin"), cb);
                    StringBuilder sb = new StringBuilder();
                    sb.Append("ok=").Append(cok ? 1 : 0);
                    sb.Append(" ammo(3E0)=").Append(BitConverter.ToInt32(cb, 0x3E0));
                    sb.Append(" max(3E4)=").Append(BitConverter.ToInt32(cb, 0x3E4));
                    sb.Append(" pvm(400)=").Append(Hex(BitConverter.ToUInt64(cb, 0x400)));
                    sb.Append(" va(DF0)=").Append(BitConverter.ToSingle(cb, 0xDF0).ToString("F3"));
                    sb.Append(" va(DF8)=").Append(BitConverter.ToSingle(cb, 0xDF8).ToString("F3"));
                    sb.Append(" r1(13B8)=").Append(BitConverter.ToSingle(cb, 0x13B8).ToString("F3"));
                    sb.Append(" r2(1C08)=").Append(BitConverter.ToSingle(cb, 0x1C08).ToString("F3"));
                    sb.Append(" y2(1E28)=").Append(BitConverter.ToSingle(cb, 0x1E28).ToString("F3"));
                    sb.Append(" pitch(1EA0)=").Append(BitConverter.ToSingle(cb, 0x1EA0).ToString("F3"));
                    sb.Append(" yaw(1EA4)=").Append(BitConverter.ToSingle(cb, 0x1EA4).ToString("F3"));
                    Log.Info("diag ms#" + seq + " clnt " + sb.ToString());
                    Log.Info("diag ms#" + seq + " clntptr " + PointerScan(cb, clnt, 16));
                    Log.Info("diag ms#" + seq + " clntstr " + StringScan(cb, 20, 4));
                }
                for (int i = 0; i < 24; i++)
                {
                    ulong p = BitConverter.ToUInt64(shb, 0x10 + i * 8);
                    if (!IsUserPointer(p)) { Log.Info("diag ms#" + seq + " slot[" + i + "]=0x" + p.ToString("X")); continue; }
                    byte[] sbuf = new byte[0x2410];
                    bool sok = ReadUpTo(p, sbuf);
                    File.WriteAllBytes(Path.Combine(dir, "match_slot_" + i.ToString("D2") + ".bin"), sbuf);
                    StringBuilder q = new StringBuilder();
                    for (int k = 0; k < 3; k++) q.Append(Hex(BitConverter.ToUInt64(sbuf, k * 8))).Append(' ');
                    Log.Info("diag ms#" + seq + " slot[" + i + "]=0x" + p.ToString("X") + " ok=" + (sok ? 1 : 0) + " q0..2=" + q.ToString().Trim()
                        + " u16=" + StringScanU16(sbuf, 6, 3) + " str=" + StringScan(sbuf, 10, 4) + " ptr=" + PointerScan(sbuf, p, 64));
                }
                for (int i = 0; i < 8; i++)
                {
                    ulong p = BitConverter.ToUInt64(shb, 0xD0 + i * 8);
                    if (!IsUserPointer(p)) { Log.Info("diag ms#" + seq + " extra[" + i + "]=0x" + p.ToString("X")); continue; }
                    byte[] ebuf = new byte[0x2410];
                    bool eok = ReadUpTo(p, ebuf);
                    File.WriteAllBytes(Path.Combine(dir, "match_extra_" + i.ToString("D2") + ".bin"), ebuf);
                    Log.Info("diag ms#" + seq + " extra[" + i + "]=0x" + p.ToString("X") + " ok=" + (eok ? 1 : 0) + " q0=" + Hex(BitConverter.ToUInt64(ebuf, 0))
                        + " u16=" + StringScanU16(ebuf, 6, 3) + " str=" + StringScan(ebuf, 10, 4) + " ptr=" + PointerScan(ebuf, p, 40));
                    RttiDiagAny("extra" + i, BitConverter.ToUInt64(ebuf, 0));
                }
            }
            catch (Exception ex) { Log.Warn("diag ms: " + ex.Message); }
        }

        // Pick the module that owns the vtable address and decode MSVC RTTI for the class name.
        private static bool InImage(ModuleInfo mod, ulong v)
        {
            return mod != null && mod.Size != 0 && v >= mod.Base && v < mod.Base + mod.Size;
        }

        private void RttiDiagAny(string label, ulong vtableVa)
        {
            if (!IsUserPointer(vtableVa)) return;
            if (InImage(_shellMod, vtableVa)) { RttiDiag(label, _shellMod, vtableVa); return; }
            if (InImage(_exeMod, vtableVa)) { RttiDiag(label, _exeMod, vtableVa); return; }
            if (InImage(_objMod, vtableVa)) { RttiDiag(label, _objMod, vtableVa); return; }
            Log.Info("diag rtti " + label + " vt=" + Hex(vtableVa) + " (outside shell/exe/object)");
        }

        private bool TryReadPteFallback(ulong va, byte[] buf, int len, out string via)
        {
            via = "mem";
            if (_mem.Read(va, buf, len)) return true;
            ulong pte = 0;
            if (!_mem.Kernel.GetLeafPte(_mem.Dtb, va & ~0xFFFUL, out pte) || pte == 0) { via = "pte0"; return false; }
            ulong pfn = (pte & 0x000FDFFFFFFFF000UL) >> 12;
            via = "pte=" + Hex(pte) + " pfn=" + Hex(pfn);
            if (pfn == 0 || pfn >= 0x4000000UL) { via += " pfnbad"; return false; }
            byte[] pg = new byte[4096];
            if (!_mem.Kernel.ReadPhysFrame(pfn << 12, pg, 4096)) { via += " physfail"; return false; }
            int off = (int)(va & 0xFFFUL);
            if (off + len > 4096) { via += " crosspage"; return false; }
            Buffer.BlockCopy(pg, off, buf, 0, len);
            via += " physok";
            return true;
        }

        private void RttiDiag(string label, ModuleInfo mod, ulong vtableVa)
        {
            try
            {
                byte[] b = new byte[8];
                string via1;
                if (!TryReadPteFallback(vtableVa - 8, b, 8, out via1)) { Log.Info("diag rtti " + label + " vt-8 unreadable (" + via1 + ")"); return; }
                ulong colVa = BitConverter.ToUInt64(b, 0);
                if (!InImage(mod, colVa)) { Log.Info("diag rtti " + label + " vt=" + Hex(vtableVa) + " colVa=" + Hex(colVa) + " outside " + mod.Name); return; }
                byte[] c = new byte[24];
                string via2;
                if (!TryReadPteFallback(colVa, c, 24, out via2)) { Log.Info("diag rtti " + label + " col unreadable at " + Hex(colVa) + " (rva 0x" + (colVa - mod.Base).ToString("X") + ", " + via2 + ")"); return; }
                uint sig = BitConverter.ToUInt32(c, 0), td = BitConverter.ToUInt32(c, 12), chd = BitConverter.ToUInt32(c, 16);
                string tn = "?";
                string via3 = "";
                if (sig == 1 && td > 0)
                {
                    byte[] nm = new byte[160];
                    if (TryReadPteFallback(mod.Base + td + 16, nm, nm.Length, out via3))
                    {
                        int n = 0; while (n < nm.Length && nm[n] != 0) n++;
                        tn = Encoding.ASCII.GetString(nm, 0, n);
                    }
                }
                Log.Info("diag rtti " + label + " vt=" + mod.Name + "+0x" + (vtableVa - mod.Base).ToString("X") + " colRva=0x" + (colVa - mod.Base).ToString("X")
                    + " sig=" + sig + " tdRva=0x" + td.ToString("X") + " name='" + tn + "' tdvia=" + via3);
            }
            catch (Exception ex) { Log.Warn("diag rtti: " + ex.Message); }
        }

        // Try to decode an RTTI CompleteObjectLocator on a page whose process PTE is not resident
        // by treating the PFN field as a physical frame (same guess MemProcFS uses). Read-only map.
        private void ColFallbackDiag(string label, ModuleInfo mod, ulong va)
        {
            try
            {
                ulong page = va & ~0xFFFUL;
                ulong pte = 0;
                bool ok = _mem.Kernel.GetLeafPte(_mem.Dtb, page, out pte);
                Log.Info("diag colpte " + label + " va=" + Hex(va) + " ok=" + ok + " pte=" + Hex(pte));
                if (!ok || pte == 0) return;
                ulong pfn = (pte & 0x000FDFFFFFFFF000UL) >> 12;
                byte[] work = new byte[4096];
                int inPage;
                if ((pte & 0x80UL) != 0)
                {
                    ulong off2m = va & 0x1FFFFFUL;
                    ulong frame = ((pte & 0x000FFFFFFFFFF000UL) + (off2m & ~0xFFFUL));
                    if (!_mem.Kernel.ReadPhysFrame(frame, work, 4096)) { Log.Info("diag colpte " + label + " 2M phys read failed frame=" + Hex(frame)); return; }
                    inPage = (int)(va & 0xFFFUL);
                }
                else
                {
                    if (!_mem.Kernel.ReadPhysFrame(pfn << 12, work, 4096)) { Log.Info("diag colpte " + label + " phys read failed"); return; }
                    inPage = (int)(va & 0xFFFUL);
                }
                StringBuilder q = new StringBuilder();
                for (int k = 0; k < 6; k++) q.Append(Hex(BitConverter.ToUInt64(work, inPage + k * 8))).Append(' ');
                uint sig = BitConverter.ToUInt32(work, inPage);
                uint td = BitConverter.ToUInt32(work, inPage + 12);
                string tn = "?";
                if (sig == 1 && td > 0 && mod != null && td < mod.Size)
                {
                    byte[] nm = new byte[128];
                    if (_mem.Read(mod.Base + td + 16, nm, nm.Length))
                    {
                        int n = 0; while (n < nm.Length && nm[n] != 0) n++;
                        tn = Encoding.ASCII.GetString(nm, 0, n);
                    }
                }
                Log.Info("diag colpte " + label + " q0..5=" + q + " sig=" + sig + " tdRva=0x" + td.ToString("X") + " name='" + tn + "'");
            }
            catch (Exception ex) { Log.Warn("diag colpte " + label + ": " + ex.Message); }
        }

        // Read a slot object's first pages and report embedded canonical user pointers so we can
        // see whether the current-build player class wraps the real character/object pointers.
        private void DeepScanSlotDiag(int idx, ulong p)
        {
            try
            {
                byte[] pg = new byte[4096];
                int ptrs = 0;
                StringBuilder sb = new StringBuilder();
                for (int n = 0; n < 8; n++)
                {
                    ulong a = p + (ulong)(n * 4096);
                    if (!_mem.Read(a, pg, 4096)) { sb.Append(" [page ").Append(n).Append(" fail]"); break; }
                    for (int o = 0; o + 8 <= 4096; o += 8)
                    {
                        ulong v = BitConverter.ToUInt64(pg, o);
                        if (v >= 0x10000UL && v < 0x7FFFFFFFFFFFUL && (v & 7) == 0)
                        {
                            if (ptrs < 24)
                            {
                                byte[] qb = new byte[8];
                                string q0s = "-";
                                if (_mem.Read(v, qb, 8)) q0s = Hex(BitConverter.ToUInt64(qb, 0));
                                sb.Append(" +").Append((n * 4096 + o).ToString("X")).Append("=").Append(Hex(v)).Append("/").Append(q0s);
                            }
                            ptrs++;
                        }
                    }
                    if (ptrs >= 48) break;
                }
                Log.Info("diag deepslot[" + idx + "] @" + Hex(p) + " ptrs=" + ptrs + sb.ToString());
            }
            catch (Exception ex) { Log.Warn("diag deepslot: " + ex.Message); }
        }

        // Diagnostic: locate live CPlayerClntBase-derived player objects by scanning resident
        // memory for their RTTI vtables (from the CShell_x64.dll dump), then dump each object.
        private Dictionary<ulong, string> ScanMemVtablesDiag(string label, Dictionary<ulong, string> absVt, List<ModuleInfo> mods)
        {
            Dictionary<ulong, string> hits = new Dictionary<ulong, string>();
            byte[] pg = new byte[4096];
            int pages = 0, failed = 0, total = 0;
            System.Diagnostics.Stopwatch sw = System.Diagnostics.Stopwatch.StartNew();
            Log.Info("diag " + label + " start targets=" + absVt.Count);
            _mem.Kernel.ScanRunStarts(_mem.Dtb, 0x10000UL, 0x7FFFFFFFFFFFUL, delegate(ulong runVa, ulong phys)
            {
                ulong rbase, rsize; uint prot, state;
                if (!_mem.QueryRegion(runVa, out rbase, out rsize, out prot, out state)) return false;
                if (state != 0x1000 || rsize == 0) return false;
                ulong pos = rbase, end = rbase + rsize;
                if (end < pos) return false;
                for (; pos < end; pos += 4096)
                {
                    if (!_mem.Read(pos, pg, 4096)) { failed++; continue; }
                    pages++;
                    if ((pages & 32767) == 0) Log.Info("diag " + label + " progress pages=" + pages + " hits=" + total + " ms=" + sw.ElapsedMilliseconds);
                    for (int a = 0; a + 8 <= 4096; a += 8)
                    {
                        ulong v = BitConverter.ToUInt64(pg, a);
                        string nm;
                        if (!absVt.TryGetValue(v, out nm)) continue;
                        ulong oa = pos + (ulong)a;
                        bool inMod = false;
                        for (int mi = 0; mi < mods.Count; mi++) { ModuleInfo m = mods[mi]; if (m != null && m.Size != 0 && oa >= m.Base && oa < m.Base + m.Size) { inMod = true; break; } }
                        if (inMod) continue;
                        total++;
                        if (hits.Count < 200 && !hits.ContainsKey(oa)) hits[oa] = nm;
                    }
                }
                return false;
            });
            sw.Stop();
            Log.Info("diag " + label + " done pages=" + pages + " failed=" + failed + " hits=" + total + " kept=" + hits.Count + " ms=" + sw.ElapsedMilliseconds);
            return hits;
        }

        private static void LoadVtFile(string path, ulong baseVa, string tag, Dictionary<ulong, string> absVt)
        {
            if (!File.Exists(path)) return;
            foreach (string line in File.ReadAllLines(path))
            {
                string[] f = line.Split(' ');
                if (f.Length < 4) continue;
                try
                {
                    uint vr = Convert.ToUInt32(f[0], 16);
                    uint tdr = Convert.ToUInt32(f[1], 16);
                    uint col = Convert.ToUInt32(f[2], 16);
                    string nm = f.Length > 3 ? f[3] : "?";
                    absVt[baseVa + (ulong)vr] = tag + "|" + vr.ToString("X") + "|" + col.ToString("X") + "|" + tdr.ToString("X") + "|" + nm;
                }
                catch { }
            }
        }

        private string ResolveLiveTdName(ModuleInfo mod, uint tdRva, string offlineName)
        {
            if (offlineName != "?" && offlineName != "" && offlineName != "?AV") return offlineName;
            if (mod == null) return "?";
            try
            {
                byte[] nm = new byte[180];
                string via;
                if (TryReadPteFallback(mod.Base + (ulong)tdRva + 16, nm, nm.Length, out via))
                {
                    int n = 0;
                    while (n < nm.Length && nm[n] != 0 && nm[n] >= 0x20 && nm[n] < 0x7F) n++;
                    if (n > 2) return Encoding.ASCII.GetString(nm, 0, n);
                }
            }
            catch { }
            return offlineName;
        }

        private static bool IsInterestingClass(string nm)
        {
            string s = nm.ToLowerInvariant();
            string[] keys = new string[] { "player", "charac", "clnt", "soldier", "human", "entity", "actor", "agent", "person", "role", "hero", "pawn", "character", "hitbox", "weapon", "user" };
            for (int i = 0; i < keys.Length; i++) if (s.Contains(keys[i])) return true;
            return false;
        }

        // Broad diagnostic: build the complete vtable set of cshell_x64.dll + Object_x64.dll
        // from offline RTTI tables (vt_cshell.txt / vt_object.txt next to the exe), scan every
        // resident page for object vtable pointers and report every instantiated class.
        private void ScanAllClassesDiag(int seq)
        {
            try
            {
                string dir = Path.Combine(Path.GetTempPath(), "opencode");
                try { Directory.CreateDirectory(dir); } catch { }
                List<ModuleInfo> all = _mem.EnumerateModules();
                ModuleInfo objMod = _objMod ?? FindModule(all, "Object_x64.dll");
                if (_shellMod == null) return;
                Dictionary<ulong, string> absVt = new Dictionary<ulong, string>();
                string exeDir = AppDomain.CurrentDomain.BaseDirectory;
                LoadVtFile(Path.Combine(exeDir, "vt_cshell.txt"), _shellMod.Base, "c", absVt);
                if (objMod != null) LoadVtFile(Path.Combine(exeDir, "vt_object.txt"), objMod.Base, "o", absVt);
                Log.Info("diag allcls start targets=" + absVt.Count + " cshell=0x" + _shellMod.Base.ToString("X") + " obj=0x" + (objMod == null ? "0" : objMod.Base.ToString("X")));
                if (absVt.Count == 0) return;
                Dictionary<ulong, int> counts = new Dictionary<ulong, int>();
                Dictionary<ulong, List<ulong>> samples = new Dictionary<ulong, List<ulong>>();
                byte[] pg = new byte[4096];
                int pages = 0, failed = 0, total = 0;
                System.Diagnostics.Stopwatch sw = System.Diagnostics.Stopwatch.StartNew();
                _mem.Kernel.ScanRunStarts(_mem.Dtb, 0x10000UL, 0x7FFFFFFFFFFFUL, delegate(ulong runVa, ulong phys)
                {
                    ulong rbase, rsize; uint prot, state;
                    if (!_mem.QueryRegion(runVa, out rbase, out rsize, out prot, out state)) return false;
                    if (state != 0x1000 || rsize == 0) return false;
                    ulong pos = rbase, end = rbase + rsize;
                    if (end < pos) return false;
                    for (; pos < end; pos += 4096)
                    {
                        if (!_mem.Read(pos, pg, 4096)) { failed++; continue; }
                        pages++;
                        if ((pages & 32767) == 0) Log.Info("diag allcls progress pages=" + pages + " hits=" + total + " cls=" + counts.Count + " ms=" + sw.ElapsedMilliseconds);
                        for (int a = 0; a + 8 <= 4096; a += 8)
                        {
                            ulong v = BitConverter.ToUInt64(pg, a);
                            if (v < 0x10000UL) continue;
                            string tag;
                            if (!absVt.TryGetValue(v, out tag)) continue;
                            ulong oa = pos + (ulong)a;
                            if (InImage(_shellMod, oa) || InImage(objMod, oa) || InImage(_exeMod, oa)) continue;
                            total++;
                            int c;
                            counts.TryGetValue(v, out c);
                            counts[v] = c + 1;
                            List<ulong> l;
                            if (!samples.TryGetValue(v, out l)) { l = new List<ulong>(); samples[v] = l; }
                            if (l.Count < 6) l.Add(oa);
                        }
                    }
                    return false;
                });
                sw.Stop();
                Log.Info("diag allcls scan done pages=" + pages + " failed=" + failed + " hits=" + total + " classes=" + counts.Count + " ms=" + sw.ElapsedMilliseconds);
                StringBuilder outAll = new StringBuilder();
                byte[] ob = new byte[0x2000];
                int dumped = 0;
                foreach (KeyValuePair<ulong, int> kv in counts)
                {
                    string tag = absVt[kv.Key];
                    string[] f = tag.Split('|');
                    char modTag = f[0][0];
                    uint vr = Convert.ToUInt32(f[1], 16);
                    uint col = Convert.ToUInt32(f[2], 16);
                    uint tdr = Convert.ToUInt32(f[3], 16);
                    string nm = f[4];
                    ModuleInfo mod = modTag == 'c' ? _shellMod : objMod;
                    nm = ResolveLiveTdName(mod, tdr, nm);
                    string shortNm = nm.Replace(".?AV", "").Replace("@@", "").Replace("?$", "$").Replace("@", "::");
                    StringBuilder ss = new StringBuilder();
                    List<ulong> l = samples[kv.Key];
                    for (int i = 0; i < l.Count; i++) ss.Append(i == 0 ? "" : ",").Append(Hex(l[i]));
                    string line = "diag cls " + f[0] + " vt=" + modTag + "+0x" + vr.ToString("X") + " col=0x" + col.ToString("X") + " td=0x" + tdr.ToString("X") + " count=" + kv.Value + " name='" + nm + "' samples=" + ss.ToString();
                    outAll.AppendLine(line);
                    Log.Info(line);
                    if (IsInterestingClass(shortNm) && dumped < 96 && l.Count > 0)
                    {
                        for (int i = 0; i < l.Count && i < 2 && dumped < 96; i++)
                        {
                            bool ok = ReadUpTo(l[i], ob);
                            string fn = "match_cls_" + dumped.ToString("D2") + "_" + modTag + vr.ToString("X") + "_" + i + ".bin";
                            try { File.WriteAllBytes(Path.Combine(dir, fn), ob); } catch { }
                            Log.Info("diag clsdump " + fn + " @" + Hex(l[i]) + " ok=" + (ok ? 1 : 0) + " str=" + StringScan(ob, 10, 4) + " u16=" + StringScanU16(ob, 6, 3));
                            dumped++;
                        }
                    }
                }
                try { File.WriteAllText(Path.Combine(dir, "match_classes.txt"), outAll.ToString()); } catch { }
                Log.Info("diag allcls finished classes=" + counts.Count + " dumped=" + dumped);
            }
            catch (Exception ex) { Log.Warn("diag allcls: " + ex.Message); }
        }

        private void ScanMatchObjectsDiag(int seq)
        {
            try
            {
                if (_shellMod == null) return;
                string dir = Path.Combine(Path.GetTempPath(), "opencode");
                try { Directory.CreateDirectory(dir); } catch { }
                List<ModuleInfo> all = _mem.EnumerateModules();
                ModuleInfo objMod = FindModule(all, "Object_x64.dll");
                Dictionary<ulong, string> absVt = new Dictionary<ulong, string>();
                if (objMod != null)
                {
                    uint[] grvas = new uint[] { 0x14C9CF0u,0x1502470u,0x15559A0u,0x15954B0u,0x1599EE8u,0x159F9D0u,0x15A3EF8u,0x15A75B0u,0x15AB6B8u,0x170AC10u,0x170FCF0u,0x1785E10u,0x17A1C60u,0x17A3B18u,0x17A5CC8u,0x17A9DE0u,0x17AF380u,0x17B19E8u,0x17B3980u,0x17B70C8u,0x17BA340u,0x17C0308u,0x17C5FC0u,0x17C99D0u,0x17CBDA0u,0x17CDC30u,0x17CFAB8u,0x17D1DF0u,0x17D7BC0u,0x17DCBE8u,0x17DFB88u,0x17E1BB8u,0x17E3500u,0x17E5FA0u,0x17E9608u,0x1801C20u,0x1805DF0u,0x1808EF8u,0x180E240u,0x18105D0u,0x1811FC0u,0x1814128u,0x181D930u,0x1855DC0u,0x1859450u,0x187C590u,0x189E6C8u,0x18AEF68u,0x18B47F0u,0x18E28F0u,0x18FB8F8u,0x19003D0u,0x191AEA8u,0x1936DF8u,0x1960C20u,0x1982CE0u,0x198A198u,0x199A4F0u,0x19B5770u,0x19B7100u,0x19E5B70u,0x19E3FA8u,0x19F5B58u,0x19FEB18u,0x1A093E8u,0x1A224D0u,0x1A2A218u,0x1A2BA68u,0x1A30178u,0x1A35120u,0x1A358D0u,0x1A38A90u,0x1A3ABE0u,0x1A3C3B0u,0x1A3E320u,0x1A3FD30u,0x1A43AC0u,0x1A47AA0u,0x1A4B0E0u,0x1A50F48u,0x1A53860u,0x1A569C0u,0x1A581C8u,0x1A5A0B0u,0x1A5C2E0u,0x1A5E830u,0x1A60A70u,0x1A623F0u,0x1A65130u,0x1A67FF8u,0x1A6C6C0u,0x1A6F5A8u,0x1A72448u,0x1A74438u,0x1A78A80u,0x1A7D7F0u,0x1A7F198u,0x1A82860u,0x1A86440u,0x1A87F68u,0x1A89F28u,0x1A8E020u };
                    string[] gnames = new string[] { "AI1Arcadia_PlayerController","AI1EvilDen_PlayerController","AI1MetalRage_PlayerController","AI3Ex_PlayerController","AI4FZone_PlayerController","AI4GodZone_PlayerController","AI4RedZoneCA_PlayerController","AI4RedZone_PlayerController","AI4PlayerController","QuarterView_PlayerContoller","AIUCC_PlayerController","NW_PlayerController","GamePlayer_AIBotDeathMatch","GamePlayer_AIBotTDM_AutoMatch","GamePlayer_AIBotTDM_Classic","GamePlayer_ArcadeMode","GamePlayer_AroundTeamDeathMatch","GamePlayer_ESportsTM","GamePlayer_GR_JumpItem","GamePlayer_GrandRunningJumpMode","GamePlayer_GuessMe3Mode","GamePlayer_GuessMe4Mode","GamePlayer_MassBrawl","GamePlayer_MazeMode","GamePlayer_PointTeamMatch","GamePlayer_StrategyTeamMatch","GamePlayer_RespawnTM","GamePlayer_Retake","GamePlayer_SkyBlock","GamePlayer_SpecialThrowingAxeMode","GamePlayer_TrGrenade","ControllableBot_PlayerObj","UCC_CustomMode_GamePlayer","GamePlayer_Nano4Ability","GamePlayer_Nano4ChaosParty","GamePlayer_Nano4Chase","GamePlayer_Nano4Craft","GamePlayer_Nano4EscapeAbility","Nano4Event2_PlayerController","Nano4Event3_PlayerController","GamePlayer_Nano4Event","GamePlayer_Nano4Novice","GamePlayer_Nano","CAI2PlayerController","CAI2BattleShip_PlayerController","CAI2PlayerController_BrokenStationHard","CShipyard_AI2PlayerController","GamePlayer_AIBotMode","CAI1Abyss_PlayerController","CAI1BossWar_PlayerController","CAI1CraterBase_PlayerController","CAI1CraterRenewal_PlayerController","CAI1PreCrater_PlayerController","CAI1VoidRift_PlayerController","CAI3Base_PlayerController","CAIBossTower_PlayerController","CAI3FatalCanyon_PlayerController","CAI3HellTower_PlayerController","AIModePlayerController","CAIModePlayerControllerEx","ElitePVE_PlayerController_Seaon3","ElitePVE_PlayerController","CAIModeRacingPlayerController","BossarenaPlayerController","GamePlayer_CaptainMatch","GamePlayer_LightTeamMatch","GamePlayer_BattleOccupation","GamePlayer_BigHead","CBossBattle_PlayerController","GamePlayer_BotMode_TeamMatch","GamePlayer_CoinMode","GamePlayer_EscapeTeamMatch","CGhostMatch2PlayerController","GamePlayer_GrandTeamDeathMatch","GamePlayer_GrenadeKnife","GamePlayer_GroggyTeamMatch","GamePlayer_GuessMe2Mode","GamePlayer_GuessMeMode","GamePlayer_KingsMode","GamePlayer_KnockBack","CBattleRoyalDM_PlayerController","CBattleRoyalTD_PlayerController","CMassGamePlayerController","GamePlayer_OccupationKnifeMatch","GamePlayer_Parachute","GamePlayer_RunningJumpMode","CGamePlayer_SoldierSkill","GamePlayer_StealthBombing","GamePlayer_StrategicBombingTeamMatch","GamePlayer_TigMode","PlayerController_WeaponMaster_Base","PlayerController_WeaponMaster_DM","PlayerController_WeaponMaster_TD","GamePlayer_Nano4Escape","GamePlayer_Nano4ModeExpansion","GamePlayer_Nano4Terminator","GamePlayer_Nano6","GamePlayer_SheepMode","SpyPlayerCtrlr","GamePlayer_TM2","UCCGamePlayer","GamePlayer_Wave" };
                    for (int i = 0; i < grvas.Length; i++) absVt[objMod.Base + (ulong)grvas[i]] = gnames[i];
                    absVt[objMod.Base + 0x1A16538UL] = "CPlayerObj";
                    absVt[objMod.Base + 0x1A11AE8UL] = "CCharacter";
                    Log.Info("diag plscan objmod=" + Hex(objMod.Base) + " size=" + Hex(objMod.Size) + " gpclasses=" + grvas.Length);
                }
                uint[] rvas = new uint[] {
                    0x40D9FC0u,0x40DD8D8u,0x40E9A40u,0x40F42E8u,0x4101FC0u,0x4177A50u,0x4184348u,0x4190568u,
                    0x41995B0u,0x41A2E38u,0x4267CF8u,0x4306CE8u,0x430BBD0u,0x431DBD0u,0x43270E0u,0x433DBD8u,
                    0x434C160u,0x4358958u,0x436B028u,0x43F3CE0u,0x4400F80u,0x4414EC0u,0x4417208u,0x443FBD0u,
                    0x4453D08u,0x4459FC0u,0x445BD88u,0x453C820u,0x4550CC0u,0x45A3A38u,0x45A7E78u,0x45F3E30u,
                    0x460C560u,0x460F9E0u,0x4612ED8u,0x4629450u };
                string[] rnames = new string[] {
                    "CAI2Player","CAI2Player_BattleShip","CAI2Player_BrokenStationHard","CShipyard_AI2Player","CAIBotModePlayer",
                    "AI4FZone_Player","AI4GodZone_Player","AI4RedZoneCA_Player","AI4RedZone_Player","AI4Player",
                    "FirstPersonCharacter","CAroundTeamDeathMatchPlayer","CAimModeEx_Player","CGuessMe3ModePlayer","MassBrawlPlayer",
                    "CSkyBlockModePlayer","UCC_CustomModePlayer","CNano4AbilityPlayer","CNano4EscapeAbilityPlayer","CAI3FatalCanyon_Player",
                    "CAI3HellTower_Player","CAIPlayer","CAIPlayerEx","CCaptainMatchPlayer","CGamePlayer","CPlayerClntBase",
                    "SimulatorPlayer","CPlayerClnt","CLightTeamMatchPlayer","CGuessMe2ModePlayer","CGuessMeModePlayer",
                    "CNano4EscapePlayer","NanoPlayer","CRacingBikePlayer","CRacingPlayer","SpyPlayer" };
                for (int i = 0; i < rvas.Length; i++) absVt[_shellMod.Base + (ulong)rvas[i]] = rnames[i];
                absVt[_shellMod.Base + 0x4514CD0UL] = "CharacFX";
                absVt[_shellMod.Base + 0x4515AB0UL] = "CCharacterHitBox";
                List<ModuleInfo> skipMods = new List<ModuleInfo>();
                skipMods.Add(_shellMod);
                if (_exeMod != null) skipMods.Add(_exeMod);
                if (objMod != null) skipMods.Add(objMod);
                Dictionary<ulong, string> hits = ScanMemVtablesDiag("plscan", absVt, skipMods);
                List<ulong> owners = new List<ulong>();
                foreach (KeyValuePair<ulong, string> kv in hits)
                {
                    if (kv.Value == "CharacFX" && !owners.Contains(kv.Key)) owners.Add(kv.Key);
                }
                foreach (KeyValuePair<ulong, string> kv in hits)
                {
                    if (kv.Value != "CCharacterHitBox") continue;
                    byte[] hb = new byte[0x20];
                    if (!_mem.Read(kv.Key, hb, hb.Length)) continue;
                    ulong own = BitConverter.ToUInt64(hb, 0x18);
                    if (IsUserPointer(own) && !owners.Contains(own)) owners.Add(own);
                }
                owners.Sort();
                HashSet<ulong> ownerSet = new HashSet<ulong>(owners);
                ulong characVt = _shellMod.Base + 0x4514CD0UL;
                Log.Info("diag chr owners=" + owners.Count + " " + string.Join(",", owners.ConvertAll(x => Hex(x)).ToArray()));
                List<ulong> gpHits = new List<ulong>();
                foreach (KeyValuePair<ulong, string> kv in hits)
                {
                    if (kv.Value != "CharacFX" && kv.Value != "CCharacterHitBox") gpHits.Add(kv.Key);
                }
                gpHits.Sort();
                Log.Info("diag gp hits=" + gpHits.Count);
                StringBuilder idx = new StringBuilder();
                for (int i = 0; i < owners.Count; i++) idx.AppendLine("chr " + i.ToString("D2") + " " + Hex(owners[i]));
                for (int i = 0; i < gpHits.Count && i < 64; i++)
                {
                    ulong p = gpHits[i];
                    string cls = hits[p];
                    byte[] b = new byte[0x4000];
                    bool ok = ReadUpTo(p, b);
                    try { File.WriteAllBytes(Path.Combine(dir, "match_gp_" + i.ToString("D2") + ".bin"), b); } catch { }
                    ulong vt = BitConverter.ToUInt64(b, 0);
                    StringBuilder xr = new StringBuilder();
                    for (int o = 0; o + 8 <= b.Length; o += 8)
                    {
                        ulong v = BitConverter.ToUInt64(b, o);
                        if (v < 0x10000UL || v >= 0x7FFFFFFFFFFFUL || (v & 7) != 0) continue;
                        if (ownerSet.Contains(v)) { xr.Append(" chr@+" + o.ToString("X") + "=" + Hex(v)); continue; }
                        if (xr.Length > 400) continue;
                        byte[] qb = new byte[8];
                        if (_mem.Read(v, qb, 8) && BitConverter.ToUInt64(qb, 0) == characVt) xr.Append(" chrq@+" + o.ToString("X") + "=" + Hex(v));
                    }
                    Log.Info("diag gp[" + i + "] @" + Hex(p) + " cls=" + cls + " ok=" + (ok ? 1 : 0) + " vt=" + Hex(vt)
                        + " str=" + StringScan(b, 10, 4) + " u16=" + StringScanU16(b, 6, 3)
                        + " ptr=" + PointerScan(b, p, 24) + xr.ToString());
                    RttiDiagAny("gp" + i, vt);
                    idx.AppendLine("gp " + i.ToString("D2") + " " + Hex(p) + " " + cls);
                }
                for (int i = 0; i < gpHits.Count && i < 12; i++)
                {
                    byte[] b = new byte[0x4000];
                    if (!ReadUpTo(gpHits[i], b)) continue;
                    int done = 0;
                    HashSet<ulong> seen = new HashSet<ulong>();
                    for (int o = 0; o + 8 <= b.Length && done < 16; o += 8)
                    {
                        ulong v = BitConverter.ToUInt64(b, o);
                        if (v < 0x10000UL || v >= 0x7FFFFFFFFFFFUL || (v & 7) != 0) continue;
                        if (v >= gpHits[i] && v < gpHits[i] + 0x4000UL) continue;
                        if (v < 0x100000000UL) continue;
                        if (!seen.Add(v)) continue;
                        byte[] qb = new byte[8];
                        if (!_mem.Read(v, qb, 8)) continue;
                        ulong q0 = BitConverter.ToUInt64(qb, 0);
                        Log.Info("diag gpptr[" + i + "] +" + o.ToString("X") + " -> " + Hex(v) + " q0=" + Hex(q0) + " str=" + StringScan(qb, 4, 3));
                        RttiDiagAny("gp" + i + "+" + o.ToString("X"), q0);
                        done++;
                    }
                }
                try { File.WriteAllText(Path.Combine(dir, "match_gp_index.txt"), idx.ToString()); } catch { }
                RefsAndNamesDiag("gp", gpHits, 0x8000, new string[] { "AimMaster", "ekKa", "Nyrox.", "Gangst4rs" }, dir);
            }
            catch (Exception ex) { Log.Warn("diag plscan: " + ex.Message); }
        }

        private static string StringScanU16(byte[] buf, int max, int minLen)
        {
            StringBuilder sb = new StringBuilder();
            int n = 0;
            for (int i = 0; i + 1 < buf.Length && n < max; i += 2)
            {
                if (buf[i] >= 0x20 && buf[i] < 0x7F && buf[i + 1] == 0)
                {
                    int s = i;
                    StringBuilder t = new StringBuilder();
                    while (i + 1 < buf.Length && buf[i] >= 0x20 && buf[i] < 0x7F && buf[i + 1] == 0 && t.Length < 48) { t.Append((char)buf[i]); i += 2; }
                    if (t.Length >= minLen) { sb.Append(" +").Append(s.ToString("X")).Append("='").Append(t.ToString()).Append('\''); n++; }
                    i -= 2;
                }
            }
            return n + ":" + sb.ToString();
        }

        // Single pass over resident memory: find pointers into tracked objects (holders) and
        // player name strings (ASCII and UTF-16LE).
        private void RefsAndNamesDiag(string label, List<ulong> targets, ulong windowBack, string[] names, string dir)
        {
            try
            {
                Dictionary<ulong, List<ulong>> buckets = new Dictionary<ulong, List<ulong>>();
                for (int i = 0; i < targets.Count; i++)
                {
                    ulong t = targets[i];
                    ulong lo = t > windowBack ? t - windowBack : 0;
                    for (ulong p = lo >> 12; p <= (t >> 12); p++)
                    {
                        List<ulong> lst;
                        if (!buckets.TryGetValue(p, out lst)) { lst = new List<ulong>(); buckets[p] = lst; }
                        lst.Add(t);
                    }
                }
                List<byte[]> pats = new List<byte[]>();
                List<string> plabels = new List<string>();
                for (int i = 0; i < names.Length; i++)
                {
                    pats.Add(Encoding.ASCII.GetBytes(names[i])); plabels.Add(names[i]);
                    pats.Add(Encoding.Unicode.GetBytes(names[i])); plabels.Add(names[i] + "/u");
                }
                System.Diagnostics.Stopwatch sw = System.Diagnostics.Stopwatch.StartNew();
                int pages = 0, failed = 0, refs = 0, nameHits = 0;
                HashSet<string> seen = new HashSet<string>();
                byte[] pg = new byte[4096];
                Log.Info("diag " + label + " start targets=" + targets.Count + " patterns=" + pats.Count);
                _mem.Kernel.ScanRunStarts(_mem.Dtb, 0x10000UL, 0x7FFFFFFFFFFFUL, delegate(ulong runVa, ulong phys)
                {
                    ulong rbase, rsize; uint prot, state;
                    if (!_mem.QueryRegion(runVa, out rbase, out rsize, out prot, out state)) return false;
                    if (state != 0x1000 || rsize == 0) return false;
                    ulong pos = rbase, end = rbase + rsize;
                    if (end < pos) return false;
                    for (; pos < end; pos += 4096)
                    {
                        if (!_mem.Read(pos, pg, 4096)) { failed++; continue; }
                        pages++;
                        if ((pages & 32767) == 0) Log.Info("diag " + label + " progress pages=" + pages + " refs=" + refs + " names=" + nameHits + " ms=" + sw.ElapsedMilliseconds);
                        for (int a = 0; a + 8 <= 4096; a += 8)
                        {
                            ulong v = BitConverter.ToUInt64(pg, a);
                            if (v < 0x10000UL) continue;
                            List<ulong> lst;
                            if (!buckets.TryGetValue(v >> 12, out lst)) continue;
                            for (int ti = 0; ti < lst.Count; ti++)
                            {
                                ulong t = lst[ti];
                                if (v > t + 8 || v + windowBack < t) continue;
                                ulong at = pos + (ulong)a;
                                if (at >= t && at < t + 0x20000UL) continue;
                                string key = at.ToString("X") + ">" + v.ToString("X");
                                if (!seen.Add(key)) continue;
                                byte[] qb = new byte[8];
                                if (!_mem.Read(v, qb, 8)) continue;
                                ulong q0 = BitConverter.ToUInt64(qb, 0);
                                refs++;
                                if (refs <= 80)
                                {
                                    int lo = Math.Max(0, a - 0x30), hi = Math.Min(4096, a + 0x50);
                                    StringBuilder sb = new StringBuilder();
                                    for (int b = lo; b + 8 <= hi; b += 8)
                                    {
                                        if (b == a) sb.Append('*');
                                        sb.Append(Hex(BitConverter.ToUInt64(pg, b))).Append(' ');
                                    }
                                    Log.Info("diag ref " + label + " at=" + Hex(at) + " -> base=" + Hex(v) + " target=" + Hex(t) + " delta=0x" + (t - v).ToString("X")
                                        + " q0=" + Hex(q0) + " ctx[" + lo.ToString("X") + "]=" + sb.ToString());
                                    RttiDiagAny("ref " + label + " @" + Hex(at), q0);
                                }
                            }
                        }
                        for (int pi = 0; pi < pats.Count; pi++)
                        {
                            byte[] pat = pats[pi];
                            for (int a = 0; a + pat.Length <= 4096; a++)
                            {
                                if (pg[a] != pat[0]) continue;
                                int j = 1; while (j < pat.Length && pg[a + j] == pat[j]) j++;
                                if (j != pat.Length) continue;
                                ulong at = pos + (ulong)a;
                                nameHits++;
                                if (nameHits <= 60)
                                {
                                    int lo = Math.Max(0, a - 0x40), hi = Math.Min(4096, a + 0x60);
                                    StringBuilder sb = new StringBuilder();
                                    for (int b = lo; b + 8 <= hi; b += 8) sb.Append(Hex(BitConverter.ToUInt64(pg, b))).Append(' ');
                                    Log.Info("diag name '" + plabels[pi] + "' at=" + Hex(at) + " ctx[" + lo.ToString("X") + "]=" + sb.ToString());
                                    int cstart = (a & ~7) - 0x100;
                                    if (cstart < 0) cstart = 0;
                                    if (cstart + 0x400 <= 4096)
                                    {
                                        byte[] cbuf = new byte[0x400];
                                        Buffer.BlockCopy(pg, cstart, cbuf, 0, 0x400);
                                        try { File.WriteAllBytes(Path.Combine(dir, "match_name_" + nameHits.ToString("D2") + ".bin"), cbuf); } catch { }
                                    }
                                }
                                a += pat.Length - 1;
                            }
                        }
                    }
                    return false;
                });
                sw.Stop();
                Log.Info("diag " + label + " done pages=" + pages + " failed=" + failed + " refs=" + refs + " names=" + nameHits + " ms=" + sw.ElapsedMilliseconds);
            }
            catch (Exception ex) { Log.Warn("diag " + label + ": " + ex.Message); }
        }

        // One pass over every resident page (module images included; Themida marks CShell pages
        // executable so the old executable-protection filter skipped the shell entirely).
        private void LiveScanDiag(ulong shellVa)
        {
            try
            {
                if (_shellMod != null)
                {
                    ColFallbackDiag("shell", _shellMod, _shellMod.Base + 0x48A39F0UL);
                    ColFallbackDiag("shell+1A8", _shellMod, _shellMod.Base + 0x4888D08UL);
                }
                if (_exeMod != null) ColFallbackDiag("drawprim", _exeMod, _exeMod.Base + 0x598DF8UL);
                // 1) Page-read consistency probe on the page holding the shell global.
                try
                {
                    ulong pb = shellVa & ~0xFFFUL;
                    byte[] p1 = new byte[4096];
                    byte[] p2 = new byte[0x120];
                    bool r1 = _mem.Read(pb, p1, 4096);
                    bool r2 = _mem.Read(shellVa, p2, p2.Length);
                    byte[] pat = Encoding.ASCII.GetBytes("AimMaster");
                    int idx1 = -1;
                    if (r1)
                    {
                        for (int a = 0; a + pat.Length <= 4096; a++)
                        {
                            int j = 0; while (j < pat.Length && p1[a + j] == pat[j]) j++;
                            if (j == pat.Length) { idx1 = a; break; }
                        }
                    }
                    ulong q = 0;
                    byte[] qb = new byte[8];
                    bool r3 = _mem.Read(pb + 0x7F8, qb, 8);
                    bool r4 = _mem.TryReadU64(pb + 0x7F8, out q);
                    Log.Info("diag probe pb=" + Hex(pb) + " r1=" + r1 + " idx1=" + idx1
                        + " p[7F0..808]=" + (r1 ? (Hex(BitConverter.ToUInt64(p1, 0x7F0)) + " " + Hex(BitConverter.ToUInt64(p1, 0x7F8)) + " " + Hex(BitConverter.ToUInt64(p1, 0x800))) : "-")
                        + " | r2=" + r2 + " p2[108]=" + Hex(BitConverter.ToUInt64(p2, 0x108)) + " p2[110]=" + Hex(BitConverter.ToUInt64(p2, 0x110)));
                    ulong qb0, qs0; uint qp0, qst0;
                    bool qr0 = _mem.QueryRegion(pb, out qb0, out qs0, out qp0, out qst0);
                    Log.Info("diag probe2 qr=" + qr0 + " base=" + Hex(qb0) + " size=" + Hex(qs0) + " prot=0x" + qp0.ToString("X") + " state=0x" + qst0.ToString("X")
                        + " r3=" + r3 + ":" + (r3 ? Hex(BitConverter.ToUInt64(qb, 0)) : "-")
                        + " r4=" + r4 + ":" + Hex(q));
                }
                catch (Exception ex) { Log.Warn("diag probe: " + ex.Message); }

                // 2) Dump readable pages of the real engine modules for offline analysis.
                List<ModuleInfo> mods = _mem.EnumerateModules();
                string[] names = new string[] { "Object_x64.dll", "CShell_x64.dll" };
                string[] files = new string[] { "dump_object.bin", "dump_cshell.bin" };
                for (int i = 0; i < names.Length; i++)
                {
                    ModuleInfo m = FindModule(mods, names[i]);
                    if (m == null) { Log.Warn("diag dump missing module " + names[i]); continue; }
                    string outp = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "opencode", files[i]);
                    System.Diagnostics.Stopwatch sw = System.Diagnostics.Stopwatch.StartNew();
                    int ok = 0, bad = 0;
                    try
                    {
                        using (System.IO.FileStream fs = new System.IO.FileStream(outp, System.IO.FileMode.Create, System.IO.FileAccess.Write, System.IO.FileShare.Read))
                        {
                            byte[] pg = new byte[4096];
                            byte[] zero = new byte[4096];
                            for (ulong rva = 0; rva < m.Size; rva += 4096)
                            {
                                if (_mem.Read(m.Base + rva, pg, 4096)) { fs.Write(pg, 0, 4096); ok++; }
                                else { fs.Write(zero, 0, 4096); bad++; }
                            }
                        }
                        Log.Info("diag dump " + names[i] + " base=" + Hex(m.Base) + " size=" + Hex(m.Size) + " ok=" + ok + " bad=" + bad + " ms=" + sw.ElapsedMilliseconds + " -> " + outp);
                    }
                    catch (Exception ex) { Log.Warn("diag dump " + names[i] + ": " + ex.Message); }
                }
            }
            catch (Exception ex) { Log.Warn("diag live: " + ex.Message); }
        }

        // Second pass: find qwords whose value points at (or shortly before) a located object,
        // requiring the target to start with an image vtable pointer when requireVtable is set.
        private void ReverseRefsDiag(string label, List<ulong> targets, ulong windowBack, bool requireVtable)
        {
            try
            {
                Dictionary<ulong, List<ulong>> buckets = new Dictionary<ulong, List<ulong>>();
                for (int i = 0; i < targets.Count; i++)
                {
                    ulong t = targets[i];
                    ulong lo = t > windowBack ? t - windowBack : 0;
                    for (ulong p = lo >> 12; p <= (t >> 12); p++)
                    {
                        List<ulong> lst;
                        if (!buckets.TryGetValue(p, out lst)) { lst = new List<ulong>(); buckets[p] = lst; }
                        lst.Add(t);
                    }
                }
                System.Diagnostics.Stopwatch sw = System.Diagnostics.Stopwatch.StartNew();
                int runs = 0, pages = 0, refs = 0, failed = 0;
                HashSet<string> seen = new HashSet<string>();
                byte[] pg = new byte[4096];
                List<string> lines = new List<string>();
                _mem.Kernel.ScanRunStarts(_mem.Dtb, 0x10000UL, 0x7FFFFFFFFFFFUL, delegate(ulong runVa, ulong phys)
                {
                    runs++;
                    ulong rbase, rsize; uint prot, state;
                    if (!_mem.QueryRegion(runVa, out rbase, out rsize, out prot, out state)) return false;
                    if (state != 0x1000 || rsize == 0) return false;
                    ulong pos = rbase, end = rbase + rsize;
                    if (end < pos) return false;
                    for (; pos < end; pos += 4096)
                    {
                        if (!_mem.Read(pos, pg, 4096)) { failed++; continue; }
                        pages++;
                        if ((pages & 8191) == 0) Log.Info("diag ref progress " + label + " pages=" + pages + " refs=" + refs + " ms=" + sw.ElapsedMilliseconds);
                        for (int a = 0; a + 8 <= 4096; a += 8)
                        {
                            ulong v = BitConverter.ToUInt64(pg, a);
                            if (v < 0x10000UL) continue;
                            List<ulong> lst;
                            if (!buckets.TryGetValue(v >> 12, out lst)) continue;
                            for (int ti = 0; ti < lst.Count; ti++)
                            {
                                ulong t = lst[ti];
                                if (v > t + 8 || v + windowBack < t) continue;
                                byte[] qb = new byte[8];
                                if (!_mem.Read(v, qb, 8)) continue;
                                ulong q0 = BitConverter.ToUInt64(qb, 0);
                                if (requireVtable && !(InImage(_shellMod, q0) || InImage(_exeMod, q0))) continue;
                                ulong at = pos + (ulong)a;
                                string key = at.ToString("X") + ">" + v.ToString("X");
                                if (!seen.Add(key)) continue;
                                refs++;
                                if (refs <= 60)
                                {
                                    int lo = Math.Max(0, a - 0x30), hi = Math.Min(4096, a + 0x50);
                                    StringBuilder sb = new StringBuilder();
                                    for (int b = lo; b < hi; b += 8)
                                    {
                                        if (b == a) sb.Append('*');
                                        sb.Append(Hex(BitConverter.ToUInt64(pg, b))).Append(' ');
                                    }
                                    lines.Add("diag ref " + label + " at=" + Hex(at) + " -> base=" + Hex(v) + " target=" + Hex(t) + " delta=0x" + (t - v).ToString("X")
                                        + " q0=" + Hex(q0) + " ctx[" + lo.ToString("X") + "]=" + sb.ToString());
                                    RttiDiagAny("ref " + label + " @" + Hex(at), q0);
                                }
                            }
                        }
                    }
                    return false;
                });
                sw.Stop();
                Log.Info("diag ref " + label + " done targets=" + targets.Count + " runs=" + runs + " pages=" + pages + " failed=" + failed + " hits=" + refs + " ms=" + sw.ElapsedMilliseconds);
                for (int i = 0; i < lines.Count; i++) Log.Info(lines[i]);
            }
            catch (Exception ex) { Log.Warn("diag ref " + label + ": " + ex.Message); }
        }


        private void DumpShellCandidate(string label, ulong va)
        {
            byte[] h = new byte[0x520];
            if (!_mem.Read(va, h, h.Length)) { Log.Info("diag " + label + " @" + Hex(va) + " unreadable"); return; }
            StringBuilder sb = new StringBuilder();
            for (int o = 0; o < 0x40; o += 8) sb.Append(Hex(BitConverter.ToUInt64(h, o))).Append(' ');
            Log.Info("diag " + label + " @" + Hex(va) + " q[0..40]=" + sb.ToString());
            Log.Info("diag " + label + " fields: inGame(4F4)=" + BitConverter.ToInt32(h, _off.InGame) + " localId(4DC)=" + BitConverter.ToInt32(h, _off.LocalId)
                + " clntBase(460)=" + Hex(BitConverter.ToUInt64(h, _off.ClntBase)) + " health(2DC)=" + BitConverter.ToInt32(h, _off.ShellHealth));
            byte[] pbuf = new byte[Math.Max(_off.PlayerSize, 0x60)];
            for (int i = 0; i < _off.MaxPlayers; i++)
            {
                ulong p = BitConverter.ToUInt64(h, _off.EntitySlots + i * 8);
                if (!IsUserPointer(p)) continue;
                if (!_mem.Read(p, pbuf, pbuf.Length)) { Log.Info("diag " + label + " slot[" + i + "]=" + Hex(p) + " read failed"); continue; }
                int cid = unchecked((sbyte)pbuf[_off.PlayerClientId]);
                int team = unchecked((sbyte)pbuf[_off.PlayerTeam]);
                int hp = BitConverter.ToInt32(pbuf, _off.PlayerHealth);
                ulong obj = BitConverter.ToUInt64(pbuf, _off.PlayerObject);
                char[] nm = new char[_off.PlayerNameLen];
                for (int k = 0; k < nm.Length; k++) { byte c = pbuf[_off.PlayerName + k]; nm[k] = (c >= 32 && c < 127) ? (char)c : '.'; }
                Log.Info("diag " + label + " slot[" + i + "]=" + Hex(p) + " cid=" + cid + " team=" + team + " hp=" + hp + " name='" + new string(nm) + "' obj=" + Hex(obj));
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

        /// <summary>
        /// Score a candidate address of the inline LTClientShell/CClientShell object
        /// (global target: vtable pointer at +0, entity slots at +0x10, LocalId +0x4DC, InGame +0x4F4).
        /// </summary>
        public static int ValidateShellGlobal(ulong globalAddr, ProcessMemory mem, Offsets off)
        {
            int score = 0;
            if (!IsUserPointer(globalAddr) || !mem.IsReadableRegion(globalAddr)) return 0;
            byte[] head = new byte[0x500];
            if (!mem.Read(globalAddr, head, head.Length)) return 0;
            ulong vtbl = BitConverter.ToUInt64(head, 0);
            if (IsUserPointer(vtbl) && mem.IsReadableRegion(vtbl)) score += 1;

            int inGame = BitConverter.ToInt32(head, off.InGame);
            int localId = BitConverter.ToInt32(head, off.LocalId);
            if (inGame == 0 || inGame == 1) score += 1;
            if (localId >= -1 && localId < 64) score += 1;
            if ((inGame == 0 || inGame == 1) && localId >= -1 && localId < 64) score += 2;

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

        /// <summary>Score a candidate address of the inline LT_DRAWPRIM object (matrices at +DpView).</summary>
        public static int ValidateDrawPrimGlobal(ulong globalAddr, ProcessMemory mem, Offsets off)
        {
            int score = 0;
            if (!IsUserPointer(globalAddr) || !mem.IsReadableRegion(globalAddr)) return 0;
            byte[] buf = new byte[0x40 + 0x40 + 24];
            if (!mem.Read(globalAddr + (ulong)off.DpView, buf, buf.Length)) return 0;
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

        private struct SlotLayout
        {
            public int NameOff, HpOff, CharOff, TeamOff, ArmorOff;
            public bool Valid;
        }

        private sealed class SlotCache
        {
            public int Index;
            public ulong Ptr, Vt, Chr;
            public SlotLayout Layout;
            public bool LayoutOk;
            public bool MetaLoaded;
            public string Name = "";
            public int Hp;
            public bool DeadFlag;      // raw CharacFX dead flag (use_dead_flag / charfx_dead)
            public bool Alive;         // effective alive state: Hp > 0 and not dead-flagged
            public int TeamRaw;
            public int Armor;
            public long MetaTick;
            public long HpTick, PosTick;
            public bool PosTrack;
            public bool FootReadOk;
            public bool HasFoot;
            public bool Poison;
            public Vec3 Foot;
            public Vec3 Vel;
            public float Phase;
            public int HpFail, PosFail;
            public uint PosRaw0, PosRaw1, PosRaw2;
        }

        // Every kernel read maps one-shot slots through the driver, so all reads in a snapshot are
        // counted against _pagesThisTick and optional refreshes stop once the budget is reached.
        private bool ReadTick(ulong addr, byte[] buf, int off, int size)
        {
            long before = _mem.KernelPageReads;
            bool ok = _mem.Read(addr, buf, off, size);
            long used = _mem.KernelPageReads - before;
            if (used > 0) _pagesThisTick += used;
            return ok;
        }

        private static int EstPages(ulong addr, int size)
        {
            if (size <= 0) return 0;
            return (int)((((addr & 0xFFFUL) + (ulong)size) + 0xFFFUL) >> 12);
        }

        // Decode the tiny virtual getter thunk (mov/lea [rcx+disp] or movzx eax,byte ptr [rcx+disp])
        // so the class-specific field offset is learned at runtime from the live vtable.
        // kind: 0 = lea rax,[rcx+disp], 1 = mov eax,[rcx+disp], 2 = mov rax,[rcx+disp], 3 = movzx eax,byte [rcx+disp]
        private int DecodeGetter(ulong fn, int kind, out string fail)
        {
            fail = "";
            if (!IsUserPointer(fn)) { fail = "fn=0x" + fn.ToString("X"); return -1; }
            byte[] b = new byte[12];
            if (!ReadTick(fn, b, 0, b.Length)) { fail = "coderead"; return -1; }
            int disp = -1;
            if (kind == 0)
            {
                if (b[0] == 0x48 && b[1] == 0x8D && b[2] == 0x81) disp = BitConverter.ToInt32(b, 3);
                else if (b[0] == 0x48 && b[1] == 0x8D && b[2] == 0x41) disp = unchecked((sbyte)b[3]);
            }
            else if (kind == 1)
            {
                if (b[0] == 0x8B && b[1] == 0x81) disp = BitConverter.ToInt32(b, 2);
                else if (b[0] == 0x8B && b[1] == 0x41) disp = unchecked((sbyte)b[2]);
            }
            else if (kind == 2)
            {
                if (b[0] == 0x48 && b[1] == 0x8B && b[2] == 0x81) disp = BitConverter.ToInt32(b, 3);
                else if (b[0] == 0x48 && b[1] == 0x8B && b[2] == 0x41) disp = unchecked((sbyte)b[3]);
            }
            else if (kind == 3)
            {
                if (b[0] == 0x0F && b[1] == 0xB6 && b[2] == 0x81) disp = BitConverter.ToInt32(b, 3);
                else if (b[0] == 0x0F && b[1] == 0xB6 && b[2] == 0x41) disp = unchecked((sbyte)b[3]);
            }
            if (disp <= 0 || disp >= 0x8000)
            {
                fail = "raw=" + b[0].ToString("X2") + " " + b[1].ToString("X2") + " " + b[2].ToString("X2") + " " + b[3].ToString("X2") + " disp=" + disp;
                return -1;
            }
            return disp;
        }

        private int ReadGetterOffset(ulong vtableVa, int index, int kind, out string fail)
        {
            byte[] q = new byte[8];
            if (!ReadTick(vtableVa + (ulong)((long)index * 8), q, 0, q.Length)) { fail = "vtread"; return -1; }
            return DecodeGetter(BitConverter.ToUInt64(q, 0), kind, out fail);
        }

        private SlotLayout GetLayout(ulong vt)
        {
            SlotLayout L;
            if (_layoutCache.TryGetValue(vt, out L)) return L;
            L = new SlotLayout();
            L.NameOff = L.HpOff = L.CharOff = L.TeamOff = L.ArmorOff = -1;
            string f0 = "", f1 = "", f2 = "", f3 = "", f4 = "";
            if (IsUserPointer(vt))
            {
                // One read covers the vtable entries we need; each getter thunk is a single small read.
                int maxIdx = Math.Max(_off.VtName, Math.Max(_off.VtHealth, Math.Max(_off.VtCharFx, Math.Max(_off.VtTeam, _off.VtArmor))));
                int need = (maxIdx + 1) * 8;
                bool block = need > 0 && need <= _vtBuf.Length && ReadTick(vt, _vtBuf, 0, need);
                if (block)
                {
                    L.NameOff = DecodeGetter(BitConverter.ToUInt64(_vtBuf, Math.Max(0, _off.VtName) * 8), 0, out f0);
                    L.HpOff = DecodeGetter(BitConverter.ToUInt64(_vtBuf, Math.Max(0, _off.VtHealth) * 8), 1, out f1);
                    L.CharOff = DecodeGetter(BitConverter.ToUInt64(_vtBuf, Math.Max(0, _off.VtCharFx) * 8), 2, out f2);
                    L.TeamOff = DecodeGetter(BitConverter.ToUInt64(_vtBuf, Math.Max(0, _off.VtTeam) * 8), 3, out f3);
                    L.ArmorOff = DecodeGetter(BitConverter.ToUInt64(_vtBuf, Math.Max(0, _off.VtArmor) * 8), 1, out f4);
                }
                else
                {
                    L.NameOff = ReadGetterOffset(vt, _off.VtName, 0, out f0);
                    L.HpOff = ReadGetterOffset(vt, _off.VtHealth, 1, out f1);
                    L.CharOff = ReadGetterOffset(vt, _off.VtCharFx, 2, out f2);
                    L.TeamOff = ReadGetterOffset(vt, _off.VtTeam, 3, out f3);
                    L.ArmorOff = ReadGetterOffset(vt, _off.VtArmor, 1, out f4);
                }
                L.Valid = L.HpOff >= 0 && L.CharOff >= 0 && L.TeamOff >= 0;
            }
            _layoutCache[vt] = L;
            Log.Info("layout vt=0x" + vt.ToString("X") + " name=0x" + L.NameOff.ToString("X") + " hp=0x" + L.HpOff.ToString("X")
                + " char=0x" + L.CharOff.ToString("X") + " team=0x" + L.TeamOff.ToString("X") + " armor=0x" + L.ArmorOff.ToString("X")
                + " ok=" + (L.Valid ? 1 : 0)
                + (L.Valid ? "" : " fail=" + f0 + "|" + f1 + "|" + f2 + "|" + f3 + "|" + f4));
            return L;
        }

        private static string ReadInlineName(byte[] buf, int off, int maxLen)
        {
            StringBuilder sb = new StringBuilder();
            if (off < 0) return "";
            for (int i = 0; i < maxLen && off + i < buf.Length; i++)
            {
                byte b = buf[off + i];
                if (b == 0) break;
                if (b >= 0x20 && b < 0x7F) sb.Append((char)b);
                else if (b >= 0x80) sb.Append((char)b);
                else break;
            }
            return sb.ToString().Trim();
        }

        private static bool IsPlausiblePos(Vec3 p)
        {
            if (!p.IsFinite) return false;
            if (Math.Abs(p.X) > 1000000f || Math.Abs(p.Y) > 1000000f || Math.Abs(p.Z) > 1000000f) return false;
            return true;
        }

        // Camera position from the view matrix.
        // mode 0: column-vector matrix, translation in M3,M7,M11 (eye = -R^-1 * T)
        // mode 1: row-vector matrix p' = p*R + T, translation in M12,M13,M14 (eye = -T * R^-1)
        // mode 2: column formula with T from M12,M13,M14
        // mode 3: row formula with T from M3,M7,M11
        private static bool CameraFromView(Mat4 m, int mode, out Vec3 eye)
        {
            eye = new Vec3(0, 0, 0);
            float a00 = m.M0, a01 = m.M1, a02 = m.M2;
            float a10 = m.M4, a11 = m.M5, a12 = m.M6;
            float a20 = m.M8, a21 = m.M9, a22 = m.M10;
            float tx, ty, tz;
            if (mode == 0 || mode == 3) { tx = m.M3; ty = m.M7; tz = m.M11; }
            else { tx = m.M12; ty = m.M13; tz = m.M14; }
            float det = a00 * (a11 * a22 - a12 * a21) - a01 * (a10 * a22 - a12 * a20) + a02 * (a10 * a21 - a11 * a20);
            if (Math.Abs(det) < 1e-12f) return false;
            float inv00 = (a11 * a22 - a12 * a21), inv01 = (a02 * a21 - a01 * a22), inv02 = (a01 * a12 - a02 * a11);
            float inv10 = (a12 * a20 - a10 * a22), inv11 = (a00 * a22 - a02 * a20), inv12 = (a02 * a10 - a00 * a12);
            float inv20 = (a10 * a21 - a11 * a20), inv21 = (a01 * a20 - a00 * a21), inv22 = (a00 * a11 - a01 * a10);
            float id = 1f / det;
            if (mode == 0 || mode == 2)
            {
                eye = new Vec3(
                    -(inv00 * tx + inv01 * ty + inv02 * tz) * id,
                    -(inv10 * tx + inv11 * ty + inv12 * tz) * id,
                    -(inv20 * tx + inv21 * ty + inv22 * tz) * id);
            }
            else
            {
                eye = new Vec3(
                    -(tx * inv00 + ty * inv10 + tz * inv20) * id,
                    -(tx * inv01 + ty * inv11 + tz * inv21) * id,
                    -(tx * inv02 + ty * inv12 + tz * inv22) * id);
            }
            return eye.IsFinite;
        }

        private static float HorizDist(Vec3 a, Vec3 b)
        {
            float dx = a.X - b.X, dz = a.Z - b.Z;
            return (float)Math.Sqrt(dx * dx + dz * dz);
        }

        private static string F(float v) { return v.ToString("0.##", CultureInfo.InvariantCulture); }

        private static string VStr(Vec3 v)
        {
            return "(" + F(v.X) + "," + F(v.Y) + "," + F(v.Z) + ")";
        }

        private static string MatStr(Mat4 m)
        {
            return "[" + F(m.M0) + " " + F(m.M1) + " " + F(m.M2) + " " + F(m.M3) + " | "
                + F(m.M4) + " " + F(m.M5) + " " + F(m.M6) + " " + F(m.M7) + " | "
                + F(m.M8) + " " + F(m.M9) + " " + F(m.M10) + " " + F(m.M11) + " | "
                + F(m.M12) + " " + F(m.M13) + " " + F(m.M14) + " " + F(m.M15) + "]";
        }

        private static string MatStrRaw(Mat4 m)
        {
            return "[" + m.M0.ToString("R", CultureInfo.InvariantCulture) + " " + m.M1.ToString("R", CultureInfo.InvariantCulture) + " " + m.M2.ToString("R", CultureInfo.InvariantCulture) + " " + m.M3.ToString("R", CultureInfo.InvariantCulture) + " | "
                + m.M4.ToString("R", CultureInfo.InvariantCulture) + " " + m.M5.ToString("R", CultureInfo.InvariantCulture) + " " + m.M6.ToString("R", CultureInfo.InvariantCulture) + " " + m.M7.ToString("R", CultureInfo.InvariantCulture) + " | "
                + m.M8.ToString("R", CultureInfo.InvariantCulture) + " " + m.M9.ToString("R", CultureInfo.InvariantCulture) + " " + m.M10.ToString("R", CultureInfo.InvariantCulture) + " " + m.M11.ToString("R", CultureInfo.InvariantCulture) + " | "
                + m.M12.ToString("R", CultureInfo.InvariantCulture) + " " + m.M13.ToString("R", CultureInfo.InvariantCulture) + " " + m.M14.ToString("R", CultureInfo.InvariantCulture) + " " + m.M15.ToString("R", CultureInfo.InvariantCulture) + "]";
        }

        private int ObjReadSize()
        {
            int n = _off.ObjReadSize;
            if (n < 0x2400) n = 0x2400;
            if (n > _workBuf.Length) n = _workBuf.Length;
            return n;
        }

        private static void MarkField(bool[] need, int off, int size, int objSize)
        {
            if (off < 0 || off >= objSize) return;
            int first = off >> 12;
            int last = (off + size - 1) >> 12;
            for (int p = first; p <= last && p < need.Length; p++) need[p] = true;
        }

        // Read only the 4 KB pages that hold the needed fields (keeps kernel slot use low).
        private int ReadObjPages(ulong ptr, SlotLayout L, bool includeName)
        {
            int objSize = ObjReadSize();
            int npages = (objSize + 0xFFF) >> 12;
            if (npages > 8) npages = 8;
            bool[] need = new bool[8];
            MarkField(need, L.HpOff, 4, objSize);
            MarkField(need, L.TeamOff, 1, objSize);
            MarkField(need, L.ArmorOff, 4, objSize);
            MarkField(need, L.CharOff, 8, objSize);
            if (includeName) MarkField(need, L.NameOff, 24, objSize);
            int count = 0;
            for (int p = 0; p < npages; p++)
            {
                if (!need[p]) continue;
                int off = p * 0x1000;
                int len = Math.Min(0x1000, objSize - off);
                if (len <= 0) continue;
                Array.Clear(_workBuf, off, len);
                if (!ReadTick(ptr + (ulong)off, _workBuf, off, len)) return -1;
                count++;
            }
            return count;
        }

        private void ResetSlots()
        {
            for (int i = 0; i < _slots.Length; i++)
            {
                SlotCache sc = _slots[i];
                if (sc == null) continue;
                sc.Ptr = 0; sc.Vt = 0; sc.Chr = 0; sc.LayoutOk = false; sc.MetaLoaded = false;
                sc.Name = ""; sc.Hp = 0; sc.TeamRaw = 0; sc.Armor = 0; sc.MetaTick = 0;
                sc.HpTick = 0; sc.PosTick = 0; sc.HpFail = 0; sc.PosFail = 0;
                sc.PosTrack = false; sc.FootReadOk = false; sc.HasFoot = false; sc.Poison = false;
                sc.DeadFlag = false; sc.Alive = false;
                sc.Foot = new Vec3(0, 0, 0); sc.Vel = new Vec3(0, 0, 0); sc.Phase = 0f;
                sc.PosRaw0 = sc.PosRaw1 = sc.PosRaw2 = 0;
            }
            _metaCursor = 0;
            _localIdxHint = -1;
            _localTeamHint = 0;
            _deadLogs = 0;
            _slotPtrs[0] = 0;
        }

        private void LoadSlotMeta(SlotCache sc, ulong ptr, long now, bool firstSight)
        {
            sc.MetaTick = now;
            sc.PosTrack = false;
            if (!IsUserPointer(ptr))
            {
                sc.Ptr = 0; sc.Vt = 0; sc.Chr = 0; sc.MetaLoaded = false; sc.LayoutOk = false;
                sc.HasFoot = false; sc.Poison = false; sc.FootReadOk = false;
                sc.Name = ""; sc.Hp = 0; sc.TeamRaw = 0; sc.Armor = 0;
                sc.HpTick = 0; sc.PosTick = 0; sc.Vel = new Vec3(0, 0, 0); sc.Phase = 0f;
                sc.DeadFlag = false; sc.Alive = false;
                return;
            }
            if (ptr != sc.Ptr)
            {
                sc.Ptr = ptr; sc.MetaLoaded = false; sc.LayoutOk = false; sc.Name = ""; sc.Hp = 0;
                sc.TeamRaw = 0; sc.Armor = 0; sc.Chr = 0; sc.HasFoot = false; sc.Poison = false; sc.FootReadOk = false;
                sc.HpTick = 0; sc.PosTick = 0; sc.Vel = new Vec3(0, 0, 0); sc.Phase = 0f;
                sc.DeadFlag = false; sc.Alive = false;
                firstSight = true;
            }
            bool reload = firstSight || !sc.MetaLoaded;
            if (reload)
            {
                if (!ReadTick(ptr, _vt8, 0, 8)) return;
                sc.Vt = BitConverter.ToUInt64(_vt8, 0);
                sc.Layout = GetLayout(sc.Vt);
                sc.LayoutOk = sc.Layout.Valid;
                if (!sc.LayoutOk) return;
            }
            bool wantName = reload || sc.Name.Length == 0;
            int got = ReadObjPages(ptr, sc.Layout, wantName);
            if (got <= 0) return;
            SlotLayout L = sc.Layout;
            if (wantName && L.NameOff >= 0)
            {
                string nm = ReadInlineName(_workBuf, L.NameOff, 24).Trim();
                sc.Name = nm.Length > 0 ? nm : ("Player" + sc.Index);
            }
            if (L.HpOff >= 0) sc.Hp = BitConverter.ToInt32(_workBuf, L.HpOff);
            if (L.TeamOff >= 0 && L.TeamOff < _workBuf.Length) sc.TeamRaw = _workBuf[L.TeamOff];
            if (L.ArmorOff >= 0) sc.Armor = BitConverter.ToInt32(_workBuf, L.ArmorOff);
            if (L.CharOff >= 0) sc.Chr = BitConverter.ToUInt64(_workBuf, L.CharOff);
            sc.MetaLoaded = true;
            sc.MetaTick = now;
            if (L.HpOff >= 0) sc.HpTick = now;
            if (reload)
            {
                // Fresh load (or post-respawn reload): start from the HP state; the dead flag is
                // read on the next live poll and can immediately flip the slot to dead.
                sc.Alive = sc.Hp > 0 && !(_off.UseDeadFlag && sc.DeadFlag);
            }
            if (sc.Alive && IsUserPointer(sc.Chr))
            {
                sc.PosTrack = true;
                if (reload) { sc.HasFoot = false; sc.Poison = false; sc.FootReadOk = false; sc.Vel = new Vec3(0, 0, 0); sc.PosTick = 0; }
            }
        }

        private void ReadSlotPos(SlotCache sc)
        {
            Array.Clear(_posBuf, 0, 12);
            if (!ReadTick(sc.Chr + (ulong)_off.CharFxPos, _posBuf, 0, 12))
            {
                sc.FootReadOk = false;
                sc.PosFail++;
                if (sc.PosFail >= 2) { sc.HasFoot = false; sc.Vel = new Vec3(0, 0, 0); }
                return;
            }
            long now = Environment.TickCount;
            uint r0 = BitConverter.ToUInt32(_posBuf, 0), r1 = BitConverter.ToUInt32(_posBuf, 4), r2 = BitConverter.ToUInt32(_posBuf, 8);
            sc.PosRaw0 = r0; sc.PosRaw1 = r1; sc.PosRaw2 = r2;
            sc.FootReadOk = true;
            Vec3 f = new Vec3(BitConverter.ToSingle(_posBuf, 0), BitConverter.ToSingle(_posBuf, 4), BitConverter.ToSingle(_posBuf, 8));
            bool poison = r0 == 0xFF000000u && r1 == 0xFF000000u && r2 == 0xFF000000u;
            if (poison)
            {
                // First-person model: posA is the -1.7014e38 sentinel, keep re-checking only at meta refresh cadence.
                sc.Poison = true; sc.HasFoot = false; sc.PosTrack = false;
                sc.Vel = new Vec3(0, 0, 0); sc.PosTick = 0;
            }
            else if (IsPlausiblePos(f) && f.Length() > 0.5f)
            {
                // Real world position (world units are inches). Estimate a smoothed velocity from
                // consecutive samples and advance a distance-driven walk phase for the skeleton.
                if (sc.HasFoot && sc.PosTick != 0)
                {
                    long ms = unchecked(now - sc.PosTick);
                    if (ms >= 4 && ms <= 400)
                    {
                        Vec3 disp = f - sc.Foot;
                        float dist = disp.Length();
                        if (dist < 1.2f)
                        {
                            sc.Vel = sc.Vel * 0.55f;
                        }
                        else
                        {
                            float dts = ms / 1000f;
                            Vec3 raw = disp * (1f / dts);
                            float sp = raw.Length();
                            if (sp > 900f) raw = raw * (900f / sp);
                            sc.Vel = sc.Vel * 0.35f + raw * 0.65f;
                            sc.Phase += dist * 0.055f;
                            if (sc.Phase > 6.2831853f) sc.Phase -= 6.2831853f;
                            if (sc.Phase < 0f) sc.Phase += 6.2831853f;
                        }
                    }
                }
                else
                {
                    sc.Vel = new Vec3(0, 0, 0);
                }
                sc.Poison = false; sc.HasFoot = true; sc.Foot = f;
                sc.PosTick = now; sc.PosFail = 0;
            }
            else if (IsPlausiblePos(f))
            {
                // (0,0,0) / denormal garbage = player not in PVS yet: keep polling cheaply (1 page per tick).
                sc.Poison = false; sc.HasFoot = false; sc.Vel = new Vec3(0, 0, 0); sc.PosTick = now; sc.PosFail = 0;
            }
            else
            {
                sc.Poison = false; sc.HasFoot = false; sc.Vel = new Vec3(0, 0, 0);
                sc.PosFail++;
                if (sc.PosFail >= 3) sc.PosTrack = false;
            }
        }

        private static void ClearSlotFoot(SlotCache sc)
        {
            sc.PosTrack = false;
            sc.HasFoot = false;
            sc.FootReadOk = false;
            sc.Vel = new Vec3(0, 0, 0);
            sc.PosTick = 0;
        }

        // Reads only the 4-byte HP field (1 page) every snapshot. The alive/dead transition is
        // applied centrally in ApplySlotAliveState (HP <= 0 or CharacFX dead flag set).
        private void ReadSlotHp(SlotCache sc)
        {
            if (sc.Layout.HpOff < 0) return;
            if (!ReadTick(sc.Ptr + (ulong)sc.Layout.HpOff, _hpBuf, 0, 4))
            {
                sc.HpFail++;
                return;
            }
            int hp = BitConverter.ToInt32(_hpBuf, 0);
            if (hp < 0) hp = 0;
            sc.Hp = hp;
            sc.HpTick = Environment.TickCount;
            sc.HpFail = 0;
        }

        // Reads the 1-byte CharacterFx death flag (offset 0x760 by default). This is the reliable
        // death signal: the player-info HP getter can still report > 0 on a corpse, which used to
        // leave the skeleton/box on screen after death.
        private void ReadSlotDead(SlotCache sc)
        {
            if (!_off.UseDeadFlag || _off.CharFxDead == 0) { sc.DeadFlag = false; return; }
            if (!IsUserPointer(sc.Chr)) return;
            if (!ReadTick(sc.Chr + (ulong)_off.CharFxDead, _hpBuf, 0, 1)) return; // keep last flag
            sc.DeadFlag = _hpBuf[0] != 0;
        }

        // Applies the effective alive state. Becoming dead clears the cached foot/position so the
        // slot is dropped from the snapshot; becoming alive again is a respawn and forces a fresh
        // metadata/CharacFX load on the next tick.
        private void ApplySlotAliveState(SlotCache sc, bool alive)
        {
            bool wasAlive = sc.Alive;
            if (alive == wasAlive)
            {
                if (!alive) ClearSlotFoot(sc);
                return;
            }
            sc.Alive = alive;
            if (!alive)
            {
                ClearSlotFoot(sc);
                return;
            }
            sc.MetaLoaded = false;
            sc.MetaTick = 0;
            sc.HpTick = 0;
            sc.Chr = 0;
            sc.Poison = false;
            sc.DeadFlag = false;
            ClearSlotFoot(sc);
        }

        private Snapshot BuildSnapshot()
        {
            Snapshot s = new Snapshot();
            s.Time = Environment.TickCount;
            s.Attached = true;
            long now = s.Time;
            _pagesThisTick = 0;
            int nSlots = Math.Min(_off.MaxPlayers, _slots.Length);
            if (nSlots < 0) nSlots = 0;
            int budget = _off.MaxPagesPerTick;
            if (budget < 16) budget = 16;

            // --- drawprim matrices: one page read per tick
            ulong dpPtr = _drawprimGlobalVa;
            if (IsUserPointer(dpPtr))
            {
                Array.Clear(_dpBuf, 0, _dpBuf.Length);
                if (ReadTick(dpPtr + (ulong)_off.DpView, _dpBuf, 0, _dpBuf.Length))
                {
                    float[] f = new float[32];
                    for (int i = 0; i < 32; i++) f[i] = BitConverter.ToSingle(_dpBuf, i * 4);
                    Mat4 view = Mat4.FromArray(f, 0);
                    Mat4 proj = Mat4.FromArray(f, 16);
                    Viewport vp = new Viewport();
                    vp.X = BitConverter.ToInt32(_dpBuf, 128);
                    vp.Y = BitConverter.ToInt32(_dpBuf, 132);
                    vp.Width = BitConverter.ToInt32(_dpBuf, 136);
                    vp.Height = BitConverter.ToInt32(_dpBuf, 140);
                    vp.MinZ = BitConverter.ToSingle(_dpBuf, 144);
                    vp.MaxZ = BitConverter.ToSingle(_dpBuf, 148);
                    if (view.LooksValid && proj.LooksValid && vp.LooksValid)
                    {
                        s.View = view; s.Proj = proj; s.Vp = vp; s.DrawPrimValid = true;
                    }
                }
            }

            // Camera eye from the view matrix (row-vector inverse convention). Used for the local
            // fallback and for distances/radar when the local model has no world transform.
            Vec3 eye = new Vec3(0, 0, 0);
            bool hasEye = false;
            if (s.DrawPrimValid)
            {
                Vec3 e;
                if (CameraFromView(s.View, 1, out e) && IsPlausiblePos(e)) { eye = e; hasEye = true; }
            }
            s.HasEye = hasEye;
            s.Eye = eye;

            // --- player slot pointer table (shell + EntitySlots, one pointer per player)
            int hdr = _off.EntitySlots + nSlots * 8;
            if (hdr < 0x20) hdr = 0x20;
            if (hdr > _shellBuf.Length) hdr = _shellBuf.Length;
            Array.Clear(_shellBuf, 0, hdr);
            if (!ReadTick(_shellGlobalVa, _shellBuf, 0, hdr))
            {
                SetStatus("attached pid " + _pid + ", shell read failed");
                return s;
            }
            for (int i = 0; i < nSlots; i++)
            {
                int so = _off.EntitySlots + i * 8;
                _slotPtrs[i] = so + 8 <= hdr ? BitConverter.ToUInt64(_shellBuf, so) : 0UL;
            }

            // --- local player's slot / ClientID from LTClientShell.LocalId (1 extra page per tick).
            //     It is 0..23 and matches the slot index; -1/out of range means "not set".
            int shellLid = -1;
            if (IsUserPointer(_shellGlobalVa))
            {
                Array.Clear(_lidBuf, 0, 4);
                if (ReadTick(_shellGlobalVa + (ulong)_off.LocalId, _lidBuf, 0, 4))
                {
                    int lid = BitConverter.ToInt32(_lidBuf, 0);
                    if (lid >= 0 && lid < nSlots) shellLid = lid;
                }
            }
            s.ShellLocalId = shellLid;

            // --- metadata refresh: round-robin, at most 2 slots per snapshot, spread over ticks
            int loads = 0;
            for (int step = 0; step < nSlots && loads < 2; step++)
            {
                int i = (_metaCursor + step) % nSlots;
                if (i < 0) i = 0;
                SlotCache sc = _slots[i];
                ulong p = _slotPtrs[i];
                if (!IsUserPointer(p))
                {
                    if (sc != null && (sc.Ptr != 0 || sc.MetaLoaded || sc.Hp != 0 || sc.Name.Length != 0)) LoadSlotMeta(sc, 0, now, false);
                    continue;
                }
                if (sc == null) { sc = new SlotCache(); sc.Index = i; _slots[i] = sc; }
                bool changed = p != sc.Ptr;
                bool due = changed || !sc.MetaLoaded;
                if (!due)
                {
                    long age = unchecked(now - sc.MetaTick);
                    if (age < 0) age = long.MaxValue;
                    int ttl = sc.Hp > 0 ? _off.MetaRefreshMs : _off.InactiveRefreshMs;
                    due = age >= ttl;
                }
                if (!due) continue;
                if (_pagesThisTick + 8 > budget) break;
                LoadSlotMeta(sc, p, now, changed);
                loads++;
                _metaCursor = (i + 1) % nSlots;
            }

            // --- live HP poll: active slots every tick (dead players vanish immediately); dead slots
            //     only every 4th tick so respawns are picked up quickly. HP and position reads are
            //     mandatory and never skipped because of the optional-refresh budget, otherwise a
            //     high-index slot can show stale HP (dead player still drawn) or a frozen position.
            _tickCounter++;
            bool pollDead = (_tickCounter & 3) == 0;
            bool useDeadFlag = _off.UseDeadFlag && _off.CharFxDead != 0;
            for (int i = 0; i < nSlots; i++)
            {
                SlotCache sc = _slots[i];
                if (sc == null || !sc.MetaLoaded || !sc.LayoutOk || !IsUserPointer(sc.Ptr)) continue;
                if (!sc.Alive && sc.Hp <= 0 && !pollDead) continue;
                ReadSlotHp(sc);
                // If HP could not be read for >350 ms, treat the player as dead so a stale HP
                // value can never keep a corpse/skeleton on screen.
                if (sc.Hp > 0 && sc.HpTick != 0 && unchecked(now - sc.HpTick) > 350) sc.Hp = 0;
                // Death flag: poll every active non-teammate plus the local player (the getter HP
                // can stay > 0 on a dead player; the CharacFX flag flips immediately on death).
                bool skipTeammate = _localTeamHint > 0 && _localIdxHint >= 0 && i != _localIdxHint
                    && !sc.Poison && sc.TeamRaw + 1 == _localTeamHint;
                if (useDeadFlag && !skipTeammate && sc.Hp > 0 && IsUserPointer(sc.Chr)) ReadSlotDead(sc);
                bool aliveNow = sc.Hp > 0 && !(useDeadFlag && sc.DeadFlag);
                bool wasAlive = sc.Alive;
                int dbgHp = sc.Hp; bool dbgFlag = sc.DeadFlag; string dbgName = sc.Name;
                ApplySlotAliveState(sc, aliveNow);
                if (wasAlive != sc.Alive && _deadLogs < 80)
                {
                    _deadLogs++;
                    Log.Info("alive slot=" + i + " name='" + dbgName + "' " + (sc.Alive ? "respawn" : "dead")
                        + " hp=" + dbgHp + " deadFlag=" + (dbgFlag ? 1 : 0));
                }
            }

            // --- world position (CharacFX posA) of active slots. Enemy/unknown-team slots are read
            //     every tick; once the local team is known, teammates' positions are skipped (their
            //     HP is still polled) which frees read budget for a higher snapshot rate.
            for (int i = 0; i < nSlots; i++)
            {
                SlotCache sc = _slots[i];
                if (sc == null || !sc.MetaLoaded || !sc.LayoutOk || !sc.Alive || !IsUserPointer(sc.Chr) || !sc.PosTrack) continue;
                if (_localTeamHint > 0 && _localIdxHint >= 0 && i != _localIdxHint && !sc.Poison
                    && sc.TeamRaw + 1 == _localTeamHint) continue;
                ReadSlotPos(sc);
            }

            // --- active summary
            int activeCount = 0, withFoot = 0, entityCount = 0, poisonCount = 0;
            SlotCache poisonLocal = null;
            for (int i = 0; i < nSlots; i++)
            {
                if (IsUserPointer(_slotPtrs[i])) entityCount++;
                SlotCache sc = _slots[i];
                if (sc == null || sc.Ptr == 0) continue;
                if (!sc.MetaLoaded || !sc.LayoutOk) continue;
                if (sc.Alive && IsUserPointer(sc.Chr))
                {
                    activeCount++;
                    if (sc.HasFoot) withFoot++;
                }
                if (IsUserPointer(sc.Chr) && sc.Poison)
                {
                    poisonCount++;
                    poisonLocal = sc;
                }
            }
            s.EntityCount = entityCount;
            s.ActiveCount = activeCount;
            s.WithFootCount = withFoot;
            s.PoisonCount = poisonCount;
            s.InGame = activeCount > 0;
            if (!s.InGame)
            {
                if (_wasInGame) { _playerDiagDumped = false; _wasInGame = false; _localIdxHint = -1; _localTeamHint = 0; } // log the next match too
                SetStatus("attached pid " + _pid + " (in menu)");
                return s;
            }
            _wasInGame = true;

            // --- one-shot diagnostic burst once a real match is running (2+ active players),
            //     so the log contains the real in-match view/projection and slot layout.
            bool diagNow = !_playerDiagDumped && activeCount >= 2;
            if (diagNow)
            {
                for (int i = 0; i < nSlots; i++)
                {
                    ulong p = _slotPtrs[i];
                    if (!IsUserPointer(p)) continue;
                    SlotCache sc = _slots[i];
                    if (sc == null) { sc = new SlotCache(); sc.Index = i; _slots[i] = sc; }
                    if (sc.Ptr != p || !sc.MetaLoaded) LoadSlotMeta(sc, p, now, true);
                    if (sc.MetaLoaded && sc.LayoutOk && sc.Alive && IsUserPointer(sc.Chr) && sc.PosTrack)
                        ReadSlotPos(sc);
                }
                activeCount = 0; withFoot = 0; entityCount = 0; poisonCount = 0; poisonLocal = null;
                for (int i = 0; i < nSlots; i++)
                {
                    if (IsUserPointer(_slotPtrs[i])) entityCount++;
                    SlotCache sc = _slots[i];
                    if (sc == null || sc.Ptr == 0) continue;
                    if (!sc.MetaLoaded || !sc.LayoutOk) continue;
                    if (sc.Alive && IsUserPointer(sc.Chr))
                    {
                        activeCount++;
                        if (sc.HasFoot) withFoot++;
                    }
                    if (IsUserPointer(sc.Chr) && sc.Poison) { poisonCount++; poisonLocal = sc; }
                }
                s.EntityCount = entityCount;
                s.ActiveCount = activeCount;
                s.WithFootCount = withFoot;
                s.PoisonCount = poisonCount;
                s.InGame = activeCount > 0;
                if (!s.InGame)
                {
                    SetStatus("attached pid " + _pid + " (in menu)");
                    return s;
                }
            }

            // --- local player, in order of reliability:
            //     1) LTClientShell.LocalId (0x4DC) = the local player's slot index (stable, works even
            //        when the local model has a real world position or the camera eye is unknown);
            //     2) the single CharacFX whose posA is the first-person sentinel (0xFF000000 x3);
            //     3) the active player nearest to the camera eye (last resort).
            int localBy = 0;
            SlotCache local = null;
            SlotCache shellSlot = null;
            if (shellLid >= 0)
            {
                SlotCache sc = _slots[shellLid];
                if (sc != null && sc.Ptr != 0 && sc.MetaLoaded && sc.LayoutOk && IsUserPointer(sc.Chr)
                    && (sc.Alive || sc.Poison || sc.HasFoot || sc.Hp <= 0 || (_off.UseDeadFlag && sc.DeadFlag)))
                    shellSlot = sc;
            }
            // A slot position is "near the camera" when it sits under the local eye like a real
            // local player (horizontally close, roughly one eye-height below). If LocalId points to
            // a slot whose foot is far from the eye (e.g. a stale/menu model), don't trust its foot.
            SlotCache nearEye = null;
            if (hasEye)
            {
                float best = float.MaxValue;
                for (int i = 0; i < nSlots; i++)
                {
                    SlotCache sc = _slots[i];
                    if (sc == null || !sc.MetaLoaded || !sc.Alive || !sc.HasFoot) continue;
                    float h = HorizDist(sc.Foot, eye);
                    float above = eye.Y - sc.Foot.Y;
                    if (h > _off.LocalMaxHoriz || above < _off.LocalMinAbove || above > _off.LocalMaxAbove) continue;
                    float score = h + 0.25f * Math.Abs(above - 64f);
                    if (score < best) { best = score; nearEye = sc; }
                }
            }
            if (poisonCount == 1) { local = poisonLocal; localBy = 1; }
            if (local == null && shellSlot != null)
            {
                // Prefer LocalId when its slot either has the first-person sentinel or sits near
                // the camera eye; otherwise use the camera-nearest active player for identity.
                bool near = nearEye == shellSlot;
                if (shellSlot.Poison || near || !hasEye || !shellSlot.Alive)
                {
                    local = shellSlot; localBy = 3;
                }
            }
            if (local == null && nearEye != null) { local = nearEye; localBy = 2; }
            // Last resort: keep the LocalId slot for team detection even if its foot is implausible.
            if (local == null && shellSlot != null) { local = shellSlot; localBy = 3; }

            bool localHasFoot = local != null && local.HasFoot;
            if (localHasFoot && local != null && hasEye)
            {
                float h = HorizDist(local.Foot, eye);
                float above = eye.Y - local.Foot.Y;
                if (h > _off.LocalMaxHoriz || above < _off.LocalMinAbove || above > _off.LocalMaxAbove)
                    localHasFoot = false; // implausible foot: use eye-derived ground position instead
            }
            if (local != null)
            {
                s.LocalValid = true;
                s.LocalId = local.Index;
                s.LocalTeam = local.TeamRaw + 1;
                s.LocalAlive = local.Alive;
                if (localHasFoot) s.LocalAbs = local.Foot;
                else if (hasEye) s.LocalAbs = new Vec3(eye.X, eye.Y - _off.EyeHeight, eye.Z);
                else s.LocalAbs = new Vec3(float.NaN, float.NaN, float.NaN);
            }
            else
            {
                s.LocalValid = false;
                s.LocalId = -1;
                s.LocalTeam = 0;
                s.LocalAlive = false;
                s.LocalAbs = new Vec3(float.NaN, float.NaN, float.NaN);
            }
            s.LocalBy = localBy;
            if (s.LocalValid) { _localIdxHint = s.LocalId; _localTeamHint = s.LocalTeam; }
            else { _localIdxHint = -1; _localTeamHint = 0; }

            // --- one-shot live diagnostic per attach: raw matrices, camera candidates, all slots
            if (diagNow)
            {
                _playerDiagDumped = true;
                Vec3 c0, c1, c2, c3;
                bool ok0 = CameraFromView(s.View, 0, out c0);
                bool ok1 = CameraFromView(s.View, 1, out c1);
                bool ok2 = CameraFromView(s.View, 2, out c2);
                bool ok3 = CameraFromView(s.View, 3, out c3);
                Log.Info("diag view " + MatStrRaw(s.View));
                Log.Info("diag proj " + MatStrRaw(s.Proj));
                Log.Info("diag vp x=" + s.Vp.X + " y=" + s.Vp.Y + " w=" + s.Vp.Width + " h=" + s.Vp.Height
                    + " minz=" + F(s.Vp.MinZ) + " maxz=" + F(s.Vp.MaxZ) + " dpValid=" + (s.DrawPrimValid ? 1 : 0));
                Log.Info("diag cam c0(col,T3)=" + (ok0 ? VStr(c0) : "x") + " c1(row,T12)=" + (ok1 ? VStr(c1) : "x")
                    + " c2(col,T12)=" + (ok2 ? VStr(c2) : "x") + " c3(row,T3)=" + (ok3 ? VStr(c3) : "x"));
                Log.Info("diag match active=" + activeCount + " withFoot=" + withFoot + " poison=" + poisonCount
                    + " local=" + (local == null ? -1 : local.Index) + " by=" + localBy + " localHasFoot=" + (localHasFoot ? 1 : 0)
                    + " eye=" + (hasEye ? VStr(eye) : "x") + " localAbs=" + VStr(s.LocalAbs)
                    + " pages=" + _pagesThisTick + " reads=" + _mem.KernelPageReads);
                for (int i = 0; i < nSlots; i++)
                {
                    SlotCache sc = _slots[i];
                    if (sc == null || sc.Ptr == 0) continue;
                    string pos = sc.HasFoot ? VStr(sc.Foot) : "-";
                    string dc = "-";
                    if (sc.HasFoot)
                    {
                        dc = (ok0 ? F(HorizDist(sc.Foot, c0)) + "/" + F(c0.Y - sc.Foot.Y) : "x") + " "
                           + (ok1 ? F(HorizDist(sc.Foot, c1)) + "/" + F(c1.Y - sc.Foot.Y) : "x") + " "
                           + (ok2 ? F(HorizDist(sc.Foot, c2)) + "/" + F(c2.Y - sc.Foot.Y) : "x") + " "
                           + (ok3 ? F(HorizDist(sc.Foot, c3)) + "/" + F(c3.Y - sc.Foot.Y) : "x");
                    }
                    string sf = "-", sh = "-";
                    if (sc.HasFoot && s.DrawPrimValid)
                    {
                        float px, py, pz;
                        if (W2S.Project(sc.Foot, s.View, s.Proj, s.Vp, out px, out py, out pz)) sf = "(" + F(px) + "," + F(py) + "," + F(pz) + ")";
                        Vec3 head = new Vec3(sc.Foot.X, sc.Foot.Y + _off.HeadHeight, sc.Foot.Z);
                        if (W2S.Project(head, s.View, s.Proj, s.Vp, out px, out py, out pz)) sh = "(" + F(px) + "," + F(py) + "," + F(pz) + ")";
                    }
                    Log.Info("diag p[" + i + "] vt=0x" + sc.Vt.ToString("X") + " name='" + sc.Name + "' hp=" + sc.Hp
                        + " alive=" + (sc.Alive ? 1 : 0) + " deadFlag=" + (sc.DeadFlag ? 1 : 0) + " teamRaw=" + sc.TeamRaw
                        + " armor=" + sc.Armor + " chr=0x" + sc.Chr.ToString("X") + " state=" + (sc.Poison ? "poison" : (sc.HasFoot ? "ok" : "bad"))
                        + " posraw=" + sc.PosRaw0.ToString("X8") + sc.PosRaw1.ToString("X8") + sc.PosRaw2.ToString("X8")
                        + " pos=" + pos + " dC0..3=" + dc + " sFoot=" + sf + " sHead=" + sh);
                }
            }

            // --- renderable players: alive, known enemies of the local player only.
            //     Teammates, the local player and dead players are never listed.
            bool haveLocalTeam = s.LocalValid;
            for (int i = 0; i < nSlots; i++)
            {
                SlotCache sc = _slots[i];
                if (sc == null || !sc.MetaLoaded || !sc.Alive || !IsUserPointer(sc.Chr)) continue;
                if (sc.HpTick == 0 || unchecked(now - sc.HpTick) > 350) continue; // no fresh HP = never draw
                if (sc == local) continue;
                if (!sc.HasFoot) continue;
                if (sc.PosTick == 0 || unchecked(now - sc.PosTick) > 400) continue; // no fresh position
                if (!haveLocalTeam) continue;
                int team = sc.TeamRaw + 1;
                if (team == s.LocalTeam) continue; // teammate: no ESP, no aim
                PlayerSnap p = new PlayerSnap();
                p.ClientId = sc.Index;
                p.Team = team;
                p.Health = sc.Hp;
                p.IsAlly = false;
                p.IsEnemy = true;
                p.Name = sc.Name.Length > 0 ? sc.Name : ("Player" + sc.Index);
                p.Foot = sc.Foot;
                p.Abs = sc.Foot;
                p.Velocity = sc.Vel;
                p.WalkPhase = sc.Phase;
                p.Head = new Vec3(sc.Foot.X, sc.Foot.Y + _off.HeadHeight, sc.Foot.Z);
                float dist = 0f;
                // Game world units are inches (player height 72 = 6 ft), so 1 unit = 0.0254 m.
                if (s.LocalAbs.IsFinite) dist = Vec3.Distance(sc.Foot, s.LocalAbs) * 0.0254f;
                else if (hasEye) dist = Vec3.Distance(sc.Foot, eye) * 0.0254f;
                p.Distance = dist;
                s.Players.Add(p);
            }

            PlayersSeenTotal += s.Players.Count;
            if (s.LocalValid)
                SetStatus("attached pid " + _pid + " | players " + s.Players.Count + " | local " + s.LocalId + " team " + (s.LocalTeam == 1 ? "GR" : (s.LocalTeam == 2 ? "BL" : "?")));
            else
                SetStatus("attached pid " + _pid + " | players " + s.Players.Count + " | local not found");
            return s;
        }
    }
}
