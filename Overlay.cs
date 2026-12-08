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
        private const double NormalWidth = 700;
        private const double NormalHeight = 146;
        private const int GwlExStyle = -20;
        private const int WsExTransparent = 0x20;
        private const int WsExToolWindow = 0x80;
        private const int WsExNoActivate = 0x08000000;
        private const uint KeepZOrderAndFocus = 0x0004 | 0x0010;

        private const int MinFontPercent = 75;
        private const int MaxFontPercent = 150;
        private const double BaseFontSize = 36;
        private int fontPercent = 100;
        private int wheelRemainder;
        private double RowSpacing { get { return 43.0 * fontPercent / 100; } }
        private double ScaledHeight { get { return NormalHeight * fontPercent / 100; } }
        private bool fontSizeChanged;
        private readonly TranslateTransform wheelTargetOffset = new TranslateTransform();
        private readonly Border wheelTarget = new Border {
            Width = 18, Height = 18, HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed,
            IsHitTestVisible = false, Background = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0))
        };
        private readonly DispatcherTimer wheelGestureTimer = new DispatcherTimer {
            Interval = TimeSpan.FromMilliseconds(650)
        };
        private const int TransitionMs = 240;
        private readonly Grid stage = new Grid { Margin = new Thickness(12, 0, 12, 0), ClipToBounds = true };
        private readonly Border dragFrame = new Border {
            Visibility = Visibility.Collapsed, IsHitTestVisible = false,
            BorderBrush = new SolidColorBrush(Color.FromArgb(175, 235, 242, 248)),
            BorderThickness = new Thickness(1), SnapsToDevicePixels = true
        };
        private DragBackdrop dragBackdrop;
        private bool localFrost, dragging, tintOnly;
        private Int32Rect backdropPixels;
        private Rect frostBounds = Rect.Empty, previousFrostBounds = Rect.Empty;
        private DispatcherOperation frostRefresh;
        private static readonly SolidColorBrush FrostTint = MakeTint(66);
        private static readonly SolidColorBrush DragTint = MakeTint(40);
        private static readonly SolidColorBrush FallbackTint = MakeTint(153);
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
            ReadFontScale();
            Width = NormalWidth;
            Height = ScaledHeight;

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
                rows[i] = new Caption(stage, font, shadow, bitmapCache, BaseFontSize * fontPercent / 100);
                PlaceCaption(rows[i], i - 1);
            }
            spare = new Caption(stage, font, shadow, bitmapCache, BaseFontSize * fontPercent / 100);
            spare.Visual.Opacity = 0;
            var surface = new Grid();
            surface.Children.Add(dragFrame);
            wheelTarget.RenderTransform = wheelTargetOffset;
            surface.Children.Add(wheelTarget);
            surface.Children.Add(stage);
            Content = surface;
            ReadPosition();
            wheelGestureTimer.Tick += delegate { EndWheelGesture(); };
            Closed += delegate { EndWheelGesture(); };
            SourceInitialized += delegate {
                hwnd = new WindowInteropHelper(this).Handle;
                HwndSource.FromHwnd(hwnd).AddHook(WindowMessage);
                ApplyMouseStyle();
            };
            Loaded += delegate { PlaceWindow(); };
            SizeChanged += delegate { QueueFrostRefresh(); };
            IsVisibleChanged += delegate { if (IsVisible) QueueFrostRefresh(); else HideBackdrop(); };
            Closed += delegate { HideBackdrop(); };
        }

        private static SolidColorBrush MakeTint(byte alpha)
        {
            var brush = new SolidColorBrush(Color.FromArgb(alpha, 20, 27, 35));
            brush.Freeze();
            return brush;
        }

        public bool LocalFrost
        {
            get { return localFrost; }
            set
            {
                if (localFrost == value) return;
                localFrost = value;
                previousFrostBounds = Rect.Empty;
                if (value) QueueFrostRefresh(); else RefreshFrost();
            }
        }

        public bool MoveMode
        {
            get { return moveMode; }
            set
            {
                moveMode = value;
                EndWheelGesture();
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
            previousFrostBounds = animate && localFrost ? frostBounds : Rect.Empty;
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
            QueueFrostRefresh();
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

        private void PlaceCaption(Caption caption, int slot)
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
            previousFrostBounds = Rect.Empty;
            QueueFrostRefresh();
        }

        private sealed class Caption
        {
            public readonly TextBlock Text;
            public readonly Viewbox Visual;
            public readonly ScaleTransform Scale = new ScaleTransform();
            public readonly TranslateTransform Offset = new TranslateTransform();
            public double StartY, StartSize, StartOpacity;

            public Caption(Grid stage, FontFamily font, Effect shadow, BitmapCache cache, double fontSize)
            {
                Text = new TextBlock {
                    FontFamily = font, FontSize = fontSize, FontWeight = FontWeights.Medium,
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
            if (message == 0x020A && moveMode) // WM_MOUSEWHEEL, including precision-wheel partial detents
            {
                long keysAndDelta = wParam.ToInt64();
                long coords = lParam.ToInt64();
                var point = new System.Drawing.Point(unchecked((short)coords), unchecked((short)(coords >> 16)));
                if ((keysAndDelta & 0x0008) != 0 && WindowFromPoint(point) == window) // MK_CONTROL
                {
                    KeepWheelTarget(point);
                    AdjustFont(unchecked((short)(keysAndDelta >> 16)));
                    handled = true;
                    return IntPtr.Zero;
                }
                EndWheelGesture();
            }
            // A layered HWND already passes pixels with zero alpha to the window below.
            // Let the native caption move loop drag the visible text across monitors.
            if (message == 0x0084) // WM_NCHITTEST
            {
                handled = true;
                if (!moveMode) return new IntPtr(-1); // HTTRANSPARENT
                return new IntPtr(GetAsyncKeyState(0x11) < 0 ? 1 : 2); // HTCLIENT for Ctrl+wheel, otherwise HTCAPTION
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
            if (message == 0x0231 && moveMode) // WM_ENTERSIZEMOVE
            {
                dragging = true;
                RefreshFrost();
            }
            if (message == 0x0047 && dragBackdrop != null) dragBackdrop.Follow(backdropPixels); // WM_WINDOWPOSCHANGED
            if (message == 0x02E0) QueueFrostRefresh(); // WM_DPICHANGED
            if (message == 0x0232) // WM_EXITSIZEMOVE
            {
                EndDrag();
                RememberPosition();
            }
            if (message == 0x001F || message == 0x0215) EndDrag(); // WM_CANCELMODE or WM_CAPTURECHANGED
            if (message == 0x0018 && wParam == IntPtr.Zero) { dragging = false; HideBackdrop(); } // hidden
            if (message == 0x007E || (message == 0x001A && wParam.ToInt64() == 0x002F))
                Dispatcher.BeginInvoke(new Action(PlaceWindow), DispatcherPriority.Background);
            return IntPtr.Zero;
        }

        private void EndDrag()
        {
            if (!dragging) return;
            dragging = false;
            RefreshFrost();
        }

        private void QueueFrostRefresh()
        {
            if (!localFrost || !IsVisible || frostRefresh != null) return;
            // Viewboxes have their new fitted sizes after the layout pass.
            frostRefresh = Dispatcher.BeginInvoke(new Action(delegate {
                frostRefresh = null;
                RefreshFrost();
            }), DispatcherPriority.Loaded);
        }

        private Rect LyricBounds()
        {
            Rect bounds = Rect.Empty;
            for (int i = 0; i < rows.Length; i++)
            {
                var row = rows[i];
                if (row.Text.Text.Length == 0 || row.Visual.ActualWidth <= 0) continue;
                double scale = i == 1 ? 1 : SideScale;
                double width = row.Visual.ActualWidth * scale;
                double height = row.Visual.ActualHeight * scale;
                double top = (ActualHeight - height) / 2 + (i - 1) * RowSpacing;
                bounds.Union(new Rect((ActualWidth - width) / 2, top, width, height));
            }
            if (bounds.IsEmpty) return bounds;
            bounds.Inflate(14, 5);
            bounds.Union(previousFrostBounds);
            bounds.Intersect(new Rect(0, 0, ActualWidth, ActualHeight));
            return bounds;
        }

        private void RefreshFrost()
        {
            if (hwnd == IntPtr.Zero || !IsVisible || (!dragging && !localFrost))
            {
                HideBackdrop();
                return;
            }
            Rect area = dragging ? new Rect(0, 0, ActualWidth, ActualHeight) : LyricBounds();
            if (area.IsEmpty || area.Width <= 0 || area.Height <= 0) { HideBackdrop(); return; }

            backdropPixels = Int32Rect.Empty;
            if (!dragging)
            {
                frostBounds = area;
                double dpi = GetDpiForWindow(hwnd) / 96.0;
                int x = (int)Math.Floor(area.Left * dpi), y = (int)Math.Floor(area.Top * dpi);
                backdropPixels = new Int32Rect(x, y, (int)Math.Ceiling(area.Right * dpi) - x,
                    (int)Math.Ceiling(area.Bottom * dpi) - y);
            }
            if (dragBackdrop == null && !tintOnly)
            {
                dragBackdrop = DragBackdrop.TryShow(hwnd, backdropPixels);
                tintOnly = dragBackdrop == null;
            }
            else if (dragBackdrop != null) dragBackdrop.Follow(backdropPixels);

            dragFrame.Margin = dragging ? new Thickness(0) : new Thickness(area.Left, area.Top,
                Math.Max(0, ActualWidth - area.Right), Math.Max(0, ActualHeight - area.Bottom));
            dragFrame.BorderThickness = new Thickness(dragging ? 1 : 0);
            dragFrame.Background = tintOnly ? FallbackTint : dragging ? DragTint : FrostTint;
            dragFrame.Visibility = Visibility.Visible;
        }

        private void HideBackdrop()
        {
            dragFrame.Visibility = Visibility.Collapsed;
            tintOnly = false;
            frostBounds = Rect.Empty;
            if (dragBackdrop == null) return;
            var pane = dragBackdrop;
            dragBackdrop = null;
            pane.Dispose();
        }

        private string FontScaleFile
        {
            get { return Path.Combine(Path.GetDirectoryName(positionFile), "font-scale.txt"); }
        }

        private void KeepWheelTarget(System.Drawing.Point point)
        {
            // A resized glyph can move out from underneath a stationary pointer.
            // One almost-clear patch keeps the rest of this wheel burst on our HWND.
            NativeRect rect;
            if (GetWindowRect(hwnd, out rect))
            {
                double dpi = GetDpiForWindow(hwnd) / 96.0;
                wheelTargetOffset.X = (point.X - (rect.Left + (rect.Right - rect.Left) / 2.0)) / dpi;
                wheelTargetOffset.Y = (point.Y - (rect.Top + (rect.Bottom - rect.Top) / 2.0)) / dpi;
                wheelTarget.Visibility = Visibility.Visible;
            }
            wheelGestureTimer.Stop();
            wheelGestureTimer.Start();
        }

        private void EndWheelGesture()
        {
            wheelGestureTimer.Stop();
            wheelRemainder = 0;
            wheelTarget.Visibility = Visibility.Collapsed;
            if (!fontSizeChanged) return;
            SaveFontScale();
            fontSizeChanged = false;
        }

        private void AdjustFont(int delta)
        {
            wheelRemainder += delta;
            int detents = wheelRemainder / 120;
            wheelRemainder %= 120;
            int next = Math.Max(MinFontPercent, Math.Min(MaxFontPercent, fontPercent + 5 * detents));
            if (next == fontPercent) return;
            fontPercent = next;
            EndTransition();
            double size = BaseFontSize * fontPercent / 100;
            for (int i = 0; i < rows.Length; i++)
            {
                rows[i].Text.FontSize = size;
                PlaceCaption(rows[i], i - 1);
            }
            spare.Text.FontSize = size;
            Height = ScaledHeight;
            PlaceWindow();
            QueueFrostRefresh();
            fontSizeChanged = true;
        }

        private void ReadFontScale()
        {
            try
            {
                int percent;
                if (File.Exists(FontScaleFile) && int.TryParse(File.ReadAllText(FontScaleFile),
                    NumberStyles.Integer, CultureInfo.InvariantCulture, out percent) &&
                    percent >= MinFontPercent && percent <= MaxFontPercent)
                    fontPercent = percent;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        private void SaveFontScale()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(positionFile));
                File.WriteAllText(FontScaleFile, fontPercent.ToString(CultureInfo.InvariantCulture));
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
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
            int baseHeight = Math.Max(1, Math.Min((int)Math.Round(NormalHeight * scale), area.Height));
            int height = Math.Max(1, Math.Min((int)Math.Round(ScaledHeight * scale), area.Height));
            int travelX = area.Width - width;
            int travelY = area.Height - baseHeight;
            int x = saved == null ? travelX / 2 : (int)Math.Round(travelX * horizontalFraction);
            int y = saved == null ? Math.Max(0, travelY - (int)Math.Round(64 * scale))
                                  : (int)Math.Round(travelY * verticalFraction);
            y += (baseHeight - height) / 2;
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
        private static extern IntPtr WindowFromPoint(System.Drawing.Point point);
        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int key);
        [DllImport("user32.dll")]
        private static extern IntPtr SetCursor(IntPtr cursor);
    }
}
