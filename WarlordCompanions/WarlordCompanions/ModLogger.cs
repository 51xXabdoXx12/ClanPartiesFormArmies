using System;
using System.IO;
using System.Reflection;
using System.Text;

namespace ClanArmiesDeployed
{
    // Writes a plain-text CompanionLeadArmy_Log.txt INTO THE MOD'S OWN FOLDER
    // in the game's Modules directory (…\Modules\<ModFolder>\Logs\), resolved
    // from the running DLL's own location — works for Nexus and Steam Workshop
    // installs alike. Never throws — logging must never break the game.
    public static class ModLogger
    {
        private static readonly object _lock = new object();
        private static string _path;
        private static bool _resolved;
        private static string _modRoot;     // …\Modules\CompanionLeadArmy
        private static string _modulesDir;  // …\Modules

        // Resolve the log file path once, from the running DLL's location.
        private static string ResolvePath()
        {
            if (_resolved) return _path;
            _resolved = true;
            try
            {
                Assembly asm = Assembly.GetExecutingAssembly();
                string dllDir = Path.GetDirectoryName(asm.Location);
                // …\Modules\<mod>\bin\Win64_Shipping_Client -> …\Modules\<mod>
                DirectoryInfo modRoot = new DirectoryInfo(dllDir).Parent.Parent;
                _modRoot = modRoot.FullName;
                _modulesDir = modRoot.Parent != null ? modRoot.Parent.FullName : null;
                _path = Path.Combine(modRoot.FullName, "Logs", "CompanionLeadArmy_Log.txt");
            }
            catch { _path = null; }
            return _path;
        }

        // Pull <Version value="vX.Y.Z"/> out of a module's SubModule.xml.
        //
        // Deliberately a plain string scan and NOT a call into EE-Core. A logger must have
        // no dependencies: if this method referenced an EE-Core type, a missing or mismatched
        // EE-Core would make the whole method fail to JIT before its first line ran, and a
        // try/catch in the same method cannot catch that. The banner would then vanish in
        // exactly the situation it exists to explain.
        private static string ReadModuleVersion(string moduleId)
        {
            try
            {
                if (string.IsNullOrEmpty(_modulesDir)) return "unknown";
                string xml = Path.Combine(Path.Combine(_modulesDir, moduleId), "SubModule.xml");
                if (!File.Exists(xml)) return "not installed";

                string text = File.ReadAllText(xml);
                int tag = text.IndexOf("<Version", StringComparison.OrdinalIgnoreCase);
                if (tag < 0) return "unknown";
                int q1 = text.IndexOf('"', tag);
                if (q1 < 0) return "unknown";
                int q2 = text.IndexOf('"', q1 + 1);
                if (q2 <= q1) return "unknown";
                return text.Substring(q1 + 1, q2 - q1 - 1);
            }
            catch { return "unknown"; }
        }

        /// <summary>
        /// Appends a session banner naming every version involved. Call once on mod load.
        ///
        /// This APPENDS rather than truncating, unlike StartNewSession() below, because the
        /// log's history has repeatedly been the only way to tell a fresh problem from an
        /// old one. The delimiter makes sessions findable without throwing the past away.
        /// </summary>
        public static void LogSessionHeader()
        {
            try
            {
                string path = ResolvePath();
                if (path == null) return;

                string dir = Path.GetDirectoryName(path);
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);

                string self = ReadModuleVersion("CompanionLeadArmy");
                string core = ReadModuleVersion("EE-Core");
                string game = ReadModuleVersion("Native");

                var sb = new StringBuilder();
                sb.AppendLine("================================================================");
                sb.AppendLine("=== SESSION START  " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
                sb.AppendLine("===   CompanionLeadArmy : " + self);
                sb.AppendLine("===   EE-Core           : " + core);
                sb.AppendLine("===   Bannerlord        : " + game);
                sb.AppendLine("================================================================");

                lock (_lock)
                {
                    File.AppendAllText(path, sb.ToString());
                }
            }
            catch { /* logging must never crash the game */ }
        }

        // Call once on mod load to start a fresh log each session
        public static void StartNewSession()
        {
            try
            {
                string path = ResolvePath();
                if (path == null) return;

                string dir = Path.GetDirectoryName(path);
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);

                lock (_lock)
                {
                    File.WriteAllText(path,
                        "=== CompanionLeadArmy log started: " + DateTime.Now + " ===" + Environment.NewLine);
                }
            }
            catch { /* logging must never crash the game */ }
        }

        public static void Log(string message)
        {
            try
            {
                string path = ResolvePath();
                if (path == null) return;

                string dir = Path.GetDirectoryName(path);
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);

                lock (_lock)
                {
                    File.AppendAllText(path,
                        "[" + DateTime.Now.ToString("HH:mm:ss") + "] " + message + Environment.NewLine);
                }
            }
            catch { }
        }

        public static void LogError(string context, Exception e)
        {
            try
            {
                string path = ResolvePath();
                if (path == null) return;

                string dir = Path.GetDirectoryName(path);
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);

                var sb = new StringBuilder();
                sb.AppendLine("[" + DateTime.Now.ToString("HH:mm:ss") + "] !!! CRASH in " + context + " !!!");
                sb.AppendLine("Message: " + e.Message);
                sb.AppendLine("StackTrace: " + e.StackTrace);
                if (e.InnerException != null)
                {
                    sb.AppendLine("Inner: " + e.InnerException.Message);
                    sb.AppendLine("Inner StackTrace: " + e.InnerException.StackTrace);
                }
                sb.AppendLine();

                lock (_lock)
                {
                    File.AppendAllText(path, sb.ToString());
                }
            }
            catch { }
        }
    }
}
