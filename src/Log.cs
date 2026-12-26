using System;
using System.IO;
using System.Text;

namespace CFESP
{
    /// <summary>Tiny thread-safe logger: optional console + rotating-free text file.</summary>
    internal static class Log
    {
        private static readonly object Sync = new object();
        private static StreamWriter _file;
        private static bool _console;
        private static bool _toFile;

        public static void Init(bool console, string filePath)
        {
            lock (Sync)
            {
                _console = console;
                if (filePath != null)
                {
                    try
                    {
                        _file = new StreamWriter(filePath, false, new UTF8Encoding(false));
                        _file.AutoFlush = true;
                        _toFile = true;
                    }
                    catch
                    {
                        _file = null;
                        _toFile = false;
                    }
                }
            }
        }

        public static void Shutdown()
        {
            lock (Sync)
            {
                if (_file != null)
                {
                    try { _file.Flush(); _file.Dispose(); } catch { }
                    _file = null;
                }
            }
        }

        public static void Info(string msg)
        {
            Write("INFO", msg);
        }

        public static void Warn(string msg)
        {
            Write("WARN", msg);
        }

        public static void Error(string msg)
        {
            Write("ERR ", msg);
        }

        private static void Write(string level, string msg)
        {
            string line = DateTime.Now.ToString("HH:mm:ss.fff") + " [" + level + "] " + msg;
            lock (Sync)
            {
                if (_console)
                {
                    try { Console.WriteLine(line); } catch { }
                }
                if (_toFile && _file != null)
                {
                    try { _file.WriteLine(line); } catch { }
                }
            }
        }
    }
}
