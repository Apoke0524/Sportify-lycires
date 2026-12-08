using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using Microsoft.Win32;

namespace SportifyLyrics
{
    internal static class FollowSpotify
    {
        private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string RunName = "Spotify 三行歌詞";
        internal const string EndedEvent = @"Local\SportifyLyrics.SpotifyEnded";
        private const string StopEvent = @"Local\SportifyLyrics.Watcher.Stop";
        private static readonly string InstallDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SportifyLyrics", "bin");
        private static readonly string Watcher = Path.Combine(InstallDir, "SpotifyWatcher.exe");

        public static bool Enabled
        {
            get
            {
                using (var key = Registry.CurrentUser.OpenSubKey(RunKey))
                    return key != null && String.Equals(key.GetValue(RunName) as string,
                        "\"" + Watcher + "\"", StringComparison.OrdinalIgnoreCase);
            }
        }

        public static void SetEnabled(bool enable)
        {
            using (var gate = new Mutex(false, @"Local\SportifyLyrics.Setup"))
            {
                try
                {
                    if (!gate.WaitOne(5000)) throw new IOException("另一個歌詞程式正在更新啟閉設定。");
                }
                catch (AbandonedMutexException) { } // This thread now owns the mutex.
                try { if (enable) Enable(); else Disable(); }
                finally { gate.ReleaseMutex(); }
            }
        }

        private static void Enable()
        {
            Directory.CreateDirectory(InstallDir);
            var assembly = Assembly.GetExecutingAssembly();
            string installedApp = Path.Combine(InstallDir, "SpotifyLyrics.exe");
            if (!String.Equals(assembly.Location, installedApp, StringComparison.OrdinalIgnoreCase))
                WriteIfChanged(installedApp, File.ReadAllBytes(assembly.Location), false);

            using (var resource = assembly.GetManifestResourceStream("SpotifyWatcher.exe"))
            using (var bytes = new MemoryStream())
            {
                if (resource == null) throw new InvalidDataException("找不到內嵌的 Spotify 啟閉偵測程式。");
                resource.CopyTo(bytes);
                WriteIfChanged(Watcher, bytes.ToArray(), true);
            }

            using (var key = Registry.CurrentUser.CreateSubKey(RunKey))
            {
                bool wasEnabled = Enabled;
                key.SetValue(RunName, "\"" + Watcher + "\"", RegistryValueKind.String);
                try { StartWatcher(); }
                catch { if (!wasEnabled) key.DeleteValue(RunName, false); throw; }
            }
        }

        private static void StartWatcher()
        {
            if (WatcherIsReady()) return;
            using (var process = Process.Start(new ProcessStartInfo(Watcher) {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = InstallDir
            }))
            {
                // Finish enabling only once a subsequent Disable can signal the new process.
                var timeout = Stopwatch.StartNew();
                do
                {
                    if (WatcherIsReady()) return;
                    if (process.WaitForExit(25)) break;
                } while (timeout.ElapsedMilliseconds < 3000);
                if (!WatcherIsReady()) throw new IOException("Spotify 啟閉偵測程式未能啟動。");
            }
        }

        private static bool WatcherIsReady()
        {
            EventWaitHandle stop;
            if (!EventWaitHandle.TryOpenExisting(StopEvent, out stop)) return false;
            using (stop) return !stop.WaitOne(0);
        }

        private static void Disable()
        {
            using (var key = Registry.CurrentUser.OpenSubKey(RunKey, true))
                if (key != null) key.DeleteValue(RunName, false);
            StopWatcher();
        }

        private static void WriteIfChanged(string path, byte[] bytes, bool isWatcher)
        {
            bool exists = File.Exists(path);
            if (exists && File.ReadAllBytes(path).SequenceEqual(bytes)) return;
            string staging = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllBytes(staging, bytes);
                if (exists && isWatcher) StopWatcher();
                if (exists) File.Replace(staging, path, null);
                else File.Move(staging, path);
            }
            catch (IOException)
            {
                if (exists && isWatcher && Enabled) StartWatcher();
                throw;
            }
            finally { if (File.Exists(staging)) File.Delete(staging); }
        }

        private static void StopWatcher()
        {
            EventWaitHandle stop;
            if (!EventWaitHandle.TryOpenExisting(StopEvent, out stop)) return;
            using (stop)
            {
                // Open a handle before signaling so an exiting process can't be confused with a new one.
                var watchers = Process.GetProcessesByName("SpotifyWatcher");
                try
                {
                    stop.Set();
                    foreach (var proc in watchers)
                    {
                        try
                        {
                            if (!proc.HasExited && String.Equals(proc.MainModule.FileName, Watcher,
                                StringComparison.OrdinalIgnoreCase) && !proc.WaitForExit(3000))
                                throw new IOException("啟閉偵測程式仍在結束中，請稍後再試。");
                        }
                        catch (InvalidOperationException) { } // Already exited.
                        catch (Win32Exception) { } // A watcher in another user's session.
                    }
                }
                finally { foreach (var proc in watchers) proc.Dispose(); }
            }
        }
    }
}
