using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace CFESP
{
    /// <summary>
    /// Read-only probe for the signed ThrottleStop 9.7 driver (service "ThrottleStop").
    /// Offline only: does not touch crossfire.exe or any game process.
    /// Tests: open device, read MSR IA32_LSTAR, read physical memory, map physical memory
    /// into this process, read it, unmap it. Writes dist\tsprobe.log.
    /// </summary>
    internal static class TsProbe
    {
        private const uint GENERIC_READ = 0x80000000;
        private const uint GENERIC_WRITE = 0x40000000;
        private const uint OPEN_EXISTING = 3;
        private const uint FILE_ATTRIBUTE_NORMAL = 0x80;

        private const uint IOCTL_READ_MSR = 0x80006448;
        private const uint IOCTL_READ_PHYS = 0x80006498;
        private const uint IOCTL_MAP_PHYS = 0x8000645C;
        private const uint IOCTL_UNMAP_PHYS = 0x80006460;

        private static StreamWriter _log;
        private static IntPtr _dev = new IntPtr(-1);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr CreateFileW(string n, uint access, uint share, IntPtr sa, uint cd, uint flags, IntPtr tmpl);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DeviceIoControl(IntPtr h, uint code, IntPtr inBuf, int inSize, IntPtr outBuf, int outSize, out int bytesReturned, IntPtr overlapped);

        [DllImport("kernel32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(IntPtr h);

        [StructLayout(LayoutKind.Sequential)]
        private struct UNICODE_STRING
        {
            public ushort Length;
            public ushort MaximumLength;
            public IntPtr Buffer;
        }

        [DllImport("ntdll.dll")]
        private static extern int NtOpenDirectoryObject(out IntPtr handle, uint access, ref UNICODE_STRING name);

        [DllImport("ntdll.dll")]
        private static extern int NtQueryDirectoryObject(IntPtr handle, IntPtr buf, uint len, [MarshalAs(UnmanagedType.U1)] bool single, [MarshalAs(UnmanagedType.U1)] bool restart, ref uint ctx, out uint retLen);

        [DllImport("ntdll.dll")]
        private static extern int NtClose(IntPtr h);

        private static void L(string s)
        {
            try { _log.WriteLine(DateTime.Now.ToString("HH:mm:ss.fff") + " " + s); _log.Flush(); } catch { }
        }

        private static int Main(string[] args)
        {
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            try { _log = new StreamWriter(Path.Combine(baseDir, "tsprobe.log"), false, new UTF8Encoding(false)); _log.AutoFlush = true; } catch { return 1; }
            try { Run(); }
            catch (Exception ex) { L("EXCEPTION: " + ex); }
            finally
            {
                if (_dev != new IntPtr(-1) && _dev != IntPtr.Zero) CloseHandle(_dev);
                try { _log.Dispose(); } catch { }
            }
            return 0;
        }

        private static bool IsElevated()
        {
            try
            {
                using (System.Security.Principal.WindowsIdentity id = System.Security.Principal.WindowsIdentity.GetCurrent())
                    return new System.Security.Principal.WindowsPrincipal(id).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
            }
            catch { return false; }
        }

        private static void Run()
        {
            L("tsprobe start elevated=" + IsElevated() + " pid=" + System.Diagnostics.Process.GetCurrentProcess().Id);
            _dev = OpenDevice();
            if (_dev == IntPtr.Zero || _dev == new IntPtr(-1))
            {
                L("cannot open ThrottleStop device");
                return;
            }
            L("device opened handle=0x" + _dev.ToInt64().ToString("X"));

            // 1) read IA32_LSTAR MSR: in 4 bytes (msr index), out 8 bytes
            ReadMsr(0xC0000082, "IA32_LSTAR");
            ReadMsr(0xC0000101, "IA32_GS_BASE");
            ReadMsr(0x174, "IA32_SYSENTER_CS");

            // 2) read 8 bytes of physical memory at a few low addresses
            ulong v;
            if (ReadPhys(0x1000, 8, out v)) L("ReadPhys(0x1000, 8) = 0x" + v.ToString("X16"));
            if (ReadPhys(0x100000, 8, out v)) L("ReadPhys(0x100000, 8) = 0x" + v.ToString("X16"));
            if (ReadPhys(0x100000, 4, out v)) L("ReadPhys(0x100000, 4) = 0x" + v.ToString("X8"));

            // 3) map 4 KiB of physical memory into this process and read it
            foreach (ulong pa in new ulong[] { 0x100000, 0x1000, 0x200000 })
            {
                MapAndRead(pa, 0x1000);
            }
            L("tsprobe done");
        }

        private static IntPtr OpenDevice()
        {
            string[] names = new string[] { "\\\\.\\ThrottleStop", "\\\\.\\ThrottleStopDrv", "\\\\.\\ThrottleStopDevice" };
            foreach (string n in names)
            {
                int err;
                IntPtr h = TryOpen(n, out err);
                L("CreateFile(" + n + ") handle=0x" + h.ToInt64().ToString("X") + " err=" + err);
                if (h != new IntPtr(-1) && h != IntPtr.Zero) return h;
            }
            // fallback: enumerate \?? for any ThrottleStop-like symlink
            try
            {
                IntPtr dir;
                UNICODE_STRING us = MakeUnicode("\\??");
                int st = NtOpenDirectoryObject(out dir, 0x0003 /* DIRECTORY_QUERY|TRAVERSE */, ref us);
                L("NtOpenDirectoryObject(\\??) status=0x" + st.ToString("X8"));
                if (st != 0) return IntPtr.Zero;
                IntPtr buf = Marshal.AllocHGlobal(0x8000);
                uint ctx = 0;
                for (int guard = 0; guard < 64; guard++)
                {
                    uint ret;
                    int qs = NtQueryDirectoryObject(dir, buf, 0x8000, false, false, ref ctx, out ret);
                    if (qs == 0x00000105 /* STATUS_NO_MORE_ENTRIES */ || qs != 0) break;
                    // entries: { UNICODE_STRING Name; UNICODE_STRING Type; } repeated, zero Length terminates
                    int off = 0;
                    while (true)
                    {
                        ushort len = (ushort)Marshal.ReadInt16(buf, off);
                        IntPtr nptr = Marshal.ReadIntPtr(buf, off + 8);
                        if (len == 0) break;
                        string nm = Marshal.PtrToStringUni(nptr, len / 2);
                        off += 16;
                        if (nm != null && nm.ToLowerInvariant().Contains("throttle"))
                        {
                            L("\\?? entry: " + nm);
                            int err;
                            IntPtr h = TryOpen("\\\\.\\" + nm, out err);
                            L("  CreateFile(\\\\.\\" + nm + ") handle=0x" + h.ToInt64().ToString("X") + " err=" + err);
                            if (h != new IntPtr(-1) && h != IntPtr.Zero) { Marshal.FreeHGlobal(buf); NtClose(dir); return h; }
                        }
                    }
                }
                Marshal.FreeHGlobal(buf);
                NtClose(dir);
            }
            catch (Exception ex) { L("enumerate \\?? failed: " + ex.Message); }
            return IntPtr.Zero;
        }

        private static UNICODE_STRING MakeUnicode(string s)
        {
            UNICODE_STRING u = new UNICODE_STRING();
            u.Buffer = Marshal.StringToHGlobalUni(s);
            u.Length = (ushort)(s.Length * 2);
            u.MaximumLength = (ushort)((s.Length + 1) * 2);
            return u;
        }

        private static IntPtr TryOpen(string name, out int err)
        {
            IntPtr h = CreateFileW(name, GENERIC_READ | GENERIC_WRITE, 0, IntPtr.Zero, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, IntPtr.Zero);
            err = Marshal.GetLastWin32Error();
            if (h == new IntPtr(-1) || h == IntPtr.Zero)
            {
                h = CreateFileW(name, GENERIC_READ, 0, IntPtr.Zero, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, IntPtr.Zero);
                err = Marshal.GetLastWin32Error();
            }
            return h;
        }

        private static void ReadMsr(uint msr, string tag)
        {
            IntPtr inb = Marshal.AllocHGlobal(8);
            IntPtr outb = Marshal.AllocHGlobal(8);
            try
            {
                for (int i = 0; i < 8; i++) Marshal.WriteByte(inb, i, 0);
                for (int i = 0; i < 8; i++) Marshal.WriteByte(outb, i, 0);
                Marshal.WriteInt32(inb, 0, unchecked((int)msr));
                int br;
                bool ok = DeviceIoControl(_dev, IOCTL_READ_MSR, inb, 4, outb, 8, out br, IntPtr.Zero);
                int err = Marshal.GetLastWin32Error();
                ulong val = unchecked((ulong)Marshal.ReadInt64(outb, 0));
                L("ReadMsr(" + tag + " 0x" + msr.ToString("X") + "): ok=" + ok + " err=" + err + " br=" + br + " value=0x" + val.ToString("X16"));
            }
            finally { Marshal.FreeHGlobal(inb); Marshal.FreeHGlobal(outb); }
        }

        private static bool ReadPhys(ulong pa, int size, out ulong value)
        {
            value = 0;
            IntPtr inb = Marshal.AllocHGlobal(8);
            IntPtr outb = Marshal.AllocHGlobal(8);
            try
            {
                Marshal.WriteInt64(inb, 0, unchecked((long)pa));
                for (int i = 0; i < 8; i++) Marshal.WriteByte(outb, i, 0);
                int br;
                bool ok = DeviceIoControl(_dev, IOCTL_READ_PHYS, inb, 8, outb, size, out br, IntPtr.Zero);
                int err = Marshal.GetLastWin32Error();
                if (size == 1) value = (ulong)Marshal.ReadByte(outb, 0);
                else if (size == 2) value = (ulong)Marshal.ReadInt16(outb, 0);
                else if (size == 4) value = unchecked((uint)Marshal.ReadInt32(outb, 0));
                else value = unchecked((ulong)Marshal.ReadInt64(outb, 0));
                if (!ok) L("ReadPhys(0x" + pa.ToString("X") + ", " + size + "): FAILED err=" + err + " br=" + br);
                return ok;
            }
            finally { Marshal.FreeHGlobal(inb); Marshal.FreeHGlobal(outb); }
        }

        private static void MapAndRead(ulong pa, int size)
        {
            IntPtr inb = Marshal.AllocHGlobal(16);
            IntPtr outb = Marshal.AllocHGlobal(8);
            try
            {
                for (int i = 0; i < 16; i++) Marshal.WriteByte(inb, i, 0);
                for (int i = 0; i < 8; i++) Marshal.WriteByte(outb, i, 0);
                Marshal.WriteInt64(inb, 0, unchecked((long)pa));
                Marshal.WriteInt32(inb, 8, size);
                int br;
                bool ok = DeviceIoControl(_dev, IOCTL_MAP_PHYS, inb, 12, outb, 8, out br, IntPtr.Zero);
                int err = Marshal.GetLastWin32Error();
                ulong va = unchecked((ulong)Marshal.ReadInt64(outb, 0));
                L("MapPhys(pa=0x" + pa.ToString("X") + ", size=0x" + size.ToString("X") + "): ok=" + ok + " err=" + err + " br=" + br + " va=0x" + va.ToString("X16"));
                if (!ok || va == 0 || va > 0x7FFFFFFFFFFFUL) return;

                // read the mapped page through our own address space
                byte[] data = new byte[16];
                Marshal.Copy(new IntPtr(unchecked((long)va)), data, 0, 16);
                StringBuilder sb = new StringBuilder();
                for (int i = 0; i < data.Length; i++) sb.Append(data[i].ToString("X2"));
                L("  mapped page first 16 bytes: " + sb);

                // unmap: in = 8-byte user VA, out length 0
                IntPtr uin = Marshal.AllocHGlobal(8);
                Marshal.WriteInt64(uin, 0, unchecked((long)va));
                int ubr;
                bool uok = DeviceIoControl(_dev, IOCTL_UNMAP_PHYS, uin, 8, IntPtr.Zero, 0, out ubr, IntPtr.Zero);
                int uerr = Marshal.GetLastWin32Error();
                L("  UnmapPhys(va=0x" + va.ToString("X") + "): ok=" + uok + " err=" + uerr + " br=" + ubr);
                Marshal.FreeHGlobal(uin);
            }
            finally { Marshal.FreeHGlobal(inb); Marshal.FreeHGlobal(outb); }
        }
    }
}
