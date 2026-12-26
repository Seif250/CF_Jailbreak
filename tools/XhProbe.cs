using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace CFESP
{
    /// <summary>
    /// Read-only probe for XIGNCODE3's xhunter1 driver command interface.
    /// The anti-cheat's own kernel driver can mint a full-access process handle
    /// (cmd 785) and/or copy memory from a target process (cmd 787). We only use
    /// it to READ crossfire.exe memory. Nothing in the target is written.
    /// </summary>
    internal static class XhProbe
    {
        private const uint GENERIC_READ = 0x80000000;
        private const uint GENERIC_WRITE = 0x40000000;
        private const uint FILE_SHARE_READ = 0x1;
        private const uint FILE_SHARE_WRITE = 0x2;
        private const uint OPEN_EXISTING = 3;
        private const uint FILE_ATTRIBUTE_NORMAL = 0x80;

        private const int REQ_LEN = 0x270;
        private const int RSP_LEN = 0x2FA;
        private const uint REQ_MAGIC = 0x345821AB;
        private const uint RSP_MAGIC = 0x12121212;

        private const uint CMD_PING = 774;
        private const uint CMD_REGISTER = 777;
        private const uint CMD_SET_FLAGS = 775;
        private const uint CMD_LOOKUP_FLAGS = 797;
        private const uint CMD_OPEN_PROCESS = 785;
        private const uint CMD_READ_MEMORY = 787;

        private const uint PROCESS_ALL_ACCESS = 0x1FFFFF;

        private static readonly IntPtr INVALID_HANDLE_VALUE = new IntPtr(-1);
        private static readonly string[] DeviceNames = { @"\\.\xhunter1", @"\\.\xhunter", @"\\.\xhunter2", @"\\.\xmag", @"\\.\xcorona", @"\\.\xigncode", @"\\.\xnina", @"\\.\x3" };

        private static StreamWriter _log;
        private static IntPtr _dev = IntPtr.Zero;
        private static string _devName = "";
        private static IntPtr _reqBuf = IntPtr.Zero;
        private static IntPtr _rspBuf = IntPtr.Zero;
        private static IntPtr _readBuf = IntPtr.Zero;
        private static IntPtr _kprocHandle = IntPtr.Zero;

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr CreateFileW(string lpFileName, uint dwDesiredAccess, uint dwShareMode, IntPtr lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool WriteFile(IntPtr hFile, IntPtr lpBuffer, uint nNumberOfBytesToWrite, out uint lpNumberOfBytesWritten, IntPtr lpOverlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool ReadProcessMemory(IntPtr hProcess, ulong lpBaseAddress, IntPtr lpBuffer, IntPtr dwSize, out IntPtr lpNumberOfBytesRead);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, int dwProcessId);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(IntPtr hObject);

        [DllImport("ntdll.dll")]
        private static extern int NtQueryInformationProcess(IntPtr ProcessHandle, int ProcessInformationClass, ref PROCESS_BASIC_INFORMATION ProcessInformation, int ProcessInformationLength, out int ReturnLength);

        [StructLayout(LayoutKind.Sequential)]
        private struct PROCESS_BASIC_INFORMATION
        {
            public IntPtr ExitStatus;
            public IntPtr PebBaseAddress;
            public IntPtr AffinityMask;
            public IntPtr BasePriority;
            public IntPtr UniqueProcessId;
            public IntPtr InheritedFromUniqueProcessId;
        }

        private enum ReadMode { None, Rpm, Driver787 }

        private static void L(string s)
        {
            try { _log.WriteLine(DateTime.Now.ToString("HH:mm:ss.fff") + " " + s); _log.Flush(); } catch { }
            try { Console.WriteLine(s); } catch { }
        }

        private static int Main(string[] args)
        {
            return Run(args);
        }

        public static int Run(string[] args)
        {
            string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "xhprobe.log");
            try
            {
                _log = new StreamWriter(path, false, new UTF8Encoding(false));
                _log.AutoFlush = true;
            }
            catch { return 1; }
            int rc = 0;
            try { rc = RunInner(); }
            catch (Exception ex) { L("EXCEPTION: " + ex); rc = 1; }
            finally
            {
                if (_kprocHandle != IntPtr.Zero) { try { CloseHandle(_kprocHandle); } catch { } }
                if (_dev != IntPtr.Zero) { try { CloseHandle(_dev); } catch { } }
                if (_reqBuf != IntPtr.Zero) Marshal.FreeHGlobal(_reqBuf);
                if (_rspBuf != IntPtr.Zero) Marshal.FreeHGlobal(_rspBuf);
                if (_readBuf != IntPtr.Zero) Marshal.FreeHGlobal(_readBuf);
                try { _log.Dispose(); } catch { }
            }
            return rc;
        }

        private static int RunInner()
        {
            bool elevated = IsElevated();
            L("xhprobe start elevated=" + elevated + " pid=self=" + Process.GetCurrentProcess().Id);

            int pid = 0;
            Process[] procs = Process.GetProcessesByName("crossfire");
            if (procs.Length > 0) pid = procs[0].Id;
            L("crossfire.exe pid=" + pid + " (instances=" + procs.Length + ")");

            _reqBuf = Marshal.AllocHGlobal(REQ_LEN);
            _rspBuf = Marshal.AllocHGlobal(0x400);
            _readBuf = Marshal.AllocHGlobal(0x4000);

            if (!OpenDevice()) return 2;

            // 1) ping
            XhResult ping = Send(CMD_PING, 0, null);
            L("cmd " + CMD_PING + " ping: writeOk=" + ping.WriteOk + " err=" + ping.LastError + " status=0x" + ((uint)ping.Status).ToString("X8") + " rspMagic=0x" + ping.RspMagic.ToString("X8") + " extra=0x" + ping.Extra.ToString("X8"));

            if (pid == 0) { L("game not running: device probe only"); return 0; }

            // 2) try open-process without auth (older xhunter1 has no gate)
            bool haveTarget = false;
            XhResult r = Send(CMD_OPEN_PROCESS, 0, delegate(IntPtr a)
            {
                WriteU32(a, 0, (uint)pid);
                WriteU32(a, 4, PROCESS_ALL_ACCESS);
            });
            L("cmd " + CMD_OPEN_PROCESS + " (no auth): status=0x" + ((uint)r.Status).ToString("X8") + " rspMagic=0x" + r.RspMagic.ToString("X8") + " handle=0x" + r.Extra64.ToString("X"));
            if (r.Status >= 0 && r.Extra64 != 0) { _kprocHandle = new IntPtr(unchecked((long)r.Extra64)); haveTarget = true; }

            if (!haveTarget)
            {
                // 3) auth-gate escalation chain for newer xhunter1 (2023+)
                uint self = (uint)Process.GetCurrentProcess().Id;
                XhResult reg = Send(CMD_REGISTER, 0, null);
                L("cmd " + CMD_REGISTER + " register self: status=0x" + ((uint)reg.Status).ToString("X8"));
                XhResult fl = Send(CMD_SET_FLAGS, 0, delegate(IntPtr a)
                {
                    WriteU32(a, 0, self);
                    WriteU32(a, 4, 8);
                });
                L("cmd " + CMD_SET_FLAGS + " set bit3: status=0x" + ((uint)fl.Status).ToString("X8"));
                XhResult q = Send(CMD_LOOKUP_FLAGS, 0, delegate(IntPtr a) { WriteU32(a, 0, self); });
                L("cmd " + CMD_LOOKUP_FLAGS + " lookup self: status=0x" + ((uint)q.Status).ToString("X8") + " flags=0x" + q.Extra.ToString("X8"));

                r = Send(CMD_OPEN_PROCESS, 0, delegate(IntPtr a)
                {
                    WriteU32(a, 0, (uint)pid);
                    WriteU32(a, 4, PROCESS_ALL_ACCESS);
                });
                L("cmd " + CMD_OPEN_PROCESS + " (after auth): status=0x" + ((uint)r.Status).ToString("X8") + " handle=0x" + r.Extra64.ToString("X"));
                if (r.Status >= 0 && r.Extra64 != 0) { _kprocHandle = new IntPtr(unchecked((long)r.Extra64)); haveTarget = true; }
            }

            if (!haveTarget)
            {
                L("could not obtain a target process handle (785 failed)");
                return 3;
            }

            L("target handle = 0x" + _kprocHandle.ToInt64().ToString("X"));
            ReadMode mode = ReadMode.None;

            // 4) try RPM with the kernel-minted handle
            PROCESS_BASIC_INFORMATION pbi = new PROCESS_BASIC_INFORMATION();
            int retLen;
            int nst = NtQueryInformationProcess(_kprocHandle, 0, ref pbi, Marshal.SizeOf(typeof(PROCESS_BASIC_INFORMATION)), out retLen);
            ulong peb = (ulong)pbi.PebBaseAddress.ToInt64();
            L("NtQueryInformationProcess(handle,0): status=0x" + nst.ToString("X8") + " peb=0x" + peb.ToString("X"));

            byte[] tmp = new byte[64];
            IntPtr read;
            bool rpmOk = ReadProcessMemory(_kprocHandle, peb, _readBuf, new IntPtr(tmp.Length), out read);
            int rpmErr = Marshal.GetLastWin32Error();
            L("RPM(kernel handle, peb, 64): ok=" + rpmOk + " bytes=" + read.ToInt64() + " err=" + rpmErr + (rpmOk ? " data=" + Hex(_readBuf, 16) : ""));
            if (rpmOk && read.ToInt64() == tmp.Length) mode = ReadMode.Rpm;

            // 5) fall back to driver-side read (787)
            if (mode == ReadMode.None)
            {
                XhResult rr = ReadVia787(_kprocHandle, peb, _readBuf, 64);
                L("cmd " + CMD_READ_MEMORY + " (peb, 64): status=0x" + ((uint)rr.Status).ToString("X8") + " bytes=" + rr.Extra + " data=" + Hex(_readBuf, 16));
                if (rr.Status >= 0 && rr.Extra > 0) mode = ReadMode.Driver787;
            }
            L("read mode selected: " + mode);
            if (mode == ReadMode.None) return 4;

            // 6) walk PEB loader list to prove full read path works
            ulong ldr = 0, head = 0;
            if (!ReadU64(peb + 0x18, mode, out ldr)) { L("read PEB+0x18 failed"); return 5; }
            if (!ReadU64(ldr + 0x20, mode, out head)) { L("read Ldr+0x20 failed"); return 5; }
            L("ldr=0x" + ldr.ToString("X") + " InMemoryOrder head=0x" + head.ToString("X"));
            if (ldr == 0 || head == 0) return 5;

            ulong cur = head;
            int count = 0;
            for (int i = 0; i < 512; i++)
            {
                ulong entry = cur - 0x10;
                byte[] hdr = new byte[0x70];
                if (!ReadBytes(entry, mode, hdr, hdr.Length)) { L("module entry " + i + " read failed"); break; }
                ulong dllBase = BitConverter.ToUInt64(hdr, 0x30);
                uint sizeOfImage = BitConverter.ToUInt32(hdr, 0x40);
                ushort baseLen = BitConverter.ToUInt16(hdr, 0x58);
                ulong baseBuf = BitConverter.ToUInt64(hdr, 0x60);
                ushort fullLen = BitConverter.ToUInt16(hdr, 0x48);
                ulong fullBuf = BitConverter.ToUInt64(hdr, 0x50);
                string baseName = ReadUni(baseBuf, baseLen, mode);
                string fullName = ReadUni(fullBuf, fullLen, mode);
                count++;
                if (dllBase != 0 && (IsInteresting(baseName) || i < 4))
                    L("  mod[" + i + "] " + baseName + " base=0x" + dllBase.ToString("X") + " size=0x" + sizeOfImage.ToString("X") + " path=" + fullName);
                if (string.Equals(baseName, "crossfire.exe", StringComparison.OrdinalIgnoreCase) && dllBase != 0)
                {
                    byte[] h = new byte[16];
                    if (ReadBytes(dllBase, mode, h, 16)) L("  crossfire.exe header: " + HexBytes(h));
                }
                if (string.Equals(baseName, "CShell_x64.dll", StringComparison.OrdinalIgnoreCase) && dllBase != 0)
                {
                    byte[] h = new byte[16];
                    if (ReadBytes(dllBase, mode, h, 16)) L("  CShell_x64.dll header: " + HexBytes(h));
                }
                ulong next;
                if (!ReadU64(cur, mode, out next) || next == 0 || next == head || next == cur) break;
                cur = next;
            }
            L("module walk count=" + count);
            L("xhprobe done, success with read mode " + mode);
            return 0;
        }

        private static bool OpenDevice()
        {
            string[] order = DeviceNames;
            foreach (string name in order)
            {
                // First try read|write with full sharing, then write-only, then no sharing.
                uint[] access = { GENERIC_READ | GENERIC_WRITE, GENERIC_WRITE, GENERIC_READ | GENERIC_WRITE };
                uint[] share = { FILE_SHARE_READ | FILE_SHARE_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE, 0 };
                for (int k = 0; k < access.Length; k++)
                {
                    IntPtr h = CreateFileW(name, access[k], share[k], IntPtr.Zero, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, IntPtr.Zero);
                    int err = Marshal.GetLastWin32Error();
                    if (h != INVALID_HANDLE_VALUE && h != IntPtr.Zero)
                    {
                        _dev = h; _devName = name;
                        L("opened device " + name + " access=0x" + access[k].ToString("X") + " share=0x" + share[k].ToString("X") + " handle=0x" + h.ToInt64().ToString("X"));
                        return true;
                    }
                    L("CreateFile(" + name + ") access=0x" + access[k].ToString("X") + " share=0x" + share[k].ToString("X") + " failed err=" + err + " (" + new System.ComponentModel.Win32Exception(err).Message + ")");
                }
            }
            L("no xhunter device could be opened");
            return false;
        }

        private struct XhResult
        {
            public bool WriteOk;
            public int LastError;
            public uint Written;
            public uint RspMagic;
            public int Status;
            public uint Extra;
            public ulong Extra64;
        }

        private static XhResult Send(uint cmd, uint nonce, Action<IntPtr> fillArgs)
        {
            XhResult res = new XhResult();
            // zero both buffers
            for (int i = 0; i < REQ_LEN; i += 8) Marshal.WriteInt64(_reqBuf, i, 0);
            for (int i = 0; i < 0x400; i += 8) Marshal.WriteInt64(_rspBuf, i, 0);
            Marshal.WriteInt32(_reqBuf, 0, REQ_LEN);
            Marshal.WriteInt32(_reqBuf, 4, unchecked((int)REQ_MAGIC));
            Marshal.WriteInt32(_reqBuf, 8, unchecked((int)(nonce != 0 ? nonce : (0xC0FFEE00u | cmd))));
            Marshal.WriteInt32(_reqBuf, 0x0C, unchecked((int)cmd));
            Marshal.WriteInt64(_reqBuf, 0x10, _rspBuf.ToInt64());
            if (fillArgs != null) fillArgs(_reqBuf + 0x18);
            uint written;
            bool ok = WriteFile(_dev, _reqBuf, REQ_LEN, out written, IntPtr.Zero);
            res.LastError = ok ? 0 : Marshal.GetLastWin32Error();
            res.WriteOk = ok;
            res.Written = written;
            res.RspMagic = unchecked((uint)Marshal.ReadInt32(_rspBuf, 4));
            res.Status = Marshal.ReadInt32(_rspBuf, 0x0C);
            res.Extra = unchecked((uint)Marshal.ReadInt32(_rspBuf, 0x10));
            res.Extra64 = unchecked((ulong)Marshal.ReadInt64(_rspBuf, 0x10));
            if (written != REQ_LEN) { /* log in caller via WriteOk? keep quiet */ }
            return res;
        }

        private static XhResult ReadVia787(IntPtr targetHandle, ulong src, IntPtr dst, uint size)
        {
            return Send(CMD_READ_MEMORY, 0, delegate(IntPtr a)
            {
                WriteU64(a, 0, unchecked((ulong)targetHandle.ToInt64()));
                WriteU64(a, 8, src);
                WriteU64(a, 16, unchecked((ulong)dst.ToInt64()));
                WriteU32(a, 24, size);
            });
        }

        private static bool ReadBytes(ulong addr, ReadMode mode, byte[] dst, int size)
        {
            IntPtr read;
            if (mode == ReadMode.Rpm)
            {
                bool ok = ReadProcessMemory(_kprocHandle, addr, _readBuf, new IntPtr(size), out read);
                if (!ok || read.ToInt64() != size) return false;
                Marshal.Copy(_readBuf, dst, 0, size);
                return true;
            }
            if (mode == ReadMode.Driver787)
            {
                XhResult rr = ReadVia787(_kprocHandle, addr, _readBuf, (uint)size);
                if (rr.Status < 0 || rr.Extra < (uint)size) return false;
                Marshal.Copy(_readBuf, dst, 0, size);
                return true;
            }
            return false;
        }

        private static bool ReadU64(ulong addr, ReadMode mode, out ulong value)
        {
            value = 0;
            byte[] b = new byte[8];
            if (!ReadBytes(addr, mode, b, 8)) return false;
            value = BitConverter.ToUInt64(b, 0);
            return true;
        }

        private static string ReadUni(ulong buf, int byteLen, ReadMode mode)
        {
            if (buf == 0 || byteLen <= 0 || byteLen > 1024) return "";
            byte[] raw = new byte[byteLen];
            if (!ReadBytes(buf, mode, raw, byteLen)) return "";
            try { return Encoding.Unicode.GetString(raw); } catch { return ""; }
        }

        private static void WriteU32(IntPtr basePtr, int off, uint v) { Marshal.WriteInt32(basePtr, off, unchecked((int)v)); }
        private static void WriteU64(IntPtr basePtr, int off, ulong v) { Marshal.WriteInt64(basePtr, off, unchecked((long)v)); }

        private static string Hex(IntPtr buf, int len)
        {
            byte[] b = new byte[len];
            Marshal.Copy(buf, b, 0, len);
            return HexBytes(b);
        }

        private static string HexBytes(byte[] b)
        {
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < b.Length; i++) sb.Append(b[i].ToString("X2"));
            return sb.ToString();
        }

        private static bool IsInteresting(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            string n = name.ToLowerInvariant();
            return n.Contains("crossfire") || n.Contains("cshell") || n.Contains("object_x64") || n.Contains("xign") || n.Contains("xmag") || n.Contains("xcorona") || n.Contains("xnina") || n.Contains("xhunter");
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
    }
}
