using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net;
using System.Reflection;
using System.Runtime.Versioning;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

[assembly: AssemblyTitle("Spotify 三行歌詞")]
[assembly: AssemblyProduct("Spotify 三行歌詞")]
[assembly: AssemblyVersion("1.5.1.0")]
[assembly: TargetFramework(".NETFramework,Version=v4.8")]

namespace SportifyLyrics
{
    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args)
        {
            string command = args.Length == 1 ? args[0] : "";
            if (command == "--enable-follow" || command == "--disable-follow")
            {
                try { FollowSpotify.SetEnabled(command == "--enable-follow"); return 0; }
                catch (Exception ex) { Console.Error.WriteLine(ex.Message); return 1; }
            }
            bool fromWatcher = command == "--follow";
            if (fromWatcher && !FollowSpotify.Enabled) return 0;
            bool firstInstance;
            using (var instance = new Mutex(true, @"Local\SportifyLyrics.Overlay", out firstInstance))
            {
                if (!firstInstance)
                {
                    if (!fromWatcher)
                        MessageBox.Show("歌詞浮窗已開啟，可在工作列通知區找到三行歌詞圖示。",
                            "Spotify 三行歌詞", MessageBoxButton.OK, MessageBoxImage.Information);
                    return 0;
                }

                ServicePointManager.SecurityProtocol = SecurityProtocolType.SystemDefault;
                System.Windows.Media.RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;
                var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                using (var controller = new LyricsController(app))
                {
                    app.Startup += delegate { controller.Start(fromWatcher); };
                    app.Run();
                }
            }
            return 0;
        }
    }

    internal sealed class LyricsController : IDisposable
    {
        private static readonly LyricLine[] PreviewLines = {
            new LyricLine(TimeSpan.Zero, "午後的光落在窗邊"),
            new LyricLine(TimeSpan.FromSeconds(3), "我把腳步放慢一些"),
            new LyricLine(TimeSpan.FromSeconds(6), "我沿著河岸慢慢往前走 直到最後一盞燈亮起"),
            new LyricLine(TimeSpan.FromSeconds(9), "I watch the last light slip between the houses"),
            new LyricLine(TimeSpan.FromSeconds(12), "下一段風景正要出現"),
            new LyricLine(TimeSpan.FromSeconds(15), "路燈在身後一盞盞亮起"),
            new LyricLine(TimeSpan.FromSeconds(18), "我沿著歌聲回家")
        };
        private static readonly TimeSpan PreviewDuration = TimeSpan.FromSeconds(8);
        private static readonly TimeSpan HaloPreviewDuration = TimeSpan.FromSeconds(15);
        private static readonly TimeSpan WelcomeDuration = TimeSpan.FromSeconds(5);

        private readonly Dispatcher dispatcher;
        private readonly SpotifyPlayback playback = new SpotifyPlayback();
        private readonly LyricsSource source = new LyricsSource();
        private readonly Overlay overlay = new Overlay();
        private readonly DispatcherTimer refreshTimer = new DispatcherTimer();
        private readonly DispatcherTimer cueTimer = new DispatcherTimer();
        private readonly Forms.NotifyIcon tray = new Forms.NotifyIcon();
        private readonly Forms.ContextMenuStrip menu = new Forms.ContextMenuStrip();
        private readonly Forms.ToolStripMenuItem status = new Forms.ToolStripMenuItem();
        private readonly Forms.ToolStripMenuItem follow = new Forms.ToolStripMenuItem("跟隨 Spotify 啟閉");
        private readonly Forms.ToolStripMenuItem autoHalo = new Forms.ToolStripMenuItem("依背景自動調整柔邊");
        private readonly string autoHaloOffFile = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SportifyLyrics", "auto-halo.disabled");
        private EventWaitHandle spotifyEnded;
        private RegisteredWaitHandle endListener;
        private readonly Icon icon;
        private readonly Stopwatch uptime = Stopwatch.StartNew();
        private readonly Dictionary<Tuple<string, string, string, int>, IList<LyricLine>> cache =
            new Dictionary<Tuple<string, string, string, int>, IList<LyricLine>>();
        private readonly Queue<Tuple<string, string, string, int>> cacheOrder =
            new Queue<Tuple<string, string, string, int>>();

        private Tuple<string, string, string, int> track;
        private CancellationTokenSource pending;
        private IList<LyricLine> lines;
        private PlaybackFrame frame;
        private TimeSpan sampledAt;
        private IList<LyricLine> displayedLyrics;
        private int displayedIndex;
        private TimeSpan retryAt;
        private TimeSpan previewUntil;
        private bool previewWithHalo;
        private bool reading;
        private int refreshRequested;
        private volatile bool stopped;

        public LyricsController(Application app)
        {
            dispatcher = app.Dispatcher;
            status.Enabled = false;
            menu.Items.Add(status);
            menu.Items.Add(new Forms.ToolStripSeparator());
            autoHalo.CheckOnClick = true;
            autoHalo.Checked = !File.Exists(autoHaloOffFile);
            autoHalo.CheckedChanged += delegate { SaveAutoHaloPreference(); Draw(); };
            menu.Items.Add(autoHalo);
            menu.Items.Add("預覽三行歌詞（8 秒）", null, delegate { BeginPreview(false); });
            menu.Items.Add("試看逐字柔邊（15 秒）", null, delegate { BeginPreview(true); });
            var locked = new Forms.ToolStripMenuItem("鎖定位置（滑鼠完全穿透）") { CheckOnClick = true };
            locked.CheckedChanged += delegate { overlay.MoveMode = !locked.Checked; };
            menu.Items.Add(locked);
            menu.Items.Add("還原預設位置", null, delegate { overlay.ResetPosition(); });
            menu.Items.Add(new Forms.ToolStripSeparator());
            follow.Click += delegate { ConfigureFollowing(!follow.Checked); };
            menu.Items.Add(follow);
            menu.Items.Add("結束", null, delegate { app.Shutdown(); });

            icon = Icon.ExtractAssociatedIcon(Assembly.GetExecutingAssembly().Location);
            tray.Icon = icon;
            tray.ContextMenuStrip = menu;
            SetStatus("等待 Spotify 桌面版播放");
            refreshTimer.Tick += Poll;
            cueTimer.Tick += delegate { Draw(); };
            playback.Changed += PlaybackChanged;
        }

        public void Start(bool fromWatcher)
        {
            follow.Checked = FollowSpotify.Enabled;
            if (follow.Checked)
            {
                ListenForSpotifyExit(fromWatcher);
                if (!fromWatcher) ConfigureFollowing(true);
            }
            overlay.Show();
            tray.Visible = true;
            Draw();
            Poll(null, EventArgs.Empty);
        }

        private void ConfigureFollowing(bool enable)
        {
            try
            {
                if (enable) ListenForSpotifyExit(false);
                FollowSpotify.SetEnabled(enable);
            }
            catch (Exception ex)
            {
                MessageBox.Show("更新 Spotify 啟閉設定時遇到問題。\n" + ex.Message,
                    "Spotify 三行歌詞", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            finally
            {
                follow.Checked = FollowSpotify.Enabled;
                if (!follow.Checked) StopListeningForExit();
            }
        }

        private void ListenForSpotifyExit(bool keepPendingSignal)
        {
            if (spotifyEnded != null) return;
            var signal = new EventWaitHandle(false, EventResetMode.AutoReset, FollowSpotify.EndedEvent);
            spotifyEnded = signal;
            if (!keepPendingSignal) signal.Reset();
            endListener = ThreadPool.RegisterWaitForSingleObject(signal, delegate
            {
                dispatcher.BeginInvoke(new Action(delegate
                {
                    if (!stopped && spotifyEnded == signal && follow.Checked)
                        Application.Current.Shutdown();
                }));
            }, null, Timeout.Infinite, false);
        }

        private void StopListeningForExit()
        {
            if (endListener != null) { endListener.Unregister(null); endListener = null; }
            if (spotifyEnded != null) { spotifyEnded.Dispose(); spotifyEnded = null; }
        }

        private void PlaybackChanged(object sender, EventArgs args)
        {
            // WinRT can deliver metadata, position and status together on a worker thread.
            if (stopped || Interlocked.Exchange(ref refreshRequested, 1) != 0) return;
            dispatcher.BeginInvoke(new Action(delegate
            {
                if (!stopped && !reading && Volatile.Read(ref refreshRequested) != 0)
                    ScheduleRefresh(TimeSpan.FromMilliseconds(120));
            }));
        }

        private void ScheduleRefresh(TimeSpan delay)
        {
            refreshTimer.Stop();
            refreshTimer.Interval = delay;
            refreshTimer.Start();
        }

        private async void Poll(object sender, EventArgs args)
        {
            refreshTimer.Stop();
            if (reading || stopped) return;
            reading = true;
            Interlocked.Exchange(ref refreshRequested, 0);
            var fallback = TimeSpan.FromSeconds(30);
            try
            {
                PlaybackFrame sample = await playback.ReadAsync();
                if (stopped) return;
                var previousTrack = track;
                bool wasMissingTimeline = frame != null && !frame.HasTimeline;
                Apply(sample);
                if (sample != null && !sample.HasTimeline && (!wasMissingTimeline || !object.Equals(previousTrack, track)))
                    fallback = TimeSpan.FromSeconds(1);
                else if (sample != null && sample.IsPlaying)
                    fallback = TimeSpan.FromSeconds(15);
            }
            catch (Exception ex)
            {
                if (stopped) return;
                Debug.WriteLine(ex);
                Apply(null);
                SetStatus("暫時無法讀取 Windows 播放狀態");
                fallback = TimeSpan.FromSeconds(5);
            }
            finally
            {
                reading = false;
                if (!stopped)
                    ScheduleRefresh(Volatile.Read(ref refreshRequested) == 0 ?
                        fallback : TimeSpan.FromMilliseconds(120));
            }
        }

        private void Apply(PlaybackFrame sample)
        {
            TimeSpan now = uptime.Elapsed;
            var key = sample == null ? null : Tuple.Create(sample.Title, sample.Artist, sample.Album,
                (int)Math.Round(sample.Duration.TotalSeconds));
            // A seek should land directly on its destination even if it moved only one line.
            if (displayedLyrics != PreviewLines && sample != null && frame != null &&
                Math.Abs((PositionAt(now) - sample.Position).TotalMilliseconds) > 650)
                displayedLyrics = null;
            frame = sample;
            sampledAt = now;
            if (!object.Equals(track, key))
            {
                if (pending != null) pending.Cancel();
                pending = null;
                track = key;
                lines = null;
                retryAt = TimeSpan.Zero;
                if (key != null) cache.TryGetValue(key, out lines);
            }

            if (frame == null)
                SetStatus("等待 Spotify 桌面版播放");
            else if (!frame.HasTimeline)
                SetStatus("等待 Spotify 提供播放進度");
            else if (lines != null)
                SetStatus(lines.Count == 0 ? "這首歌暫無同步歌詞" :
                    frame.IsPlaying ? "歌詞同步中" : "已暫停");
            else if (pending == null && uptime.Elapsed >= retryAt)
                FetchLyrics(frame);

            Draw();
        }

        private async void FetchLyrics(PlaybackFrame sample)
        {
            var request = new CancellationTokenSource();
            pending = request;
            SetStatus("正在尋找同步歌詞");
            try
            {
                var result = await source.GetAsync(sample.Title, sample.Artist, sample.Album,
                    sample.Duration, request.Token);
                if (request.IsCancellationRequested || stopped) return;
                lines = result;
                if (result.Count > 0)
                {
                    if (cacheOrder.Count >= 32) cache.Remove(cacheOrder.Dequeue());
                    cache.Add(track, result);
                    cacheOrder.Enqueue(track);
                }
                SetStatus(result.Count == 0 ? "這首歌暫無同步歌詞" :
                    frame.IsPlaying ? "歌詞同步中" : "已暫停");
                Draw();
            }
            catch (Exception ex)
            {
                if (request.IsCancellationRequested || stopped) return;
                Debug.WriteLine(ex);
                retryAt = uptime.Elapsed + TimeSpan.FromSeconds(30);
                SetStatus("歌詞服務暫時無法連線，稍後重試");
            }
            finally
            {
                if (pending == request) pending = null;
                request.Dispose();
            }
        }

        private void BeginPreview(bool withHalo)
        {
            previewWithHalo = withHalo;
            previewUntil = uptime.Elapsed + (withHalo ? HaloPreviewDuration : PreviewDuration);
            displayedLyrics = null;
            Draw();
        }

        private void SaveAutoHaloPreference()
        {
            try
            {
                if (autoHalo.Checked) File.Delete(autoHaloOffFile);
                else
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(autoHaloOffFile));
                    File.WriteAllText(autoHaloOffFile, String.Empty);
                }
            }
            catch (IOException ex) { Debug.WriteLine(ex); }
            catch (UnauthorizedAccessException ex) { Debug.WriteLine(ex); }
        }

        private void Draw()
        {
            cueTimer.Stop();
            var now = uptime.Elapsed;
            var remaining = previewUntil - now;
            bool previewing = remaining > TimeSpan.Zero;
            bool withHalo = previewing && previewWithHalo;
            bool hasLyrics = frame != null && frame.HasTimeline && lines != null && lines.Count > 0;
            overlay.SetHaloMode(autoHalo.Checked && !withHalo && (hasLyrics || previewing), withHalo);
            if (previewing && (!withHalo || !hasLyrics))
            {
                var duration = withHalo ? HaloPreviewDuration : PreviewDuration;
                var position = PreviewLines[1].Time + duration - remaining;
                int index = DisplayCue(PreviewLines, position);
                var untilNext = PreviewLines[index + 1].Time - position;
                ScheduleDraw(remaining < untilNext ? remaining : untilNext);
                return;
            }
            if (hasLyrics)
            {
                var position = PositionAt(now);
                int next = DisplayCue(lines, position) + 1;
                TimeSpan? wake = withHalo ? remaining : (TimeSpan?)null;
                if (frame.IsPlaying && next < lines.Count &&
                    (frame.Duration <= TimeSpan.Zero || lines[next].Time <= frame.Duration))
                {
                    var untilNext = TimeSpan.FromMilliseconds((lines[next].Time - position).TotalMilliseconds / frame.Rate);
                    if (!wake.HasValue || untilNext < wake.Value) wake = untilNext;
                }
                if (wake.HasValue) ScheduleDraw(wake.Value);
                return;
            }

            displayedLyrics = null;
            if (frame == null && now < WelcomeDuration)
            {
                overlay.SetLines("", "在 Spotify 桌面版播放一首歌", "");
                ScheduleDraw(WelcomeDuration - now);
            }
            else
                overlay.SetLines("", "", "");
        }

        private TimeSpan PositionAt(TimeSpan now)
        {
            if (!frame.IsPlaying) return frame.Position;
            var position = frame.Position + TimeSpan.FromMilliseconds((now - sampledAt).TotalMilliseconds * frame.Rate);
            return frame.Duration > TimeSpan.Zero && position > frame.Duration ? frame.Duration : position;
        }

        private int DisplayCue(IList<LyricLine> lyrics, TimeSpan position)
        {
            int index = FindCurrent(lyrics, position);
            if (displayedLyrics != lyrics || index != displayedIndex)
            {
                int direction = displayedLyrics == lyrics ? index - displayedIndex : 0;
                overlay.SetLines(LineAt(lyrics, index - 1), LineAt(lyrics, index), LineAt(lyrics, index + 1),
                    Math.Abs(direction) == 1 ? direction : 0);
                displayedLyrics = lyrics;
                displayedIndex = index;
            }
            return index;
        }

        private void ScheduleDraw(TimeSpan delay)
        {
            cueTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(1, Math.Ceiling(delay.TotalMilliseconds)));
            cueTimer.Start();
        }

        internal static int FindCurrent(IList<LyricLine> lyrics, TimeSpan position)
        {
            int left = 0, right = lyrics.Count;
            while (left < right)
            {
                int middle = left + (right - left) / 2;
                if (lyrics[middle].Time <= position) left = middle + 1;
                else right = middle;
            }
            return left - 1;
        }

        private static string LineAt(IList<LyricLine> lyrics, int index)
        {
            return index >= 0 && index < lyrics.Count ? lyrics[index].Text : "";
        }

        private void SetStatus(string message)
        {
            if (status.Text == message) return;
            status.Text = message;
            tray.Text = "Spotify 三行歌詞\n" + message;
        }

        public void Dispose()
        {
            stopped = true;
            StopListeningForExit();
            refreshTimer.Stop();
            cueTimer.Stop();
            playback.Changed -= PlaybackChanged;
            playback.Dispose();
            if (pending != null) pending.Cancel();
            tray.Visible = false;
            tray.Dispose();
            menu.Dispose();
            if (icon != null) icon.Dispose();
        }
    }
}
