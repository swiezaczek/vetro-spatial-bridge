using System;
using System.Globalization;
using System.IO;
using System.Text;

namespace SpatialBridge
{
    /// <summary>
    /// Lightweight, thread-safe, RAM-bounded file logger for Tizen 9+ (where journalctl/dlogutil
    /// may be empty). Rotates atomically at 64 KiB (single .1 backup -> <= 128 KiB worst-case in /tmp).
    /// Never throws.
    /// </summary>
    internal static class HelperLogger
    {
        public const int MaxLogBytes = 64 * 1024;
        private static readonly object Sync = new object();
        private static string? _logPath;

        public static string? LogPath => _logPath;

        public static void Configure(string? path)
        {
            lock (Sync)
            {
                _logPath = string.IsNullOrWhiteSpace(path) ? null : path!.Trim();
                if (_logPath != null)
                {
                    try
                    {
                        string? dir = Path.GetDirectoryName(_logPath);
                        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                            Directory.CreateDirectory(dir);
                    }
                    catch { }
                }
            }
        }

        public static void Info(string message) => Write("INFO", message);
        public static void Warn(string message) => Write("WARN", message);
        public static void Error(string message) => Write("ERR", message);

        private static void Write(string level, string message)
        {
            string? path = _logPath;
            if (path == null) return;

            string line = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture)
                + " [" + level + "] " + (message ?? "") + "\n";

            lock (Sync)
            {
                try
                {
                    if (File.Exists(path))
                    {
                        var fi = new FileInfo(path);
                        if (fi.Length >= MaxLogBytes)
                        {
                            string backup = path + ".1";
                            try
                            {
                                if (File.Exists(backup)) File.Delete(backup);
                                File.Move(path, backup);
                            }
                            catch
                            {
                                try { File.WriteAllText(path, ""); } catch { }
                            }
                        }
                    }

                    using var fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                    byte[] bytes = Encoding.UTF8.GetBytes(line);
                    fs.Write(bytes, 0, bytes.Length);
                    fs.Flush();
                }
                catch { }
            }
        }
    }
}
