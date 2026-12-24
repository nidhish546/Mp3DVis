using System;
using System.IO;
using System.Text;

namespace Mp3DVis.Plugin
{
    /// <summary>
    /// Logging to Mission Planner's own log (log4net, logger "Mp3DVis") AND to a small
    /// rolling file %LOCALAPPDATA%\Mp3DVis\logs\mp3dvis.log so the plugin can be diagnosed
    /// without wading through the whole MP log. Never call per frame; use Throttled().
    /// </summary>
    internal static class PluginLog
    {
        private static readonly log4net.ILog Mp = log4net.LogManager.GetLogger("Mp3DVis");
        private static readonly object Gate = new object();
        private static string _file;
        private static DateTime _lastThrottle = DateTime.MinValue;
        private static string _lastThrottleKey;

        static PluginLog()
        {
            try
            {
                var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Mp3DVis", "logs");
                Directory.CreateDirectory(dir);
                _file = Path.Combine(dir, "mp3dvis.log");
                var fi = new FileInfo(_file);
                if (fi.Exists && fi.Length > 1024 * 1024)
                {
                    var old = _file + ".1";
                    if (File.Exists(old)) File.Delete(old);
                    File.Move(_file, old);
                }
            }
            catch { _file = null; }
        }

        public static string FilePath => _file;

        public static void Info(string msg) => Write("INFO", msg);
        public static void Warn(string msg) => Write("WARN", msg);
        public static void Error(string msg, Exception ex = null) => Write("ERROR", ex == null ? msg : msg + " :: " + ex);

        /// <summary>At most one line per key per <paramref name="minSeconds"/>.</summary>
        public static void Throttled(string key, string msg, double minSeconds = 10)
        {
            var now = DateTime.UtcNow;
            lock (Gate)
            {
                if (key == _lastThrottleKey && (now - _lastThrottle).TotalSeconds < minSeconds) return;
                _lastThrottleKey = key; _lastThrottle = now;
            }
            Info(msg);
        }

        private static void Write(string level, string msg)
        {
            try
            {
                if (level == "ERROR") Mp.Error(msg); else if (level == "WARN") Mp.Warn(msg); else Mp.Info(msg);
            }
            catch { }
            if (_file == null) return;
            try
            {
                lock (Gate)
                    File.AppendAllText(_file, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + " " + level + " " + msg + Environment.NewLine, Encoding.UTF8);
            }
            catch { }
        }
    }
}
