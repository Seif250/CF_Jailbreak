using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace CFESP
{
    public sealed class ModuleInfo
    {
        public string Name = "";
        public string Path = "";
        public ulong Base;
        public uint Size;
    }

    public sealed class PeSection
    {
        public string Name = "";
        public uint VirtualSize;
        public uint VirtualAddress;
        public uint RawSize;
        public uint Characteristics;
        public bool Executable { get { return (Characteristics & 0x20000000) != 0; } }
    }

    public sealed class PeInfo
    {
        public uint SizeOfImage;
        public uint TimeDateStamp;
        public List<PeSection> Sections = new List<PeSection>();
    }

    /// <summary>
    /// Read-only view of the game process. Never writes game memory.
    /// Two backends: the classic OpenProcess/ReadProcessMemory one, and the kernel one
    /// (KernelRw) used for the live game because XIGNCODE3 denies usermode reads.
    /// </summary>
    public sealed class ProcessMemory
    {
        public IntPtr Handle = IntPtr.Zero;
        public int Pid;
        public string OpenError = "";

        private readonly bool _kernelMode;
        private KernelRw _kr;
        private ulong _dtb;
        private ulong _eprocess;
        private ulong _peb;
        public string LastLookupError = "";

        public ProcessMemory() { }
        public ProcessMemory(bool kernelMode) { _kernelMode = kernelMode; }

        public bool IsKernelMode { get { return _kernelMode; } }
        public bool IsOpen { get { return _kernelMode ? (_kr != null && _dtb != 0) : Handle != IntPtr.Zero; } }
        public string Backend { get { return _kernelMode ? "kernel" : "usermode"; } }
        public ulong Eprocess { get { return _eprocess; } }
        public ulong Dtb { get { return _dtb; } }
        public KernelRw Kernel { get { return _kr; } }

        private bool EnsureKernel()
        {
            if (_kr != null) return true;
            KernelRw kr = new KernelRw();
            if (!kr.Open())
            {
                OpenError = "kernel backend: " + kr.LastError;
                LastLookupError = kr.LastError;
                kr.Dispose();
                return false;
            }
            _kr = kr;
            return true;
        }

        public void Dispose()
        {
            Close();
            if (_kr != null) { try { _kr.Dispose(); } catch { } _kr = null; }
        }

        public static string Win32Message(int code)
        {
            try { return new System.ComponentModel.Win32Exception(code).Message + " (" + code + ")"; }
            catch { return "error " + code.ToString(); }
        }

        public bool Open(int pid)
        {
            Close();
            Pid = pid;
            OpenError = "";

            if (_kernelMode)
            {
                if (!EnsureKernel()) return false;
                try
                {
                    KernelProcess kp;
                    if (!_kr.FindProcess(null, pid, out kp))
                    {
                        OpenError = "kernel backend: " + _kr.LastError;
                        return false;
                    }
                    ulong peb = 0;
                    _kr.KRead64(kp.Eprocess + (ulong)KernelRw.OFF_PEB, out peb);
                    _dtb = kp.Dtb;
                    _eprocess = kp.Eprocess;
                    _peb = peb;
                    _kr.ClearXlat();
                    return true;
                }
                catch (Exception ex)
                {
                    OpenError = "kernel backend exception: " + ex.Message;
                    return false;
                }
            }

            // Minimal access: read + query. Try the full query right first, then the
            // limited-information variant (some protected processes allow only that).
            int err = 0;
            Handle = Native.OpenProcess(Native.PROCESS_VM_READ | Native.PROCESS_QUERY_INFORMATION, false, pid);
            if (Handle == IntPtr.Zero)
            {
                err = Marshal.GetLastWin32Error();
                Handle = Native.OpenProcess(Native.PROCESS_VM_READ | Native.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
                if (Handle == IntPtr.Zero)
                {
                    err = Marshal.GetLastWin32Error();
                    OpenError = Win32Message(err);
                    // patcher_cf.exe is requireAdministrator, so the game usually runs elevated (High IL).
                    // A medium-integrity CFESP.exe then gets ERROR_ACCESS_DENIED from OpenProcess.
                    if (err == 5) OpenError += " - run CFESP.exe as administrator (right-click > Run as administrator, or use run.cmd)";
                }
            }
            if (Handle == IntPtr.Zero)
            {
                return false;
            }
            return true;
        }

        public void Close()
        {
            _dtb = 0;
            _eprocess = 0;
            _peb = 0;
            if (Handle != IntPtr.Zero)
            {
                Native.CloseHandle(Handle);
                Handle = IntPtr.Zero;
            }
        }

        public int LastError; // Win32 error of the most recent failed Read

        public bool Read(ulong address, byte[] buffer, int size)
        {
            if (_kernelMode)
            {
                if (_kr == null || _dtb == 0 || address < 0x10000) return false;
                if (size <= 0) return true;
                if (buffer == null || buffer.Length < size) return false;
                LastError = 0;
                bool kok = _kr.ReadVirtual(_dtb, address, buffer, 0, size);
                if (!kok) LastError = 299; // ERROR_PARTIAL_COPY
                return kok;
            }
            if (Handle == IntPtr.Zero || address < 0x10000) return false;
            if (size <= 0) return true;
            if (buffer == null || buffer.Length < size) return false;
            IntPtr read;
            LastError = 0;
            bool ok = Native.ReadProcessMemory(Handle, address, buffer, new IntPtr(size), out read);
            if (!ok)
            {
                LastError = Marshal.GetLastWin32Error();
                return false;
            }
            if (read.ToInt64() != size)
            {
                LastError = 299; // ERROR_PARTIAL_COPY
                return false;
            }
            return true;
        }

        public bool Read(ulong address, byte[] buffer)
        {
            return Read(address, buffer, buffer.Length);
        }

        public bool TryReadU64(ulong address, out ulong value)
        {
            byte[] b = new byte[8];
            value = 0;
            if (!Read(address, b, 8)) return false;
            value = BitConverter.ToUInt64(b, 0);
            return true;
        }

        public bool TryReadU32(ulong address, out uint value)
        {
            byte[] b = new byte[4];
            value = 0;
            if (!Read(address, b, 4)) return false;
            value = BitConverter.ToUInt32(b, 0);
            return true;
        }

        public bool TryReadI32(ulong address, out int value)
        {
            byte[] b = new byte[4];
            value = 0;
            if (!Read(address, b, 4)) return false;
            value = BitConverter.ToInt32(b, 0);
            return true;
        }

        public bool TryReadF32(ulong address, out float value)
        {
            byte[] b = new byte[4];
            value = 0f;
            if (!Read(address, b, 4)) return false;
            value = BitConverter.ToSingle(b, 0);
            return true;
        }

        public bool IsReadableRegion(ulong address)
        {
            ulong baseAddr;
            ulong size;
            uint protect;
            uint state;
            if (!QueryRegion(address, out baseAddr, out size, out protect, out state)) return false;
            if (state != Native.MEM_COMMIT) return false;
            if (address < baseAddr || address >= baseAddr + size) return false;
            return IsReadableProtect(protect);
        }

        public static bool IsReadableProtect(uint protect)
        {
            if ((protect & Native.PAGE_GUARD) != 0) return false;
            uint p = protect & 0xFF;
            return p == Native.PAGE_READONLY || p == Native.PAGE_READWRITE || p == Native.PAGE_WRITECOPY
                || p == Native.PAGE_EXECUTE_READ || p == Native.PAGE_EXECUTE_READWRITE || p == Native.PAGE_EXECUTE_WRITECOPY;
        }

        public static bool IsExecutableProtect(uint protect)
        {
            if ((protect & Native.PAGE_GUARD) != 0) return false;
            uint p = protect & 0xFF;
            return p == Native.PAGE_EXECUTE || p == Native.PAGE_EXECUTE_READ
                || p == Native.PAGE_EXECUTE_READWRITE || p == Native.PAGE_EXECUTE_WRITECOPY;
        }

        public bool QueryRegion(ulong address, out ulong baseAddr, out ulong size, out uint protect, out uint state)
        {
            baseAddr = 0; size = 0; protect = 0; state = 0;
            if (_kernelMode)
            {
                if (_kr == null || _dtb == 0) return false;
                return _kr.QueryRegion(_dtb, address, out baseAddr, out size, out protect, out state);
            }
            if (Handle == IntPtr.Zero) return false;
            Native.MEMORY_BASIC_INFORMATION mbi;
            UIntPtr ret = Native.VirtualQueryEx(Handle, address, out mbi, new UIntPtr((uint)Marshal.SizeOf(typeof(Native.MEMORY_BASIC_INFORMATION))));
            if (ret == UIntPtr.Zero) return false;
            baseAddr = (ulong)mbi.BaseAddress.ToInt64();
            size = (ulong)mbi.RegionSize.ToInt64();
            protect = mbi.Protect;
            state = mbi.State;
            return size > 0;
        }

        // ------------------------------------------------------------------
        // Process and module discovery
        // ------------------------------------------------------------------

        public static int FindProcessId(string exeName)
        {
            IntPtr snap = Native.CreateToolhelp32Snapshot(Native.TH32CS_SNAPPROCESS, 0);
            if (snap == IntPtr.Zero || snap == new IntPtr(-1)) return 0;
            try
            {
                Native.PROCESSENTRY32 pe = new Native.PROCESSENTRY32();
                pe.dwSize = (uint)Marshal.SizeOf(typeof(Native.PROCESSENTRY32));
                if (Native.Process32First(snap, ref pe))
                {
                    do
                    {
                        if (pe.szExeFile != null && string.Equals(pe.szExeFile, exeName, StringComparison.OrdinalIgnoreCase))
                        {
                            return (int)pe.th32ProcessID;
                        }
                    } while (Native.Process32Next(snap, ref pe));
                }
            }
            finally
            {
                Native.CloseHandle(snap);
            }
            return 0;
        }

        /// <summary>Drop the kernel handle and unload the transient driver (used when the game exits).</summary>
        public void ReleaseKernel()
        {
            if (!_kernelMode) { Close(); return; }
            Close();
            if (_kr != null) { try { _kr.Dispose(); } catch { } _kr = null; }
            try { DriverHost.Unload(); } catch { }
        }

        /// <summary>Kernel-aware process lookup for the reader loop (usermode falls back to Toolhelp).</summary>
        public int FindProcessIdByName(string exeName)
        {
            if (!_kernelMode) return ProcessMemory.FindProcessId(exeName);
            // Do not load the kernel driver just to poll: while the game is not running the
            // tool simply sleeps with no driver/service loaded. A plain process-list check is
            // enough to know whether there is anything to attach to.
            string procName = exeName;
            if (procName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) procName = procName.Substring(0, procName.Length - 4);
            try
            {
                if (System.Diagnostics.Process.GetProcessesByName(procName).Length == 0) return 0;
            }
            catch { }
            if (!EnsureKernel()) return 0;
            KernelProcess kp;
            if (_kr.FindProcess(exeName, 0, out kp)) return kp.Pid;
            LastLookupError = _kr.LastError;
            return 0;
        }

        public List<ModuleInfo> EnumerateModules()
        {
            if (_kernelMode)
            {
                return EnumerateModulesPeb();
            }
            List<ModuleInfo> list = EnumerateModulesToolhelp();
            if (list.Count == 0)
            {
                list = EnumerateModulesPeb();
            }
            return list;
        }

        private List<ModuleInfo> EnumerateModulesToolhelp()
        {
            List<ModuleInfo> list = new List<ModuleInfo>();
            IntPtr snap = Native.CreateToolhelp32Snapshot(Native.TH32CS_SNAPMODULE | Native.TH32CS_SNAPMODULE32, (uint)Pid);
            if (snap == IntPtr.Zero || snap == new IntPtr(-1)) return list;
            try
            {
                Native.MODULEENTRY32 me = new Native.MODULEENTRY32();
                me.dwSize = (uint)Marshal.SizeOf(typeof(Native.MODULEENTRY32));
                if (Native.Module32First(snap, ref me))
                {
                    do
                    {
                        ModuleInfo m = new ModuleInfo();
                        m.Name = me.szModule ?? "";
                        m.Path = me.szExePath ?? "";
                        m.Base = (ulong)me.modBaseAddr.ToInt64();
                        m.Size = me.modBaseSize;
                        if (m.Base != 0) list.Add(m);
                    } while (Native.Module32Next(snap, ref me));
                }
            }
            catch
            {
                // fall through with whatever we have
            }
            finally
            {
                Native.CloseHandle(snap);
            }
            return list;
        }

        /// <summary>Remote PEB walk. Usermode: NtQueryInformationProcess + RPM; kernel: EPROCESS.Peb + KernelRw.</summary>
        private List<ModuleInfo> EnumerateModulesPeb()
        {
            List<ModuleInfo> list = new List<ModuleInfo>();
            try
            {
                ulong peb = 0;
                if (_kernelMode)
                {
                    peb = _peb;
                }
                else
                {
                    Native.PROCESS_BASIC_INFORMATION pbi = new Native.PROCESS_BASIC_INFORMATION();
                    int retLen;
                    int status = Native.NtQueryInformationProcess(Handle, 0, ref pbi, Marshal.SizeOf(typeof(Native.PROCESS_BASIC_INFORMATION)), out retLen);
                    if (status != 0 || pbi.PebBaseAddress == IntPtr.Zero) return list;
                    peb = (ulong)pbi.PebBaseAddress.ToInt64();
                }
                if (peb == 0 || !IsUserRange(peb)) return list;
                ulong ldr;
                if (!TryReadU64(peb + 0x18, out ldr) || ldr == 0) return list;
                ulong head;
                if (!TryReadU64(ldr + 0x20, out head) || head == 0) return list;
                ulong cur = head;
                for (int i = 0; i < 512; i++)
                {
                    ulong entryBase = cur - 0x10;
                    ulong dllBase;
                    byte[] hdr = new byte[0x70];
                    if (!Read(entryBase, hdr, 0x70)) break;
                    dllBase = BitConverter.ToUInt64(hdr, 0x30);
                    uint sizeOfImage = BitConverter.ToUInt32(hdr, 0x40);
                    ushort fullLen = BitConverter.ToUInt16(hdr, 0x48);
                    ulong fullBuf = BitConverter.ToUInt64(hdr, 0x50);
                    ushort baseLen = BitConverter.ToUInt16(hdr, 0x58);
                    ulong baseBuf = BitConverter.ToUInt64(hdr, 0x60);
                    string fullName = ReadUnicodeString(fullBuf, fullLen);
                    string baseName = ReadUnicodeString(baseBuf, baseLen);
                    if (dllBase != 0 && sizeOfImage != 0)
                    {
                        ModuleInfo m = new ModuleInfo();
                        m.Name = baseName.Length > 0 ? baseName : fullName;
                        m.Path = fullName;
                        m.Base = dllBase;
                        m.Size = sizeOfImage;
                        list.Add(m);
                    }
                    ulong next;
                    if (!TryReadU64(cur, out next) || next == 0 || next == head) break;
                    cur = next;
                }
            }
            catch
            {
            }
            return list;
        }

        private static bool IsUserRange(ulong p)
        {
            return p >= 0x10000UL && p < 0x00007FFFFFFFFFFFUL;
        }

        private string ReadUnicodeString(ulong buffer, int byteLength)
        {
            if (buffer == 0 || byteLength <= 0 || byteLength > 1024) return "";
            byte[] raw = new byte[byteLength];
            if (!Read(buffer, raw, byteLength)) return "";
            try { return Encoding.Unicode.GetString(raw); }
            catch { return ""; }
        }

        // ------------------------------------------------------------------
        // In-memory PE headers (diagnostics + section list)
        // ------------------------------------------------------------------

        public PeInfo ReadPeInfo(ulong moduleBase)
        {
            PeInfo info = new PeInfo();
            try
            {
                byte[] dos = new byte[0x40];
                if (!Read(moduleBase, dos, 0x40)) return info;
                if (dos[0] != (byte)'M' || dos[1] != (byte)'Z') return info;
                uint peOff = BitConverter.ToUInt32(dos, 0x3C);
                if (peOff == 0 || peOff > 0x100000) return info;
                byte[] nt = new byte[0x108];
                if (!Read(moduleBase + peOff, nt, 0x108)) return info;
                if (nt[0] != (byte)'P' || nt[1] != (byte)'E' || nt[2] != 0 || nt[3] != 0) return info;
                ushort numSections = BitConverter.ToUInt16(nt, 6);
                ushort optSize = BitConverter.ToUInt16(nt, 20);
                ushort magic = BitConverter.ToUInt16(nt, 24);
                info.TimeDateStamp = BitConverter.ToUInt32(nt, 8);
                if (magic == 0x20B)
                {
                    info.SizeOfImage = BitConverter.ToUInt32(nt, 24 + 56);
                }
                else
                {
                    info.SizeOfImage = BitConverter.ToUInt32(nt, 24 + 56);
                }
                if (numSections > 96) numSections = 96;
                uint secOff = peOff + 24 + optSize;
                byte[] secs = new byte[numSections * 40];
                if (numSections > 0 && Read(moduleBase + secOff, secs, secs.Length))
                {
                    for (int i = 0; i < numSections; i++)
                    {
                        int o = i * 40;
                        PeSection s = new PeSection();
                        int nameLen = 0;
                        while (nameLen < 8 && secs[o + nameLen] != 0) nameLen++;
                        s.Name = Encoding.ASCII.GetString(secs, o, nameLen);
                        s.VirtualSize = BitConverter.ToUInt32(secs, o + 8);
                        s.VirtualAddress = BitConverter.ToUInt32(secs, o + 12);
                        s.RawSize = BitConverter.ToUInt32(secs, o + 16);
                        s.Characteristics = BitConverter.ToUInt32(secs, o + 36);
                        info.Sections.Add(s);
                    }
                }
            }
            catch
            {
            }
            return info;
        }
    }
}
