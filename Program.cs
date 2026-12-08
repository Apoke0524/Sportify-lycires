using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Net;
using System.Reflection;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

[assembly: AssemblyTitle("Spotify 三行歌詞")]
[assembly: AssemblyProduct("Spotify 三行歌詞")]
[assembly: TargetFramework(".NETFramework,Version=v4.8")]

namespace SportifyLyrics
{
    internal static class Program
    {
        [STAThread]
        private static void Main()
        {
            bool firstInstance;
            using (var instance = new Mutex(true, @"Local\SportifyLyrics.Overlay", out firstInstance))
            {
                if (!firstInstance)
                {
                    MessageBox.Show("歌詞浮窗已開啟，可在工作列通知區找到三行歌詞圖示。",
                        "Spotify 三行歌詞", MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }

                ServicePointManager.SecurityProtocol = SecurityProtocolType.SystemDefault;
                var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                using (var controller = new LyricsController(app))
                {
                    app.Startup += delegate { controller.Start(); };
                    app.Run();
                }
            }
        }
    }

    internal sealed class LyricsController : IDisposable
    {
        private readonly Application app;
        private readonly SpotifyPlayback playback = new SpotifyPlayback();
        private readonly LyricsSource source = new LyricsSource();
        private readonly Overlay overlay = new Overlay();
        private readonly DispatcherTimer timer = new DispatcherTimer();
        private readonly Forms.NotifyIcon tray = new Forms.NotifyIcon();
        private readonly Forms.ContextMenuStrip menu = new Forms.ContextMenuStrip();
        private readonly Forms.ToolStripMenuItem status = new Forms.ToolStripMenuItem();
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
        private TimeSpan retryAt;
        private TimeSpan previewUntil;
        private bool reading;
        private bool stopped;

        public LyricsController(Application app)
        {
            this.app = app;
            status.Enabled = false;
            menu.Items.Add(status);
            menu.Items.Add(new Forms.ToolStripSeparator());
            menu.Items.Add("預覽三行歌詞（8 秒）", null, delegate
            {
                previewUntil = uptime.Elapsed + TimeSpan.FromSeconds(8);
                Draw();
            });
            var move = new Forms.ToolStripMenuItem("調整歌詞位置") { CheckOnClick = true };
            move.CheckedChanged += delegate { overlay.MoveMode = move.Checked; Draw(); };
            menu.Items.Add(move);
            menu.Items.Add("還原預設位置", null, delegate { overlay.ResetPosition(); });
            menu.Items.Add(new Forms.ToolStripSeparator());
            menu.Items.Add("結束", null, delegate { app.Shutdown(); });

            icon = Icon.ExtractAssociatedIcon(Assembly.GetExecutingAssembly().Location);
            tray.Icon = icon;
            tray.ContextMenuStrip = menu;
            SetStatus("等待 Spotify 桌面版播放");
            timer.Interval = TimeSpan.FromMilliseconds(300);
            timer.Tick += Poll;
        }

        public void Start()
        {
            overlay.Show();
            tray.Visible = true;
            Draw();
            timer.Start();
            Poll(null, EventArgs.Empty);
        }

        private async void Poll(object sender, EventArgs args)
        {
            if (reading || stopped) return;
            reading = true;
            try
            {
                PlaybackFrame sample = await playback.ReadAsync();
                if (stopped) return;
                Apply(sample);
                timer.Interval = TimeSpan.FromMilliseconds(sample == null ? 900 : 300);
            }
            catch (Exception ex)
            {
                if (stopped) return;
                Debug.WriteLine(ex);
                Apply(null);
                SetStatus("暫時無法讀取 Windows 播放狀態");
                timer.Interval = TimeSpan.FromSeconds(3);
            }
            finally
            {
                reading = false;
            }
        }

        private void Apply(PlaybackFrame sample)
        {
            frame = sample;
            var key = sample == null ? null : Tuple.Create(sample.Title, sample.Artist, sample.Album,
                (int)Math.Round(sample.Duration.TotalSeconds));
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

        private void Draw()
        {
            if (uptime.Elapsed < previewUntil)
            {
                overlay.SetLines("這是剛唱過的上一句", "現在唱到這一句", "接下來會唱下一句");
                return;
            }
            if (frame != null && frame.HasTimeline && lines != null && lines.Count > 0)
            {
                int index = FindCurrent(lines, frame.Position);
                overlay.SetLines(LineAt(index - 1), LineAt(index), LineAt(index + 1));
                if (!overlay.MoveMode || LineAt(index).Length > 0) return;
            }
            if (overlay.MoveMode)
                overlay.SetLines("", "拖曳這行字，調整歌詞位置", "");
            else if (frame == null && uptime.Elapsed.TotalSeconds < 5)
                overlay.SetLines("", "在 Spotify 桌面版播放一首歌", "");
            else
                overlay.SetLines("", "", "");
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

        private string LineAt(int index)
        {
            return index >= 0 && index < lines.Count ? lines[index].Text : "";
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
            timer.Stop();
            if (pending != null) pending.Cancel();
            tray.Visible = false;
            tray.Dispose();
            menu.Dispose();
            if (icon != null) icon.Dispose();
        }
    }
}
