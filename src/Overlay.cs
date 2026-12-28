using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace CFESP
{
    /// <summary>
    /// Click-through, never-focused, topmost layered overlay that follows the game's client area.
    /// Content is drawn into a managed 32bpp premultiplied bitmap and pushed with UpdateLayeredWindow.
    /// </summary>
    public sealed class Overlay : IDisposable
    {
        // Neutral class name / empty title: the window is enumerable by anti-cheat and capture tools,
        // so it should not carry the tool's name.
        private const string ClassName = "WindowsForms10.Window.8.app.0.141b42a_r6_ad1";

        private IntPtr _hwnd = IntPtr.Zero;
        private Native.WndProc _wndProc;
        private bool _visible;
        private volatile bool _closeRequested;
        private IntPtr _screenDc = IntPtr.Zero;
        private IntPtr _memDc = IntPtr.Zero;
        private IntPtr _dib = IntPtr.Zero;
        private IntPtr _dibBits = IntPtr.Zero;
        private IntPtr _oldBmp = IntPtr.Zero;
        private int _surfW, _surfH;
        private Bitmap _bitmap;
        private Graphics _graphics;

        private readonly Native.EnumWindowsProc _enumProc;
        private IntPtr _gameHwnd = IntPtr.Zero;
        private int _lastPidLogged = -1;
        private string _gameDesc = "";

        private sealed class TrackEntry
        {
            public Vec3 PrevFoot, CurrFoot;
            public double PrevMs, CurrMs, LastSeenMs;
            public bool HasSample;
        }
        private readonly Dictionary<int, TrackEntry> _tracks = new Dictionary<int, TrackEntry>();
        private long _lastTrackSnapTime = -1;
        private double _lastPruneMs;
        private const double RenderDelayMs = 40.0; // half a 15 Hz tick: smooth interpolation with minimal lag

        [DllImport("winmm.dll")]
        private static extern uint timeBeginPeriod(uint uMilliseconds);
        [DllImport("winmm.dll")]
        private static extern uint timeEndPeriod(uint uMilliseconds);

        public Overlay()
        {
            _wndProc = WindowProc;
            _enumProc = EnumWindowProc;
        }

        private IntPtr WindowProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
        {
            if (msg == 0x0010) { _closeRequested = true; return IntPtr.Zero; } // WM_CLOSE -> graceful shutdown
            if (msg == Native.WM_NCHITTEST) return new IntPtr(Native.HTTRANSPARENT);
            if (msg == Native.WM_MOUSEACTIVATE) return new IntPtr(Native.MA_NOACTIVATE);
            if (msg == Native.WM_ERASEBKGND) return new IntPtr(1);
            return Native.DefWindowProc(hWnd, msg, wParam, lParam);
        }

        public bool Create()
        {
            IntPtr hInstance = Native.GetModuleHandle(null);
            Native.WNDCLASSEX wc = new Native.WNDCLASSEX();
            wc.cbSize = (uint)Marshal.SizeOf(typeof(Native.WNDCLASSEX));
            wc.style = 0;
            wc.lpfnWndProc = _wndProc;
            wc.hInstance = hInstance;
            wc.lpszClassName = ClassName;
            ushort atom = Native.RegisterClassEx(ref wc);
            if (atom == 0)
            {
                int err = Marshal.GetLastWin32Error();
                if (err != 1410) // ERROR_CLASS_ALREADY_EXISTS
                {
                    Log.Error("RegisterClassEx failed: " + ProcessMemory.Win32Message(err));
                    return false;
                }
            }

            int exStyle = Native.WS_EX_LAYERED | Native.WS_EX_TRANSPARENT | Native.WS_EX_TOOLWINDOW
                | Native.WS_EX_NOACTIVATE | Native.WS_EX_TOPMOST;
            _hwnd = Native.CreateWindowEx(exStyle, ClassName, "", Native.WS_POPUP,
                0, 0, 100, 100, IntPtr.Zero, IntPtr.Zero, hInstance, IntPtr.Zero);
            if (_hwnd == IntPtr.Zero)
            {
                Log.Error("CreateWindowEx failed: " + ProcessMemory.Win32Message(Marshal.GetLastWin32Error()));
                return false;
            }
            _screenDc = Native.GetDC(IntPtr.Zero);
            if (_screenDc == IntPtr.Zero)
            {
                Log.Error("GetDC(screen) failed");
                return false;
            }
            return true;
        }

        public void Dispose()
        {
            ReleaseSurface();
            if (_screenDc != IntPtr.Zero)
            {
                Native.ReleaseDC(IntPtr.Zero, _screenDc);
                _screenDc = IntPtr.Zero;
            }
            if (_hwnd != IntPtr.Zero)
            {
                Native.DestroyWindow(_hwnd);
                _hwnd = IntPtr.Zero;
            }
        }

        private void ReleaseSurface()
        {
            if (_graphics != null) { try { _graphics.Dispose(); } catch { } _graphics = null; }
            if (_bitmap != null) { try { _bitmap.Dispose(); } catch { } _bitmap = null; }
            if (_memDc != IntPtr.Zero)
            {
                if (_oldBmp != IntPtr.Zero) { Native.SelectObject(_memDc, _oldBmp); _oldBmp = IntPtr.Zero; }
                Native.DeleteDC(_memDc);
                _memDc = IntPtr.Zero;
            }
            if (_dib != IntPtr.Zero) { Native.DeleteObject(_dib); _dib = IntPtr.Zero; }
            _dibBits = IntPtr.Zero;
            _surfW = 0; _surfH = 0;
        }

        private bool EnsureSurface(int w, int h)
        {
            if (w < 8 || h < 8) return false;
            if (w == _surfW && h == _surfH && _memDc != IntPtr.Zero && _graphics != null) return true;
            ReleaseSurface();

            _bitmap = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
            _graphics = Graphics.FromImage(_bitmap);

            Native.BITMAPINFOHEADER bi = new Native.BITMAPINFOHEADER();
            bi.biSize = (uint)Marshal.SizeOf(typeof(Native.BITMAPINFOHEADER));
            bi.biWidth = w;
            bi.biHeight = -h; // top-down
            bi.biPlanes = 1;
            bi.biBitCount = 32;
            bi.biCompression = Native.BI_RGB;
            _dib = Native.CreateDIBSection(_screenDc, ref bi, Native.DIB_RGB_COLORS, out _dibBits, IntPtr.Zero, 0);
            if (_dib == IntPtr.Zero)
            {
                Log.Error("CreateDIBSection failed: " + ProcessMemory.Win32Message(Marshal.GetLastWin32Error()));
                return false;
            }
            _memDc = Native.CreateCompatibleDC(_screenDc);
            if (_memDc == IntPtr.Zero)
            {
                Log.Error("CreateCompatibleDC failed");
                return false;
            }
            _oldBmp = Native.SelectObject(_memDc, _dib);
            _surfW = w;
            _surfH = h;
            return true;
        }

        private void Present(int x, int y, int w, int h)
        {
            // Copy managed bitmap pixels into the DIB (both are 32bpp, top-down, stride = w*4).
            BitmapData bd = _bitmap.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
            try
            {
                int rowBytes = w * 4;
                if (bd.Stride == rowBytes)
                {
                    CopyMemory(_dibBits, bd.Scan0, (UIntPtr)(uint)(rowBytes * h));
                }
                else
                {
                    for (int row = 0; row < h; row++)
                    {
                        CopyMemory(_dibBits + row * rowBytes, bd.Scan0 + row * bd.Stride, (UIntPtr)(uint)rowBytes);
                    }
                }
            }
            finally
            {
                _bitmap.UnlockBits(bd);
            }

            Native.POINT dst = new Native.POINT();
            dst.X = x; dst.Y = y;
            Native.SIZE size = new Native.SIZE();
            size.cx = w; size.cy = h;
            Native.POINT src = new Native.POINT();
            src.X = 0; src.Y = 0;
            Native.BLENDFUNCTION blend = new Native.BLENDFUNCTION();
            blend.BlendOp = Native.AC_SRC_OVER;
            blend.BlendFlags = 0;
            blend.SourceConstantAlpha = 255;
            blend.AlphaFormat = Native.AC_SRC_ALPHA;
            bool ok = Native.UpdateLayeredWindow(_hwnd, IntPtr.Zero, ref dst, ref size, _memDc, ref src, 0, ref blend, Native.ULW_ALPHA);
            if (!ok)
            {
                Log.Error("UpdateLayeredWindow failed: " + ProcessMemory.Win32Message(Marshal.GetLastWin32Error()));
            }
        }

        [DllImport("kernel32.dll", SetLastError = true, EntryPoint = "RtlMoveMemory")]
        private static extern void CopyMemory(IntPtr dest, IntPtr src, UIntPtr length);

        // ------------------------------------------------------------------
        // Main overlay loop
        // ------------------------------------------------------------------

        public void Run(CancellationToken token, Engine engine, Config cfg, bool demo, Action pollHotkeys)
        {
            Stopwatch sw = Stopwatch.StartNew();
            double frameMs = 1000.0 / Math.Max(5, cfg.RenderFps);
            double nextFrame = 0;
            int frameCounter = 0;
            timeBeginPeriod(1); // 1 ms scheduler resolution for steady 60 fps pacing

            while (!token.IsCancellationRequested && !_closeRequested)
            {
                // Close the tool automatically when the game process exits (no background leftovers).
                if (!demo && engine != null && engine.GameExited) break;
                try
                {
                    if (pollHotkeys != null) pollHotkeys();
                    PumpMessages();

                    double now = sw.Elapsed.TotalMilliseconds;
                    if (now < nextFrame)
                    {
                        double rem = nextFrame - now;
                        if (rem > 2.0) Thread.Sleep((int)(rem - 1.0));
                        else if (rem > 0.6) Thread.Sleep(0);
                        else Thread.SpinWait(40);
                        continue;
                    }
                    nextFrame += frameMs;
                    if (nextFrame < now - 100) nextFrame = now + frameMs; // recover from long stalls

                    frameCounter++;
                    int ox, oy, ow, oh;
                    Snapshot snap;
                    string statusLine, extraLine;
                    bool show = false;

                    if (demo)
                    {
                        int sw2 = GetSystemMetrics(0);
                        int sh2 = GetSystemMetrics(1);
                        ox = 0; oy = 0; ow = sw2; oh = sh2;
                        snap = Demo.Build(sw2, sh2, sw.Elapsed.TotalSeconds);
                        statusLine = "DEMO MODE (no game memory read)";
                        extraLine = "Run without --demo to attach to crossfire.exe";
                        show = true;
                    }
                    else
                    {
                        Snapshot cur = engine.Current;
                        statusLine = engine.Status;
                        extraLine = BuildDiag(engine);
                        ox = 0; oy = 0; ow = 0; oh = 0;
                        snap = cur;
                        double nowMs = sw.Elapsed.TotalMilliseconds;
                        if (cur != null && cur.Attached && cur.Players.Count > 0)
                            ProcessSnapshot(cur, nowMs);
                        if (engine.Pid != 0 && cur.Attached)
                        {
                            if (frameCounter % 5 == 0 || _gameHwnd == IntPtr.Zero) RefreshGameWindow(engine.Pid);
                            Native.RECT cr;
                            if (_gameHwnd != IntPtr.Zero && !Native.IsIconic(_gameHwnd) && Native.GetClientRect(_gameHwnd, out cr))
                            {
                                int cw = cr.Right - cr.Left, ch = cr.Bottom - cr.Top;
                                if (cw >= 64 && ch >= 64 && IsGameForeground(_gameHwnd))
                                {
                                    Native.POINT org = new Native.POINT();
                                    org.X = 0; org.Y = 0;
                                    if (Native.ClientToScreen(_gameHwnd, ref org))
                                    {
                                        ox = org.X; oy = org.Y; ow = cw; oh = ch;
                                        show = true;
                                    }
                                }
                            }
                        }
                        // Mouse-based aim assist / recoil compensation only while the game is foreground.
                        // Aimbot uses the freshest snapshot (with its own lightweight velocity lead);
                        // the renderer gets an interpolated snapshot (slightly delayed, much smoother).
                        if (show)
                        {
                            Aimbot.Update(cur, cfg, ow, oh);
                            snap = BuildRenderSnapshot(cur, nowMs);
                        }
                    }

                    if (!show)
                    {
                        if (_visible)
                        {
                            Native.ShowWindow(_hwnd, Native.SW_HIDE);
                            _visible = false;
                        }
                        Thread.Sleep(20);
                        continue;
                    }

                    if (!EnsureSurface(ow, oh)) { Thread.Sleep(100); continue; }

                    Renderer.Draw(_graphics, ow, oh, snap, cfg, demo, statusLine, extraLine);
                    Present(ox, oy, ow, oh);

                    if (!_visible)
                    {
                        Native.ShowWindow(_hwnd, Native.SW_SHOWNOACTIVATE);
                        Native.SetWindowPos(_hwnd, Native.HWND_TOPMOST, ox, oy, ow, oh, Native.SWP_NOACTIVATE | Native.SWP_SHOWWINDOW);
                        _visible = true;
                    }
                    else if (frameCounter % 3 == 0)
                    {
                        // Re-assert topmost often: fullscreen games sometimes push other windows down.
                        Native.SetWindowPos(_hwnd, Native.HWND_TOPMOST, ox, oy, ow, oh, Native.SWP_NOACTIVATE);
                    }
                }
                catch (Exception ex)
                {
                    Log.Error("overlay: " + ex);
                    Thread.Sleep(250);
                }
            }

            timeEndPeriod(1);
            if (_hwnd != IntPtr.Zero) Native.ShowWindow(_hwnd, Native.SW_HIDE);
        }

        // Records one sample per player each time a new kernel snapshot arrives. Samples are
        // timestamped with the local stopwatch so the renderer can interpolate between consecutive
        // snapshots at display refresh rate.
        private void ProcessSnapshot(Snapshot snap, double nowMs)
        {
            if (snap == null || snap.Time == _lastTrackSnapTime) return;
            _lastTrackSnapTime = snap.Time;
            for (int i = 0; i < snap.Players.Count; i++)
            {
                PlayerSnap p = snap.Players[i];
                if (p == null || p.Health <= 0 || !p.IsEnemy || p.IsAlly) continue;
                if (!p.Foot.IsFinite || !p.Head.IsFinite) continue;

                TrackEntry t;
                if (!_tracks.TryGetValue(p.ClientId, out t))
                {
                    t = new TrackEntry();
                    _tracks[p.ClientId] = t;
                }
                if (!t.HasSample)
                {
                    t.PrevFoot = p.Foot; t.CurrFoot = p.Foot;
                    t.PrevMs = nowMs; t.CurrMs = nowMs;
                    t.HasSample = true;
                }
                else
                {
                    float jump = (p.Foot - t.CurrFoot).Length();
                    if (jump > 220f)
                    {
                        // Respawn / teleport: collapse history so interpolation doesn't fly across the map.
                        t.PrevFoot = p.Foot; t.PrevMs = nowMs;
                    }
                    else
                    {
                        t.PrevFoot = t.CurrFoot; t.PrevMs = t.CurrMs;
                    }
                    t.CurrFoot = p.Foot; t.CurrMs = nowMs;
                }
                t.LastSeenMs = nowMs;
            }

            // Periodically drop tracks of players who left the match.
            if (nowMs - _lastPruneMs > 2000.0)
            {
                _lastPruneMs = nowMs;
                List<int> dead = null;
                foreach (KeyValuePair<int, TrackEntry> kv in _tracks)
                {
                    if (nowMs - kv.Value.LastSeenMs > 1500.0)
                    {
                        if (dead == null) dead = new List<int>();
                        dead.Add(kv.Key);
                    }
                }
                if (dead != null) for (int i = 0; i < dead.Count; i++) _tracks.Remove(dead[i]);
            }
        }

        // Builds a render-only copy of the snapshot with positions sampled at (now - RenderDelayMs):
        // linear interpolation between the two surrounding samples, or a short velocity lead when
        // the render time is slightly ahead of the newest sample.
        private Snapshot BuildRenderSnapshot(Snapshot src, double nowMs)
        {
            if (src == null) return new Snapshot();
            Snapshot r = new Snapshot();
            r.Time = src.Time; r.Attached = src.Attached; r.InGame = src.InGame;
            r.LocalValid = src.LocalValid; r.LocalTeam = src.LocalTeam; r.LocalId = src.LocalId;
            r.LocalAbs = src.LocalAbs; r.LocalAlive = src.LocalAlive;
            r.HasEye = src.HasEye; r.Eye = src.Eye;
            r.DrawPrimValid = src.DrawPrimValid; r.View = src.View; r.Proj = src.Proj; r.Vp = src.Vp;
            r.EntityCount = src.EntityCount; r.ShellLocalId = src.ShellLocalId;
            r.ActiveCount = src.ActiveCount; r.WithFootCount = src.WithFootCount;
            r.PoisonCount = src.PoisonCount; r.LocalBy = src.LocalBy;

            double renderT = nowMs - RenderDelayMs;
            for (int i = 0; i < src.Players.Count; i++)
            {
                PlayerSnap p = src.Players[i];
                if (p == null) continue;
                PlayerSnap q = new PlayerSnap();
                q.Name = p.Name; q.ClientId = p.ClientId; q.Team = p.Team;
                q.Health = p.Health; q.IsAlly = p.IsAlly; q.IsEnemy = p.IsEnemy;
                q.Head = p.Head; q.Foot = p.Foot; q.Abs = p.Abs;
                q.Velocity = p.Velocity; q.WalkPhase = p.WalkPhase;
                q.Distance = p.Distance; q.HasBones = p.HasBones; q.Bones = p.Bones;

                TrackEntry t;
                if (q.IsEnemy && !q.IsAlly && q.Health > 0 && q.Foot.IsFinite &&
                    _tracks.TryGetValue(q.ClientId, out t) && t.HasSample)
                {
                    Vec3 foot;
                    if (renderT <= t.PrevMs)
                    {
                        foot = t.PrevFoot;
                    }
                    else if (renderT >= t.CurrMs)
                    {
                        double ahead = (renderT - t.CurrMs) / 1000.0;
                        if (ahead < 0) ahead = 0;
                        if (ahead > 0.055) ahead = 0.055;
                        Vec3 vel = q.Velocity;
                        float sp = vel.Length();
                        if (!(sp > 0.01f) || float.IsNaN(sp) || float.IsInfinity(sp)) vel = new Vec3(0, 0, 0);
                        foot = t.CurrFoot + vel * (float)ahead;
                    }
                    else
                    {
                        double span = t.CurrMs - t.PrevMs;
                        float k = span > 0.001 ? (float)((renderT - t.PrevMs) / span) : 1f;
                        if (k < 0f) k = 0f;
                        if (k > 1f) k = 1f;
                        foot = t.PrevFoot + (t.CurrFoot - t.PrevFoot) * k;
                    }
                    Vec3 shift = foot - q.Foot;
                    q.Foot = foot;
                    q.Head = q.Head + shift;
                    q.Abs = q.Abs + shift;
                }
                r.Players.Add(q);
            }
            return r;
        }

        private static string BuildDiag(Engine engine)
        {
            string s = "shell " + engine.ShellGlobalDesc + " | drawprim " + engine.DrawPrimGlobalDesc;
            if (!string.IsNullOrEmpty(engine.FailureDetail)) s += " | " + engine.FailureDetail;
            return s;
        }

        private void PumpMessages()
        {
            Native.MSG msg;
            int guard = 0;
            while (guard++ < 64 && Native.PeekMessage(out msg, IntPtr.Zero, 0, 0, Native.PM_REMOVE))
            {
                Native.TranslateMessage(ref msg);
                Native.DispatchMessage(ref msg);
            }
        }

        private bool IsGameForeground(IntPtr game)
        {
            IntPtr fg = Native.GetForegroundWindow();
            if (fg == game) return true;
            if (fg == IntPtr.Zero) return false;
            uint pid;
            Native.GetWindowThreadProcessId(fg, out pid);
            int gamePid = 0;
            if (game != IntPtr.Zero)
            {
                uint gp;
                Native.GetWindowThreadProcessId(game, out gp);
                gamePid = (int)gp;
            }
            return gamePid != 0 && (int)pid == gamePid;
        }

        private void RefreshGameWindow(int pid)
        {
            if (pid != _lastPidLogged)
            {
                _lastPidLogged = pid;
                _gameHwnd = IntPtr.Zero;
                _gameDesc = "";
            }
            IntPtr best = IntPtr.Zero;
            long bestArea = 0;
            _candidateHwnd = IntPtr.Zero;
            _candidateArea = 0;
            _candidateDesc = "";
            Native.EnumWindows(_enumProc, new IntPtr(pid));
            best = _candidateHwnd;
            bestArea = _candidateArea;
            if (best != IntPtr.Zero && (best != _gameHwnd || _candidateDesc != _gameDesc))
            {
                _gameHwnd = best;
                _gameDesc = _candidateDesc;
                IntPtr st = Native.GetWindowLongPtr(best, -16);
                IntPtr ex = Native.GetWindowLongPtr(best, -20);
                Native.RECT wr;
                Native.GetWindowRect(best, out wr);
                Log.Info("Game window: hwnd=0x" + _gameHwnd.ToString("X") + " " + _gameDesc + " clientArea=" + bestArea
                    + " style=0x" + st.ToInt64().ToString("X") + " ex=0x" + ex.ToInt64().ToString("X")
                    + " rect=" + wr.Left + "," + wr.Top + "," + (wr.Right - wr.Left) + "x" + (wr.Bottom - wr.Top));
            }
            else if (best == IntPtr.Zero)
            {
                _gameHwnd = IntPtr.Zero;
            }
        }

        private IntPtr _candidateHwnd;
        private long _candidateArea;
        private string _candidateDesc = "";

        private bool EnumWindowProc(IntPtr hWnd, IntPtr lParam)
        {
            int pid = lParam.ToInt32();
            uint wpid;
            Native.GetWindowThreadProcessId(hWnd, out wpid);
            if ((int)wpid != pid) return true;
            if (!Native.IsWindowVisible(hWnd) || Native.IsIconic(hWnd)) return true;
            Native.RECT rc;
            if (!Native.GetClientRect(hWnd, out rc)) return true;
            int w = rc.Right - rc.Left, h = rc.Bottom - rc.Top;
            if (w < 320 || h < 240) return true;
            long area = (long)w * h;
            if (area > _candidateArea)
            {
                StringBuilder title = new StringBuilder(256);
                Native.GetWindowText(hWnd, title, title.Capacity);
                StringBuilder cls = new StringBuilder(128);
                Native.GetClassName(hWnd, cls, cls.Capacity);
                _candidateArea = area;
                _candidateHwnd = hWnd;
                _candidateDesc = "class=\"" + cls + "\" title=\"" + title + "\" size=" + w + "x" + h;
            }
            return true;
        }

        [DllImport("user32.dll")]
        private static extern int GetSystemMetrics(int nIndex);
    }
}
