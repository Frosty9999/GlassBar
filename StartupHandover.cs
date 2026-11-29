using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Microsoft.Win32;

namespace GlassBar
{
    /// <summary>
    /// Makes sure the copy of GlassBar named in the "start when I sign in" entry is the one that runs.
    ///
    /// Windows has been seen starting a different GlassBar.exe at sign-in (an old build folder) than the one the
    /// Run entry names. When this copy starts within a few minutes of boot and the Run entry names another
    /// GlassBar.exe that exists, it starts that one and exits. Every start is noted in startup.log next to the
    /// settings, so the next odd boot shows what Windows launched and what the Run entry said at that moment.
    /// </summary>
    internal static class StartupHandover
    {
        private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string RunValueName = "GlassBar";
        private static readonly TimeSpan SignInWindow = TimeSpan.FromMinutes(5);

        /// <returns>True if another copy was started and this one should exit.</returns>
        public static bool HandOverIfNeeded()
        {
            string self = Environment.ProcessPath ?? "";
            string runValue = ReadRunValue();
            string target = ExeFromCommand(runValue);
            TimeSpan uptime = TimeSpan.FromMilliseconds(Environment.TickCount64);

            string action = "start";
            bool handOver = uptime < SignInWindow &&
                            !string.IsNullOrEmpty(target) &&
                            !SamePath(target, self) &&
                            File.Exists(target) &&
                            string.Equals(Path.GetFileName(target), "GlassBar.exe", StringComparison.OrdinalIgnoreCase);

            if (handOver)
            {
                try
                {
                    Process.Start(new ProcessStartInfo(target) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(target) })?.Dispose();
                    action = "handed over to the Run entry's copy";
                }
                catch (Exception ex)
                {
                    handOver = false;
                    action = "hand-over failed (" + ex.Message + "), starting this copy";
                }
            }

            Log($"{action} | this={self} | run={runValue ?? "(none)"} | uptime={uptime:hh\\:mm\\:ss} | parent={ParentName()}");
            return handOver;
        }

        private static string ReadRunValue()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKeyPath, false))
                {
                    return key?.GetValue(RunValueName) as string;
                }
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>The program path from a command line such as "C:\path\GlassBar.exe" --arg.</summary>
        private static string ExeFromCommand(string command)
        {
            if (string.IsNullOrWhiteSpace(command))
            {
                return null;
            }

            command = command.Trim();
            if (command.StartsWith("\""))
            {
                int end = command.IndexOf('"', 1);
                return end > 1 ? command.Substring(1, end - 1) : null;
            }

            int space = command.IndexOf(' ');
            return space > 0 ? command.Substring(0, space) : command;
        }

        private static bool SamePath(string a, string b)
        {
            try
            {
                return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static string ParentName()
        {
            try
            {
                using (Process me = Process.GetCurrentProcess())
                {
                    // Win32_Process would need WMI; the parent id from the process snapshot is enough here.
                    int parentId = Native.ParentProcessId(me.Id);
                    if (parentId <= 0)
                    {
                        return "?";
                    }

                    using (Process parent = Process.GetProcessById(parentId))
                    {
                        return parent.ProcessName + " (" + parentId + ")";
                    }
                }
            }
            catch (Exception)
            {
                return "?";
            }
        }

        private static void Log(string line)
        {
            try
            {
                string path = Path.Combine(Path.GetDirectoryName(Settings.FilePath) ?? "", "startup.log");
                Directory.CreateDirectory(Path.GetDirectoryName(path) ?? "");

                // Keep it small: the last 50 starts.
                string[] old = File.Exists(path) ? File.ReadAllLines(path) : Array.Empty<string>();
                string[] keep = old.Skip(Math.Max(0, old.Length - 49)).ToArray();
                File.WriteAllLines(path, keep.Append(DateTime.Now.ToString("s") + "  " + line));
            }
            catch (Exception)
            {
                // Logging must never stop GlassBar from starting.
            }
        }
    }
}
