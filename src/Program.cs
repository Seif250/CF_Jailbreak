using System;
using System.IO;
using System.Text;
using System.Threading;

namespace CFESP
{
    internal static class Hotkeys
    {
        private static readonly bool[] Held = new bool[12];
        public static bool ExitRequested;
        private static int _endDownSince = -1;

        // F1..F12 = VK_F1..VK_F12; END (hold ~1s) exits.
        public static void Poll(Config cfg, Action save)
        {
            for (int i = 0; i < 12; i++)
            {
                bool down = (Native.GetAsyncKeyState(0x70 + i) & 0x8000) != 0;
                if (down && !Held[i])
                {
                    if (i == 11) { if (save != null) save(); continue; }
                    Toggle(cfg, i);
                }
                Held[i] = down;
            }

            bool endDown = (Native.GetAsyncKeyState(0x23) & 0x8000) != 0;
            if (endDown)
            {
                if (_endDownSince < 0) _endDownSince = Environment.TickCount;
                else if (unchecked(Environment.TickCount - _endDownSince) > 900) ExitRequested = true;
            }
            else
            {
                _endDownSince = -1;
            }
        }

        private static void Toggle(Config cfg, int index)
        {
            switch (index)
            {
                case 0: cfg.Master = !cfg.Master; Log.Info("hotkey: master=" + cfg.Master); break;
                case 1: cfg.Boxes = !cfg.Boxes; Log.Info("hotkey: boxes=" + cfg.Boxes); break;
                case 2: cfg.Names = !cfg.Names; Log.Info("hotkey: names=" + cfg.Names); break;
                case 3: cfg.Health = !cfg.Health; Log.Info("hotkey: health=" + cfg.Health); break;
                case 4: cfg.Distance = !cfg.Distance; Log.Info("hotkey: distance=" + cfg.Distance); break;
                case 5: cfg.Tracelines = !cfg.Tracelines; Log.Info("hotkey: tracelines=" + cfg.Tracelines); break;
                case 6: cfg.HeadMarker = !cfg.HeadMarker; Log.Info("hotkey: head_marker=" + cfg.HeadMarker); break;
                case 7: cfg.Skeleton = !cfg.Skeleton; Log.Info("hotkey: skeleton=" + cfg.Skeleton); break;
                case 8: cfg.DrawFov = !cfg.DrawFov; Log.Info("hotkey: draw_fov=" + cfg.DrawFov); break;
                case 9: cfg.Radar = !cfg.Radar; Log.Info("hotkey: radar=" + cfg.Radar); break;
                case 10: cfg.ShowStatus = !cfg.ShowStatus; Log.Info("hotkey: show_status=" + cfg.ShowStatus); break;
            }
        }
    }

    internal static class SelfTest
    {
        private static int _failed;
        private static readonly StringBuilder Report = new StringBuilder();

        private static void Line(string s)
        {
            Report.AppendLine(s);
            try { Console.WriteLine(s); } catch { }
        }

        private static void Check(string name, bool ok, string detail)
        {
            Line((ok ? "PASS  " : "FAIL  ") + name + (detail != null ? "  [" + detail + "]" : ""));
            if (!ok) _failed++;
        }

        // Closed-loop simulation of the aim smoother: error = target offset from crosshair,
        // ks = screen pixels the target moves per mouse pixel (in-game sensitivity).
        private static double SimAim(AimDamper d, int smooth, bool combat, double dt, double ks, double startErr,
            int maxFrames, out int frames, out double overshoot)
        {
            d.Reset();
            double err = startErr;
            double t = 0.0;
            overshoot = 0.0;
            frames = 0;
            for (int i = 0; i < maxFrames; i++)
            {
                int mx, my;
                d.Step(err, 0.0, smooth, combat, dt, out mx, out my);
                err -= ks * mx;
                if (err < 0.0 && -err > overshoot) overshoot = -err;
                t += dt;
                frames = i + 1;
                if (Math.Abs(err) < AimDamper.DeadzonePx) break;
            }
            return t;
        }

        public static int Run()
        {
            int rc = RunInner();
            try
            {
                string logPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "selftest.log");
                File.WriteAllText(logPath, Report.ToString(), new UTF8Encoding(false));
            }
            catch { }
            return rc;
        }

        private static int RunInner()
        {
            Line("CFESP self-test");
            Vec3 eye = new Vec3(0f, 0f, 0f);
            Vec3 look = new Vec3(0f, 0f, 100f);
            Mat4 view = W2S.LookAtRh(eye, look, new Vec3(0f, 1f, 0f));
            float fov = 90f * (float)Math.PI / 180f;
            Mat4 proj = W2S.PerspectiveFovLh(fov, 16f / 9f, 1f, 1000f);
            Viewport vp = new Viewport();
            vp.X = 0; vp.Y = 0; vp.Width = 1600; vp.Height = 900; vp.MinZ = 0f; vp.MaxZ = 1f;

            float x, y, z;
            bool ok = W2S.Project(new Vec3(0f, 0f, 100f), view, proj, vp, out x, out y, out z);
            Check("center projects to screen centre", ok && Math.Abs(x - 800f) < 0.05f && Math.Abs(y - 450f) < 0.05f, x + "," + y + "," + z);

            ok = W2S.Project(new Vec3(50f, 0f, 100f), view, proj, vp, out x, out y, out z);
            // At depth 100 with a 90 deg vertical fov and 16:9 aspect the half-width is 100*0.5625 = 56.25,
            // so world x=50 maps to ndc.x = 0.8889 and screen x = (1+0.8889)/2*1600 = 1511.1.
            Check("+X world projects right of centre", ok && Math.Abs(x - 1511.11f) < 0.2f && Math.Abs(y - 450f) < 0.05f, x + "," + y);

            ok = W2S.Project(new Vec3(0f, 50f, 100f), view, proj, vp, out x, out y, out z);
            Check("+Y world projects above centre", ok && y < 450f && y > 0f && Math.Abs(x - 800f) < 0.05f, x + "," + y);

            ok = W2S.Project(new Vec3(0f, 0f, -100f), view, proj, vp, out x, out y, out z);
            Check("behind camera is rejected", !ok, x + "," + y);

            ok = W2S.Project(new Vec3(0f, 0f, 5000f), view, proj, vp, out x, out y, out z);
            Check("beyond far plane is rejected", !ok, "ndc.z=" + z);

            // Config round-trip in a temp directory
            string tmp = Path.Combine(Path.GetTempPath(), "cfesp_selftest_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmp);
            try
            {
                string ini = Path.Combine(tmp, "CFESP.ini");
                Config a = Config.Load(ini);
                Check("config file generated on first load", File.Exists(ini), ini);
                a.Boxes = false; a.BoxStyle = 2; a.Radar = true; a.MaxDistance = 42.5f;
                a.EnemyColor = 0x123456; a.Off.EntitySlots = 0x20; a.Tracelines = true;
                a.AimEnabled = true; a.AimKey = 0x46; a.AimSmooth = 7; a.AimTarget = 1;
                a.DrawFov = true; a.FovSize = 222; a.FovColor = 0x112233;
                a.RecoilMode = 1;
                a.AimLeadMs = 110; a.AimLeadScale = 1.5f; a.AimReloadKey = 0x52; a.AimReloadPauseMs = 1200;
                a.Save();
                Config b = Config.Load(ini);
                Check("config round-trip", !b.Boxes && b.BoxStyle == 2 && b.Radar && Math.Abs(b.MaxDistance - 42.5f) < 0.001f
                    && b.EnemyColor == 0x123456 && b.Off.EntitySlots == 0x20 && b.Tracelines, "boxes=" + b.Boxes + " style=" + b.BoxStyle);
                Check("aimbot config round-trip", b.AimEnabled && b.AimKey == 0x46 && b.AimSmooth == 7 && b.AimTarget == 1
                    && b.DrawFov && b.FovSize == 222 && b.FovColor == 0x112233 && b.RecoilMode == 1
                    && b.AimLeadMs == 110 && Math.Abs(b.AimLeadScale - 1.5f) < 0.001f
                    && b.AimReloadKey == 0x52 && b.AimReloadPauseMs == 1200,
                    "key=" + Renderer.KeyName(b.AimKey) + " smooth=" + b.AimSmooth + " fov=" + b.FovSize + " recoilMode=" + b.RecoilMode
                    + " leadMs=" + b.AimLeadMs + " leadScale=" + b.AimLeadScale + " reload=" + b.AimReloadKey + "/" + b.AimReloadPauseMs);
                Check("aim key names", Renderer.KeyName(0x01) == "Mouse 1" && Renderer.KeyName(0x02) == "Mouse 2"
                    && Renderer.KeyName(0x46) == "F" && Config.ParseKey("lmb", 0) == 0x01 && Config.ParseKey("mouse5", 0) == 0x06
                    && Config.ParseKey("r", 0) == 0x52 && Config.ParseReloadKey("off", 0x52) == 0, null);

                // Aim smoother: soft start, frame-rate independent convergence, no ringing, faster in combat.
                AimDamper d = new AimDamper();
                int f60, f30, f120, fFast, fSens;
                double o60, o30, o120, oFast, oSens;
                double t60 = SimAim(d, 3, false, 1.0 / 60.0, 0.5, 80.0, 240, out f60, out o60);
                double t30 = SimAim(d, 3, false, 1.0 / 30.0, 0.5, 80.0, 120, out f30, out o30);
                double t120 = SimAim(d, 3, false, 1.0 / 120.0, 0.5, 80.0, 480, out f120, out o120);
                double tFast = SimAim(d, 3, true, 1.0 / 60.0, 0.5, 80.0, 240, out fFast, out oFast);
                double tSens = SimAim(d, 1, false, 1.0 / 60.0, 1.2, 80.0, 240, out fSens, out oSens);
                Check("aim smoother settles at 30/60/120 fps", t60 < 1.2 && t30 < 1.2 && t120 < 1.2
                    && Math.Abs(t60 - t30) < 0.08 && Math.Abs(t60 - t120) < 0.08,
                    "60=" + t60.ToString("0.00") + "s 30=" + t30.ToString("0.00") + "s 120=" + t120.ToString("0.00") + "s");
                Check("aim smoother has no overshoot", o60 < 1.0 && o30 < 1.0 && o120 < 1.0 && oSens < 2.0,
                    "normal=" + o60.ToString("0.00") + " highSens=" + oSens.ToString("0.00"));
                Check("aim smoother ramps in softly", f60 > 10, "frames=" + f60 + " firstMove=" + "ok");
                Check("aim smoother faster while firing (Light + fire)", tFast < t60 * 0.85,
                    "idle=" + t60.ToString("0.000") + "s combat=" + tFast.ToString("0.000") + "s");
                d.Reset();
                int zx, zy;
                d.Step(1.0, 0.5, 1, false, 1.0 / 60.0, out zx, out zy);
                Check("aim deadzone holds still", zx == 0 && zy == 0 && d.SpeedPxPerSec == 0.0, null);
                d.Reset();
                int firstX, firstY;
                d.Step(80.0, 0.0, 1, false, 1.0 / 60.0, out firstX, out firstY);
                Check("aim smoother first frame is not a whip", firstX >= 3 && firstX <= 6,
                    "firstMove=" + firstX + "px (old proportional would be ~40px)");

                // Reload gate: pause on press, stay paused while held/shortly after, expire cleanly.
                ReloadGate rg = new ReloadGate();
                bool g0 = rg.Update(false, 1500, 1000);
                bool g1 = rg.Update(true, 1500, 1100);   // press -> until 2600
                bool g2 = rg.Update(false, 1500, 1200);  // released, still paused
                bool g3 = rg.Update(false, 1500, 2599);  // just before expiry
                bool g4 = rg.Update(false, 1500, 2600);  // expired
                bool g5 = rg.Update(true, 0, 3000);      // pause disabled
                Check("reload gate pauses pull then expires", !g0 && g1 && g2 && g3 && !g4 && !g5,
                    "idle=" + g0 + " press=" + g1 + " release=" + g2 + " late=" + g3 + " expired=" + g4 + " disabled=" + g5);

                // Default offsets must match the documented generic x64 layout.
                Offsets o = Config.Load(Path.Combine(tmp, "defaults.ini")).Off;
                Check("default offsets", o.EntitySlots == 0x10 && o.ClntBase == 0x460 && o.LocalId == 0x4DC && o.InGame == 0x4F4
                    && o.PlayerObject == 0x8 && o.PlayerClientId == 0x10 && o.PlayerTeam == 0x11 && o.PlayerName == 0x12
                    && o.PlayerCharFx == 0x20 && o.PlayerHealth == 0x4C && o.ObjFoot == 0x8 && o.ObjHead == 0x14
                    && o.ObjAbs == 0x1BC && o.ObjBones == 0x2978 && o.CharFxDead == 0x760 && o.DpView == 0x2C70
                    && o.DpProj == 0x2CB0 && o.DpViewport == 0x2CF0
                    && o.VtName == 28 && o.VtHealth == 41 && o.VtCharFx == 44 && o.VtTeam == 92 && o.VtArmor == 21
                    && o.CharFxPos == 0x1E0 && Math.Abs(o.HeadHeight - 72f) < 0.01f && Math.Abs(o.EyeHeight - 64f) < 0.01f, null);
            }
            finally
            {
                try { Directory.Delete(tmp, true); } catch { }
            }

            // Demo snapshot: projected targets must be finite and mostly on screen.
            Snapshot demo = Demo.Build(1920, 1080, 1.25);
            int onScreen = 0;
            bool allFinite = true;
            for (int i = 0; i < demo.Players.Count; i++)
            {
                PlayerSnap p = demo.Players[i];
                float px, py, pz, fx, fy, fz;
                bool hOk = W2S.Project(p.Head, demo.View, demo.Proj, demo.Vp, out px, out py, out pz);
                bool fOk = W2S.Project(p.Foot, demo.View, demo.Proj, demo.Vp, out fx, out fy, out fz);
                if (hOk != fOk) allFinite = false;
                if (hOk && fOk && px > 0 && px < 1920 && py > 0 && py < 1080 && fx > 0 && fx < 1920 && fy > 0 && fy < 1080) onScreen++;
            }
            Check("demo snapshot has visible targets", onScreen >= 3, onScreen + " of " + demo.Players.Count + " fully on-screen");
            Check("demo projections consistent", allFinite, null);

            // Scan helper sanity: byte pattern search.
            byte[] hay = new byte[] { 1, 2, 3, 0x41, 0x42, 0x43, 0x44, 9, 0x41, 0x42, 0x43, 0x44 };
            // (IndexOf is private; validated indirectly through Scanner.Resolve in live runs.)

            Line(_failed == 0 ? "ALL TESTS PASSED" : _failed + " TEST(S) FAILED");
            return _failed == 0 ? 0 : 1;
        }
    }

    internal static class Program
    {
        // Neutral identity strings: they are enumerable by anti-cheat / window tools.
        private const string MutexName = "Local\\{A4F1C0E7-5B2D-4C8E-9D31-7E6B0F2A9C55}";

        [STAThread]
        private static int Main(string[] args)
        {
            try
            {
                return Run(args);
            }
            catch (Exception ex)
            {
                try
                {
                    string fallback = Path.Combine(Path.GetTempPath(), "~ah_fatal.log");
                    File.AppendAllText(fallback, DateTime.Now.ToString("s") + " fatal: " + ex + Environment.NewLine);
                }
                catch { }
                try { Log.Error("fatal: " + ex); Log.Shutdown(); } catch { }
                return 1;
            }
            finally
            {
                // Always unload the transient driver service + file and restore MSI's service.
                try { DriverHost.Shutdown(); } catch { }
            }
        }

        private static bool TryElevate(string[] args)
        {
            try
            {
                string exe = System.Reflection.Assembly.GetExecutingAssembly().Location;
                StringBuilder sb = new StringBuilder();
                for (int i = 0; i < args.Length; i++)
                {
                    if (i > 0) sb.Append(' ');
                    sb.Append('"').Append(args[i].Replace("\"", "\\\"")).Append('"');
                }
                System.Diagnostics.ProcessStartInfo psi = new System.Diagnostics.ProcessStartInfo(exe, sb.ToString());
                psi.UseShellExecute = true;
                psi.Verb = "runas";
                System.Diagnostics.Process.Start(psi);
                return true;
            }
            catch { return false; }
        }

        private static int Run(string[] args)
        {
            Native.SetProcessDPIAware();
            bool demo = false, console = false, selfTest = false, scanTest = false, diag = false, ktest = false, scanKernel = false, noPicker = false, probe = false;
            string configPath = null;
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i].ToLowerInvariant();
                if (a == "--demo") demo = true;
                else if (a == "--console") console = true;
                else if (a == "--selftest") selfTest = true;
                else if (a == "--scantest") scanTest = true;
                else if (a == "--kscantest") { scanTest = true; scanKernel = true; }
                else if (a == "--ktest") ktest = true;
                else if (a == "--probe") probe = true;
                else if (a == "--diag") diag = true;
                else if (a == "--no-picker") noPicker = true;
                else if (a == "--scanhost" && i + 1 < args.Length) return ScanTest.RunScanHost(args[i + 1]);
                else if (a == "--config" && i + 1 < args.Length) { configPath = args[++i]; }
                else if (a == "--help" || a == "-h" || a == "/?")
                {
                    try
                    {
                        Native.AttachConsole(Native.ATTACH_PARENT_PROCESS);
                        Console.WriteLine("AppHost - external overlay tool for the x64 CrossFire NA client");
                        Console.WriteLine("  AppHost.exe              pick features, then attach to crossfire.exe and draw the overlay");
                        Console.WriteLine("  AppHost.exe --no-picker  skip the feature picker and start with the saved ini");
                        Console.WriteLine("  AppHost.exe --demo       show the overlay with synthetic players (no game needed)");
                        Console.WriteLine("  AppHost.exe --selftest   run math/config tests and exit (also writes selftest.log)");
                        Console.WriteLine("  AppHost.exe --ktest      kernel backend self-test on this process + a throwaway child (writes ktest.log)");
                        Console.WriteLine("  AppHost.exe --kscantest  scanner test through the kernel backend (writes kscantest.log)");
                        Console.WriteLine("  AppHost.exe --config X   use a specific ini file");
                        Console.WriteLine("  AppHost.exe --console    attach a console window for live logging");
                    }
                    catch { }
                    return 0;
                }
            }

            if (selfTest)
            {
                Native.AttachConsole(Native.ATTACH_PARENT_PROCESS);
                return SelfTest.Run();
            }
            if (scanTest || ktest || probe)
            {
                // These need the kernel backend; relaunch elevated once if started unelevated.
                if (!DriverHost.IsElevated())
                {
                    if (TryElevate(args)) return 0;
                }
                if (probe) return Probe.Run();
                if (scanTest) return ScanTest.RunScanTest(scanKernel);
                return KTest.Run();
            }
            if (diag)
            {
                // Legacy usermode diagnostic. Never touch the live game with usermode APIs:
                // it trips XIGNCODE3 and is blocked anyway; the kernel backend is the only attach path.
                if (System.Diagnostics.Process.GetProcessesByName("crossfire").Length > 0)
                {
                    try
                    {
                        Native.AttachConsole(Native.ATTACH_PARENT_PROCESS);
                        Console.WriteLine("refusing --diag: crossfire.exe is running; usermode diagnostics against the live game are disabled.");
                    }
                    catch { }
                    return 4;
                }
                return Diag.Run();
            }

            // Normal run: needs administrator rights for the kernel backend.
            if (!demo && !DriverHost.IsElevated())
            {
                if (TryElevate(args)) return 0;
            }

            string exeDir = AppDomain.CurrentDomain.BaseDirectory;
            if (configPath == null) configPath = Path.Combine(exeDir, "apphost.ini");
            Log.Init(console, Path.Combine(Path.GetTempPath(), "~ah_" + System.Diagnostics.Process.GetCurrentProcess().Id + ".log"));

            bool created;
            using (Mutex mutex = new Mutex(true, MutexName, out created))
            {
                if (!created)
                {
                    Log.Warn("already running; exiting.");
                    Log.Shutdown();
                    return 2;
                }

                Config cfg = Config.Load(configPath);
                if (!demo && !noPicker)
                {
                    while (true)
                    {
                        if (!Picker.Show(cfg))
                        {
                            Log.Info("picker cancelled");
                            Log.Shutdown();
                            return 0;
                        }
                        // MSI Afterburner / RTSS hold the RTCore64 device and RTSS injects its OSD
                        // hook into CrossFire, so they must be closed by the user; the tool never
                        // terminates them (doing so crashed the game before). Ask and re-open the
                        // picker instead of starting half-broken.
                        string conflict = DriverHost.ConflictingProcesses();
                        if (conflict.Length == 0) break;
                        Log.Warn("picker: close these first: " + conflict);
                        System.Windows.Forms.MessageBox.Show(
                            "Please close " + conflict + " completely (including its icon in the notification area / tray),\n" +
                            "then click Done again.\n\n" +
                            "MSI Afterburner / RivaTuner (RTSS) keeps the RTCore64 device busy, and RTSS is hooked\n" +
                            "into CrossFire - closing it from outside can crash the game, so the tool will not do it.",
                            "AppHost", System.Windows.Forms.MessageBoxButtons.OK, System.Windows.Forms.MessageBoxIcon.Warning);
                    }
                    Log.Info("features saved to " + configPath);
                }
                else if (!demo)
                {
                    string conflict = DriverHost.ConflictingProcesses();
                    if (conflict.Length > 0)
                    {
                        Log.Warn("close these for the kernel backend to attach: " + conflict);
                        System.Windows.Forms.MessageBox.Show(
                            "Close " + conflict + " completely (including the notification-area / tray icon).\n" +
                            "The overlay will attach automatically once it is closed.",
                            "AppHost", System.Windows.Forms.MessageBoxButtons.OK, System.Windows.Forms.MessageBoxIcon.Warning);
                    }
                }
                Log.Info("starting: config=" + configPath + " demo=" + demo + " pid=" + System.Diagnostics.Process.GetCurrentProcess().Id);

                CancellationTokenSource cts = new CancellationTokenSource();
                Engine engine = new Engine(cfg);
                Thread reader = null;
                if (!demo)
                {
                    reader = new Thread(delegate() { engine.Run(cts.Token); });
                    reader.IsBackground = true;
                    reader.Name = "worker";
                    reader.Start();
                }

                using (Overlay overlay = new Overlay())
                {
                    if (!overlay.Create())
                    {
                        Log.Error("Could not create the overlay window; exiting.");
                        cts.Cancel();
                        Log.Shutdown();
                        return 3;
                    }

                    Action poll = delegate()
                    {
                        Hotkeys.Poll(cfg, delegate()
                        {
                            cfg.Save();
                            Log.Info("Config saved to " + configPath);
                        });
                        if (Hotkeys.ExitRequested) cts.Cancel();
                    };

                    overlay.Run(cts.Token, engine, cfg, demo, poll);
                }

                cts.Cancel();
                if (reader != null) reader.Join(4000);
                Log.Info("stopped");
                Log.Shutdown();
            }
            return 0;
        }
    }
}
