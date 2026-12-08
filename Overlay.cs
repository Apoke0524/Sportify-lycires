using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using Screen = System.Windows.Forms.Screen;

namespace SportifyLyrics
{
    public sealed class Overlay : Window
    {
        private const double NormalWidth = 860;
        private const double NormalHeight = 146;
        private const int GwlExStyle = -20;
        private const int WsExTransparent = 0x20;
        private const int WsExToolWindow = 0x80;
        private const int WsExNoActivate = 0x08000000;
        private const uint KeepZOrderAndFocus = 0x0004 | 0x0010;

        private const double RowSpacing = 43;
        private const int TransitionMs = 240;
        private readonly Grid stage = new Grid { Margin = new Thickness(12, 0, 12, 0), ClipToBounds = true };
        private readonly Border dragFrame = new Border {
            Visibility = Visibility.Collapsed, IsHitTestVisible = false,
            BorderBrush = new SolidColorBrush(Color.FromArgb(175, 235, 242, 248)),
            BorderThickness = new Thickness(1), SnapsToDevicePixels = true
        };
        private DragBackdrop dragBackdrop;
        private readonly Caption[] rows = new Caption[3];
        private Caption spare;
        private Storyboard transition;
        private readonly CubicEase slideEase = new CubicEase { EasingMode = EasingMode.EaseOut };
        private readonly string positionFile = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SportifyLyrics", "overlay-position.txt");
        private IntPtr hwnd;
        private bool moveMode = true;
        private string savedScreen;
        private bool savedCenter;
        private double horizontalFraction;
        private double verticalFraction;

        public Overlay()
        {
            Title = "Spotify 歌詞";
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            ShowInTaskbar = false;
            ShowActivated = false;
            Focusable = false;
            Topmost = true;
            WindowStartupLocation = WindowStartupLocation.Manual;
            Width = NormalWidth;
            Height = NormalHeight;

            Language = System.Windows.Markup.XmlLanguage.GetLanguage("zh-TW");
            var font = new FontFamily("Noto Sans TC, Microsoft JhengHei UI, Microsoft JhengHei, Segoe UI");
            var shadow = new DropShadowEffect {
                Color = Colors.Black, Opacity = 0.86, BlurRadius = 5.5,
                ShadowDepth = 1.6, Direction = 270, RenderingBias = RenderingBias.Performance
            };
            shadow.Freeze();
            slideEase.Freeze();
            // Cache each fitted lyric with its shadow. The slide scales the cached
            // surface instead of re-rasterizing text and blur on every animation frame.
            var bitmapCache = new BitmapCache();
            bitmapCache.Freeze();
            for (int i = 0; i < rows.Length; i++)
            {
                rows[i] = new Caption(stage, font, shadow, bitmapCache);
                PlaceCaption(rows[i], i - 1);
            }
            spare = new Caption(stage, font, shadow, bitmapCache);
            spare.Visual.Opacity = 0;
            var surface = new Grid();
            surface.Children.Add(dragFrame);
            surface.Children.Add(stage);
            Content = surface;
            ReadPosition();
            SourceInitialized += delegate {
                hwnd = new WindowInteropHelper(this).Handle;
                HwndSource.FromHwnd(hwnd).AddHook(WindowMessage);
                ApplyMouseStyle();
            };
            Loaded += delegate { PlaceWindow(); };
            Closed += delegate { EndDrag(); };
        }

        public bool MoveMode
        {
            get { return moveMode; }
            set
            {
                moveMode = value;
                if (!value) EndDrag();
                ApplyMouseStyle();
            }
        }

        public void SetLines(string previous, string current, string next)
        {
            SetLines(previous, current, next, 0);
        }

        public void SetLines(string previous, string current, string next, int direction)
        {
            previous = SingleLine(previous);
            current = SingleLine(current);
            next = SingleLine(next);
            if (rows[0].Text.Text == previous && rows[1].Text.Text == current && rows[2].Text.Text == next)
                return;

            bool forward = direction == 1 && rows[1].Text.Text == previous && rows[2].Text.Text == current;
            bool backward = direction == -1 && rows[0].Text.Text == current && rows[1].Text.Text == next;
            bool animate = (forward || backward) && IsVisible && SystemParameters.ClientAreaAnimation;
            if (animate)
                foreach (var row in rows) row.Capture();
            EndTransition();
            if (animate)
            {
                // Move the two shared captions themselves, so their baselines and sizes
                // remain continuous even if a second cue arrives during a transition.
                Caption outgoing = rows[forward ? 0 : 2];
                if (forward) { rows[0] = rows[1]; rows[1] = rows[2]; rows[2] = spare; }
                else { rows[2] = rows[1]; rows[1] = rows[0]; rows[0] = spare; }
                Caption incoming = spare;
                spare = outgoing;
                incoming.StartY = direction * RowSpacing * 1.65;
                incoming.StartSize = SideScale;
                incoming.StartOpacity = 0;
                incoming.Text.Text = forward ? next : previous;
                var story = new Storyboard();
                Timeline.SetDesiredFrameRate(story, 40);
                for (int i = 0; i < rows.Length; i++)
                    MoveCaption(story, rows[i], i - 1, rows[i] == incoming, false);
                MoveCaption(story, outgoing, -direction * 2, false, true);
                transition = story;
                story.Completed += delegate { if (transition == story) EndTransition(); };
                story.Begin(this, true);
            }
            else
            {
                rows[0].Text.Text = previous;
                rows[1].Text.Text = current;
                rows[2].Text.Text = next;
                for (int i = 0; i < rows.Length; i++) PlaceCaption(rows[i], i - 1);
            }
        }

        private static string SingleLine(string value)
        {
            return (value ?? "").Replace("\r\n", " ").Replace('\r', ' ').Replace('\n', ' ')
                .Replace('\u0085', ' ').Replace('\u2028', ' ').Replace('\u2029', ' ');
        }

        private const double SideScale = 0.625;
        // Target the element's transform path. A storyboard clones a Freezable used
        // directly as its target, which would animate a detached transform.
        private static readonly PropertyPath SlidePath = new PropertyPath("(0).(1)[1].(2)",
            UIElement.RenderTransformProperty, TransformGroup.ChildrenProperty, TranslateTransform.YProperty);
        private static readonly PropertyPath WidthPath = new PropertyPath("(0).(1)[0].(2)",
            UIElement.RenderTransformProperty, TransformGroup.ChildrenProperty, ScaleTransform.ScaleXProperty);
        private static readonly PropertyPath HeightPath = new PropertyPath("(0).(1)[0].(2)",
            UIElement.RenderTransformProperty, TransformGroup.ChildrenProperty, ScaleTransform.ScaleYProperty);
        private static readonly PropertyPath OpacityPath = new PropertyPath(UIElement.OpacityProperty);

        private static void PlaceCaption(Caption caption, int slot)
        {
            caption.Offset.Y = slot * RowSpacing;
            caption.Scale.ScaleX = caption.Scale.ScaleY = slot == 0 ? 1 : SideScale;
            caption.Visual.Opacity = Math.Abs(slot) > 1 ? 0 : slot == 0 ? 1 : 0.85;
        }

        private void MoveCaption(Storyboard story, Caption caption, int slot, bool entering, bool leaving)
        {
            PlaceCaption(caption, slot);
            AddMotion(story, caption.Visual, SlidePath, caption.StartY, slot * RowSpacing);
            AddMotion(story, caption.Visual, WidthPath, caption.StartSize, slot == 0 ? 1 : SideScale);
            AddMotion(story, caption.Visual, HeightPath, caption.StartSize, slot == 0 ? 1 : SideScale);
            // The departing edge fades out before the arriving edge appears. Only three lines are visible.
            var fade = new DoubleAnimationUsingKeyFrames();
            fade.KeyFrames.Add(new DiscreteDoubleKeyFrame(caption.StartOpacity, TimeSpan.Zero));
            if (entering) fade.KeyFrames.Add(new DiscreteDoubleKeyFrame(0, TimeSpan.FromMilliseconds(TransitionMs / 2)));
            fade.KeyFrames.Add(new LinearDoubleKeyFrame((double)caption.Visual.GetAnimationBaseValue(UIElement.OpacityProperty),
                TimeSpan.FromMilliseconds(leaving ? TransitionMs / 2 : TransitionMs)));
            Target(story, fade, caption.Visual, OpacityPath);
        }

        private void AddMotion(Storyboard story, Viewbox target, PropertyPath path, double from, double to)
        {
            if (from == to) return;
            Target(story, new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(TransitionMs)) {
                EasingFunction = slideEase
            }, target, path);
        }

        private static void Target(Storyboard story, AnimationTimeline animation, Viewbox target, PropertyPath path)
        {
            Storyboard.SetTarget(animation, target);
            Storyboard.SetTargetProperty(animation, path);
            story.Children.Add(animation);
        }

        private void EndTransition()
        {
            if (transition == null) return;
            transition.Remove(this);
            transition = null;
            spare.Visual.Opacity = 0;
            spare.Text.Text = "";
        }

        private sealed class Caption
        {
            public readonly TextBlock Text;
            public readonly Viewbox Visual;
            public readonly ScaleTransform Scale = new ScaleTransform();
            public readonly TranslateTransform Offset = new TranslateTransform();
            public double StartY, StartSize, StartOpacity;

            public Caption(Grid stage, FontFamily font, Effect shadow, BitmapCache cache)
            {
                Text = new TextBlock {
                    FontFamily = font, FontSize = 36, FontWeight = FontWeights.Medium,
                    Foreground = Brushes.White, TextWrapping = TextWrapping.NoWrap,
                    TextAlignment = TextAlignment.Center, Effect = shadow
                };
                var transform = new TransformGroup();
                transform.Children.Add(Scale);
                transform.Children.Add(Offset);
                Visual = new Viewbox {
                    Child = Text, Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                    RenderTransformOrigin = new Point(0.5, 0.5), RenderTransform = transform, CacheMode = cache
                };
                stage.Children.Add(Visual);
            }

            public void Capture()
            {
                StartY = Offset.Y;
                StartSize = Scale.ScaleX;
                StartOpacity = Visual.Opacity;
            }
        }

        private void ApplyMouseStyle()
        {
            if (hwnd == IntPtr.Zero) return;
            int style = GetWindowLong(hwnd, GwlExStyle) | WsExToolWindow | WsExNoActivate;
            SetWindowLong(hwnd, GwlExStyle, moveMode ? style & ~WsExTransparent : style | WsExTransparent);
        }

        private IntPtr WindowMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            // A layered HWND already passes pixels with zero alpha to the window below.
            // Let the native caption move loop drag the visible text across monitors.
            if (message == 0x0084) // WM_NCHITTEST
            {
                handled = true;
                return new IntPtr(moveMode ? 2 : -1); // HTCAPTION / HTTRANSPARENT
            }
            if (message == 0x0020 && moveMode && (lParam.ToInt64() & 0xffff) == 2) // WM_SETCURSOR
            {
                SetCursor(System.Windows.Forms.Cursors.SizeAll.Handle);
                handled = true;
                return new IntPtr(1);
            }
            if (message == 0x0021) // WM_MOUSEACTIVATE
            {
                handled = true;
                return new IntPtr(3); // MA_NOACTIVATE
            }
            if (message == 0x0231 && moveMode && dragFrame.Visibility != Visibility.Visible) // WM_ENTERSIZEMOVE
            {
                dragBackdrop = DragBackdrop.TryShow(hwnd);
                dragFrame.Background = new SolidColorBrush(Color.FromArgb(
                    (byte)(dragBackdrop == null ? 126 : 40), 20, 27, 35));
                dragFrame.Visibility = Visibility.Visible;
            }
            if (message == 0x0047 && dragBackdrop != null) dragBackdrop.Follow(); // WM_WINDOWPOSCHANGED
            if (message == 0x0232) // WM_EXITSIZEMOVE
            {
                EndDrag();
                RememberPosition();
            }
            if (message == 0x001F || message == 0x0215 || (message == 0x0018 && wParam == IntPtr.Zero))
                EndDrag(); // WM_CANCELMODE, WM_CAPTURECHANGED or hidden
            if (message == 0x007E || (message == 0x001A && wParam.ToInt64() == 0x002F))
                Dispatcher.BeginInvoke(new Action(PlaceWindow), DispatcherPriority.Background);
            return IntPtr.Zero;
        }

        private void EndDrag()
        {
            dragFrame.Visibility = Visibility.Collapsed;
            if (dragBackdrop == null) return;
            var pane = dragBackdrop;
            dragBackdrop = null;
            pane.Dispose();
        }

        private void PlaceWindow()
        {
            if (hwnd == IntPtr.Zero || !IsLoaded) return;
            Screen saved = Screen.AllScreens.FirstOrDefault(s => s.DeviceName == savedScreen);
            Screen screen = saved ?? Screen.PrimaryScreen;
            var area = screen.WorkingArea;
            if (area.Width <= 0 || area.Height <= 0) return;

            // GetDpiForWindow follows the window to its target monitor before sizing.
            if (Screen.FromHandle(hwnd).DeviceName != screen.DeviceName)
                SetWindowPos(hwnd, IntPtr.Zero, area.Left, area.Top, 0, 0, KeepZOrderAndFocus | 0x0001);
            double scale = Math.Max(1U, GetDpiForWindow(hwnd)) / 96.0;
            int width = Math.Max(1, Math.Min((int)Math.Round(NormalWidth * scale), area.Width));
            int height = Math.Max(1, Math.Min((int)Math.Round(NormalHeight * scale), area.Height));
            int travelX = area.Width - width;
            int travelY = area.Height - height;
            int x = saved == null ? travelX / 2 : (int)Math.Round(travelX * horizontalFraction);
            int y = saved == null ? Math.Max(0, travelY - (int)Math.Round(64 * scale))
                                  : (int)Math.Round(travelY * verticalFraction);
            if (saved != null && savedCenter)
            {
                int padX = AnchorMargin(area.Width, 32, scale);
                int padY = AnchorMargin(area.Height, 16, scale);
                x = padX + (int)Math.Round((area.Width - 2 * padX) * horizontalFraction) - width / 2;
                y = padY + (int)Math.Round((area.Height - 2 * padY) * verticalFraction) - height / 2;
            }
            SetWindowPos(hwnd, IntPtr.Zero, area.Left + x, area.Top + y, width, height, KeepZOrderAndFocus);
        }

        private void RememberPosition()
        {
            NativeRect rect;
            if (!GetWindowRect(hwnd, out rect)) return;
            var center = new System.Drawing.Point(rect.Left + (rect.Right - rect.Left) / 2, rect.Top + (rect.Bottom - rect.Top) / 2);
            Screen screen = Screen.FromPoint(center);
            var area = screen.WorkingArea;
            double scale = GetDpiForWindow(hwnd) / 96.0;
            int padX = AnchorMargin(area.Width, 32, scale);
            int padY = AnchorMargin(area.Height, 16, scale);
            savedScreen = screen.DeviceName;
            savedCenter = true;
            horizontalFraction = Fraction(center.X - area.Left - padX, area.Width - 2 * padX);
            verticalFraction = Fraction(center.Y - area.Top - padY, area.Height - 2 * padY);
            PlaceWindow();
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(positionFile));
                File.WriteAllLines(positionFile, new[] { savedScreen,
                    horizontalFraction.ToString("R", CultureInfo.InvariantCulture),
                    verticalFraction.ToString("R", CultureInfo.InvariantCulture), "center-v2" });
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        private static int AnchorMargin(int extent, int dips, double scale)
        {
            return Math.Min(extent / 2, (int)Math.Round(dips * scale));
        }

        private static double Fraction(int offset, int travel)
        {
            return travel <= 0 ? 0 : Math.Max(0, Math.Min(1, (double)offset / travel));
        }

        private void ReadPosition()
        {
            try
            {
                if (!File.Exists(positionFile)) return;
                string[] parts = File.ReadAllLines(positionFile);
                if ((parts.Length == 3 || parts.Length == 4 && parts[3] == "center-v2") &&
                    double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out horizontalFraction) &&
                    double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out verticalFraction) &&
                    horizontalFraction >= 0 && horizontalFraction <= 1 && verticalFraction >= 0 && verticalFraction <= 1)
                {
                    savedScreen = parts[0];
                    savedCenter = parts.Length == 4;
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        public void ResetPosition()
        {
            savedScreen = null;
            PlaceWindow();
            try { File.Delete(positionFile); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeRect { public int Left, Top, Right, Bottom; }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowLong(IntPtr window, int index);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int SetWindowLong(IntPtr window, int index, int style);
        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr window, IntPtr insertAfter, int x, int y, int width, int height, uint flags);
        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr window, out NativeRect rect);
        [DllImport("user32.dll")]
        private static extern uint GetDpiForWindow(IntPtr window);
        [DllImport("user32.dll")]
        private static extern IntPtr SetCursor(IntPtr cursor);
    }
}
