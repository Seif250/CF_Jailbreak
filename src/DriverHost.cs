using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace CFESP
{
    /// <summary>
    /// Loads / unloads the read primitive driver with as little on-disk and in-memory footprint as
    /// possible:
    ///   * the signed driver image is embedded in the executable (resource "AppDrv"; a local
    ///     drv.sys next to the exe is the fallback) so only one file has to exist on disk;
    ///   * it is written to the normal driver directory under a neutral file name, registered
    ///     under a neutral service name, started, and on exit the service is stopped, deleted and
    ///     the file removed again;
    ///   * the 2024 RTCore64 service (MSI Afterburner) that shares the device name is stopped
    ///     while the tool runs and restored afterwards.
    /// All operations are idempotent so a previous crashed run is cleaned up automatically.
    /// </summary>
    internal static class DriverHost
    {
        private const string ServiceName = "winapphlp";
        private const string DisplayName = "WinApp Helper";
        private const string DriverFileName = "winapphlp.sys";
        private const string LegacyService = "RTCore64";
        private const string DevicePath = "\\\\.\\RTCore64";

        private const uint GENERIC_READ = 0x80000000;
        private const uint GENERIC_WRITE = 0x40000000;
        private const uint OPEN_EXISTING = 3;

        private const uint SC_MANAGER_CONNECT = 0x0001;
        private const uint SC_MANAGER_ALL_ACCESS = 0xF003F;
        private const uint SERVICE_QUERY_STATUS = 0x0004;
        private const uint SERVICE_START = 0x0010;
        private const uint SERVICE_STOP = 0x0020;
        private const uint SERVICE_ALL_ACCESS = 0xF01FF;
        private const uint SERVICE_KERNEL_DRIVER = 0x00000001;
        private const uint SERVICE_DEMAND_START = 0x00000003;
        private const uint SERVICE_ERROR_NORMAL = 0x00000001;
        private const uint SERVICE_CONTROL_STOP = 0x00000001;
        private const uint SERVICE_STOPPED = 1;
        private const int ERROR_SERVICE_DOES_NOT_EXIST = 1060;
        private const int ERROR_SERVICE_ALREADY_RUNNING = 1056;

        [StructLayout(LayoutKind.Sequential)]
        private struct SERVICE_STATUS
        {
            public uint ServiceType;
            public uint CurrentState;
            public uint ControlsAccepted;
            public uint Win32ExitCode;
            public uint ServiceSpecificExitCode;
            public uint CheckPoint;
            public uint WaitHint;
        }

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr CreateFileW(string name, uint access, uint share, IntPtr sa, uint creation, uint flags, IntPtr template);

        [DllImport("kernel32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(IntPtr h);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr OpenSCManagerW(string machine, string db, uint access);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr CreateServiceW(IntPtr scm, string name, string display, uint access, uint type, uint start,
            uint errorControl, string binPath, string loadOrder, IntPtr tag, string dependencies, string user, string password);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr OpenServiceW(IntPtr scm, string name, uint access);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool StartServiceW(IntPtr svc, int argc, IntPtr argv);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool ControlService(IntPtr svc, uint control, ref SERVICE_STATUS status);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DeleteService(IntPtr svc);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool QueryServiceStatus(IntPtr svc, out SERVICE_STATUS status);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseServiceHandle(IntPtr h);

        private static readonly object Sync = new object();
        private static bool _loadedByUs;
        private static bool _legacyStopped;
        private static bool _stagedByUs;

        public static string LastError = "";

        public static bool IsElevated()
        {
            try
            {
                using (System.Security.Principal.WindowsIdentity id = System.Security.Principal.WindowsIdentity.GetCurrent())
                    return new System.Security.Principal.WindowsPrincipal(id).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
            }
            catch { return false; }
        }

        private static bool DeviceOpenable()
        {
            IntPtr h = CreateFileW(DevicePath, GENERIC_READ | GENERIC_WRITE, 0, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
            if (h == IntPtr.Zero || h == new IntPtr(-1)) return false;
            CloseHandle(h);
            return true;
        }

        private static bool IsServiceRunning(string name)
        {
            IntPtr scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
            if (scm == IntPtr.Zero) return false;
            try
            {
                IntPtr svc = OpenServiceW(scm, name, SERVICE_QUERY_STATUS);
                if (svc == IntPtr.Zero) return false;
                try
                {
                    SERVICE_STATUS st;
                    if (!QueryServiceStatus(svc, out st)) return false;
                    return st.CurrentState == 4; // SERVICE_RUNNING
                }
                finally { CloseServiceHandle(svc); }
            }
            finally { CloseServiceHandle(scm); }
        }

        /// <summary>Make the old read primitive reachable through the device. Never throws.</summary>
        public static bool EnsureLoaded()
        {
            lock (Sync)
            {
                if (_loadedByUs) return true;
                LastError = "";
                if (!IsElevated()) { LastError = "administrator rights required"; return false; }

                // The 2024 RTCore64 (MSI Afterburner) claims the same device name and is hardened,
                // so it has to be stopped before the old image can be loaded. It is restarted on
                // shutdown. Other (old) drivers already owning the device are simply used as-is.
                // NEVER kill MSI Afterburner / RTSS: RTSS injects its OSD hook into CrossFire, so
                // terminating it while the game is running crashes the game (observed 2026-12-28:
                // C0000005 in crossfire.exe right when DriverHost killed the processes). If they are
                // running, wait until the user closes them; the reader loop retries automatically.
                if (IsServiceRunning(LegacyService))
                {
                    string conflict = ConflictingProcesses();
                    if (conflict.Length > 0)
                    {
                        LastError = "close " + conflict + " first (it is using RTCore64; the tool will not kill it)";
                        return false;
                    }
                    string stopError;
                    if (!StopLegacyService(out stopError)) { LastError = stopError; return false; }
                    if (IsServiceRunning(LegacyService)) { LastError = "could not stop service " + LegacyService; return false; }
                }
                if (DeviceOpenable())
                {
                    // Our own staged service may still be running from an earlier instance that
                    // crashed or exited before cleanup. Adopt it so this instance stops, deletes
                    // the service and removes the file on exit (no driver left behind for the
                    // anti-cheat to find after the tool closes).
                    if (IsServiceRunning(ServiceName)) { _loadedByUs = true; _stagedByUs = true; }
                    return true;
                }

                byte[] image = LoadDriverImage();
                if (image == null) { LastError = "driver image missing (embedded resource AppDrv / drv.sys)"; return false; }

                try
                {
                    CleanupOurService();
                    string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "drivers", DriverFileName);
                    byte[] existing = null;
                    try { if (File.Exists(path)) existing = File.ReadAllBytes(path); } catch { }
                    if (existing == null || !BytesEqual(existing, image))
                    {
                        // First run (or different image): stage the file. Loading a driver that this
                        // very process just wrote can be refused by AV with error 225, so prefer the
                        // already staged copy (prepare.cmd stages it once).
                        try { File.WriteAllBytes(path, image); } catch (Exception ex) { LastError = "cannot stage driver file: " + ex.Message; return false; }
                        _stagedByUs = true;
                    }

                    IntPtr scm = OpenSCManagerW(null, null, SC_MANAGER_ALL_ACCESS);
                    if (scm == IntPtr.Zero) { LastError = "OpenSCManager error " + Marshal.GetLastWin32Error(); return false; }
                    try
                    {
                        IntPtr svc = CreateServiceW(scm, ServiceName, DisplayName, SERVICE_ALL_ACCESS, SERVICE_KERNEL_DRIVER,
                            SERVICE_DEMAND_START, SERVICE_ERROR_NORMAL, "\\??\\" + path, null, IntPtr.Zero, null, null, null);
                        if (svc == IntPtr.Zero) { LastError = "CreateService error " + Marshal.GetLastWin32Error(); return false; }
                        bool started = false;
                        try
                        {
                            if (!StartServiceW(svc, 0, IntPtr.Zero))
                            {
                                int err = Marshal.GetLastWin32Error();
                                if (err != ERROR_SERVICE_ALREADY_RUNNING) { LastError = "StartService error " + err; return false; }
                            }
                            started = true;
                        }
                        finally { CloseServiceHandle(svc); }
                        if (!started) return false;

                        for (int i = 0; i < 60; i++)
                        {
                            if (DeviceOpenable()) { _loadedByUs = true; return true; }
                            Thread.Sleep(50);
                        }
                        LastError = "device did not appear after StartService";
                        return false;
                    }
                    finally { CloseServiceHandle(scm); }
                }
                catch (Exception ex)
                {
                    LastError = "driver load exception: " + ex.Message;
                    return false;
                }
                finally
                {
                    if (!_loadedByUs)
                    {
                        CleanupOurService();
                        if (_stagedByUs) DeleteStagedFile();
                        RestoreLegacyService();
                    }
                }
            }
        }

        private static bool BytesEqual(byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
            return true;
        }

        /// <summary>Unload the transient driver and restore the MSI service (tool keeps running).</summary>
        public static void Unload()
        {
            lock (Sync)
            {
                if (_loadedByUs)
                {
                    CleanupOurService();
                    DeleteStagedFile();
                    _loadedByUs = false;
                    _stagedByUs = false;
                }
                RestoreLegacyService();
            }
        }

        /// <summary>Stop and remove everything this tool loaded, then restore the MSI service.</summary>
        public static void Shutdown()
        {
            Unload();
        }

        private static byte[] LoadDriverImage()
        {
            try
            {
                using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream("AppDrv"))
                {
                    if (s != null)
                    {
                        byte[] b = new byte[s.Length];
                        int off = 0;
                        while (off < b.Length)
                        {
                            int n = s.Read(b, off, b.Length - off);
                            if (n <= 0) break;
                            off += n;
                        }
                        if (off == b.Length && b.Length > 0) return b;
                    }
                }
            }
            catch { }
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            string[] candidates = { Path.Combine(baseDir, "drv.sys"), Path.Combine(baseDir, "driver", "drv.sys") };
            for (int i = 0; i < candidates.Length; i++)
            {
                try { if (File.Exists(candidates[i])) return File.ReadAllBytes(candidates[i]); } catch { }
            }
            return null;
        }

        /// <summary>Names of running processes that hold the RTCore64 device (empty when none).</summary>
        public static string ConflictingProcesses()
        {
            string[] procs = { "MSIAfterburner", "RTSS", "RTSSHooksLoader64", "RTSSHooksLoader" };
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < procs.Length; i++)
            {
                try
                {
                    Process[] ps = Process.GetProcessesByName(procs[i]);
                    for (int j = 0; j < ps.Length; j++)
                    {
                        try { ps[j].Dispose(); } catch { }
                    }
                    if (ps.Length > 0)
                    {
                        if (sb.Length > 0) sb.Append(", ");
                        sb.Append(procs[i]);
                    }
                }
                catch { }
            }
            return sb.ToString();
        }

        private static bool StopLegacyService(out string error)
        {
            // Only a graceful service stop; never terminate Afterburner / RTSS processes.
            error = "";
            if (StopService(LegacyService, 2000))
            {
                _legacyStopped = true;
                return true;
            }
            error = "could not stop service " + LegacyService + " (close MSI Afterburner / RTSS and retry)";
            return false;
        }

        private static void RestoreLegacyService()
        {
            if (!_legacyStopped) return;
            _legacyStopped = false;
            try
            {
                IntPtr scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
                if (scm == IntPtr.Zero) return;
                try
                {
                    IntPtr svc = OpenServiceW(scm, LegacyService, SERVICE_START);
                    if (svc == IntPtr.Zero) return;
                    try { StartServiceW(svc, 0, IntPtr.Zero); } catch { }
                    finally { CloseServiceHandle(svc); }
                }
                finally { CloseServiceHandle(scm); }
            }
            catch { }
        }

        private static bool StopService(string name, int waitMs)
        {
            IntPtr scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
            if (scm == IntPtr.Zero) return false;
            try
            {
                IntPtr svc = OpenServiceW(scm, name, SERVICE_STOP | SERVICE_QUERY_STATUS);
                if (svc == IntPtr.Zero) return false;
                try
                {
                    SERVICE_STATUS st;
                    if (!QueryServiceStatus(svc, out st)) return false;
                    if (st.CurrentState == SERVICE_STOPPED) return true;
                    ControlService(svc, SERVICE_CONTROL_STOP, ref st);
                    int loops = Math.Max(1, waitMs / 100);
                    for (int i = 0; i < loops; i++)
                    {
                        Thread.Sleep(100);
                        if (QueryServiceStatus(svc, out st) && st.CurrentState == SERVICE_STOPPED) return true;
                    }
                    return false;
                }
                finally { CloseServiceHandle(svc); }
            }
            finally { CloseServiceHandle(scm); }
        }

        private static void CleanupOurService()
        {
            try
            {
                IntPtr scm = OpenSCManagerW(null, null, SC_MANAGER_ALL_ACCESS);
                if (scm == IntPtr.Zero) return;
                try
                {
                    IntPtr svc = OpenServiceW(scm, ServiceName, SERVICE_STOP | SERVICE_QUERY_STATUS | 0x10000 /* DELETE */);
                    if (svc == IntPtr.Zero) return;
                    try
                    {
                        SERVICE_STATUS st;
                        if (QueryServiceStatus(svc, out st) && st.CurrentState != SERVICE_STOPPED)
                        {
                            ControlService(svc, SERVICE_CONTROL_STOP, ref st);
                            for (int i = 0; i < 40; i++)
                            {
                                Thread.Sleep(100);
                                if (QueryServiceStatus(svc, out st) && st.CurrentState == SERVICE_STOPPED) break;
                            }
                        }
                        DeleteService(svc);
                    }
                    finally { CloseServiceHandle(svc); }
                }
                finally { CloseServiceHandle(scm); }
            }
            catch { }
        }

        private static void DeleteStagedFile()
        {
            _stagedByUs = false;
            string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "drivers", DriverFileName);
            // The kernel can keep the image section alive for a few ms after the service stops.
            for (int i = 0; i < 15; i++)
            {
                try
                {
                    if (!File.Exists(path)) return;
                    File.Delete(path);
                    if (!File.Exists(path)) return;
                }
                catch { }
                Thread.Sleep(100);
            }
        }
    }
}
