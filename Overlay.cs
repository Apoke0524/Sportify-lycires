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
        private const double NormalWidth = 500;
        private const double NormalHeight = 146;
        private const double SideMargin = 14;
        // Reserve two visual lines per cue. The singing position stays still
        // as a one-line lyric gives way to a two-line one.
        private const double WrappedHeight = 262;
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
        private double LayoutScale
        {
            get
            {
                if (stage.ActualHeight > 0 && stage.ActualHeight + 1 < ScaledHeight)
                    return stage.ActualHeight / WrappedHeight;
                return fontPercent / 100.0;
            }
        }
        private double RowSpacing { get { return 46.0 * LayoutScale; } }
        private double ScaledHeight { get { return WrappedHeight * fontPercent / 100; } }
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
        private readonly Grid stage = new Grid { Margin = new Thickness(SideMargin, 0, SideMargin, 0), ClipToBounds = true };
        private readonly Border dragFrame = new Border {
            Visibility = Visibility.Collapsed, IsHitTestVisible = false,
            BorderBrush = new SolidColorBrush(Color.FromArgb(175, 235, 242, 248)),
            BorderThickness = new Thickness(1), SnapsToDevicePixels = true
        };
        private DragBackdrop dragBackdrop;
        private bool darkText, glyphHalo, automaticHalo, hasSyncedLyrics, hasLyrics, dragging, closed;
        private int quietSamples;
        private BackgroundSampler backgroundSampler;
        private readonly DispatcherTimer backgroundTimer = new DispatcherTimer(DispatcherPriority.Background);
        private static readonly TimeSpan FirstSampleDelay = TimeSpan.FromMilliseconds(300);
        private static readonly TimeSpan SamplingInterval = TimeSpan.FromMilliseconds(1500);
        private static readonly SolidColorBrush DragTint = MakeTint(40);
        private static readonly SolidColorBrush FallbackTint = MakeTint(153);
        private static readonly Effect DarkShadow = MakeShadow(Colors.Black, 5.5, 1.6, 0.86);
        private static readonly Effect LightShadow = MakeShadow(Colors.White, 5.5, 1.6, 0.86);
        private Effect haloCore, haloEdge, haloFeather;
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
            slideEase.Freeze();
            // Cache each fitted lyric with its shadow. The slide scales the cached
            // surface instead of re-rasterizing text and blur on every animation frame.
            var bitmapCache = new BitmapCache();
            bitmapCache.Freeze();
            for (int i = 0; i < rows.Length; i++)
                rows[i] = new Caption(stage, font, bitmapCache, BaseFontSize * fontPercent / 100);
            for (int i = 0; i < rows.Length; i++)
                PlaceCaption(rows[i], i - 1);
            spare = new Caption(stage, font, bitmapCache, BaseFontSize * fontPercent / 100);
            spare.Visual.Opacity = 0;
            var surface = new Grid();
            surface.Children.Add(dragFrame);
            wheelTarget.RenderTransform = wheelTargetOffset;
            surface.Children.Add(wheelTarget);
            surface.Children.Add(stage);
            Content = surface;
            ReadPosition();
            stage.SizeChanged += delegate(object sender, SizeChangedEventArgs change) {
                if (change.WidthChanged || change.HeightChanged) ReflowCaptions();
            };
            backgroundTimer.Tick += SampleBackground;
            wheelGestureTimer.Tick += delegate { EndWheelGesture(); };
            SourceInitialized += delegate {
                hwnd = new WindowInteropHelper(this).Handle;
                HwndSource.FromHwnd(hwnd).AddHook(WindowMessage);
                ApplyMouseStyle();
            };
            Loaded += delegate { PlaceWindow(); UpdateBackgroundSampling(); };
            IsVisibleChanged += delegate {
                if (!IsVisible) EndDrag();
                UpdateBackgroundSampling();
            };
            Closed += delegate {
                closed = true;
                EndDrag();
                EndWheelGesture();
                UpdateBackgroundSampling();
            };
        }

        private static SolidColorBrush MakeTint(byte alpha)
        {
            var brush = new SolidColorBrush(Color.FromArgb(alpha, 20, 27, 35));
            brush.Freeze();
            return brush;
        }

        private static Effect MakeShadow(Color color, double radius, double depth, double opacity)
        {
            var effect = new DropShadowEffect {
                Color = color, Opacity = opacity, BlurRadius = radius,
                ShadowDepth = depth, Direction = 270, RenderingBias = RenderingBias.Performance
            };
            effect.Freeze();
            return effect;
        }

        public void ConfigureBackground(bool hasSyncedLyrics, bool enhanceBusyBackgrounds)
        {
            if (this.hasSyncedLyrics == hasSyncedLyrics && automaticHalo == enhanceBusyBackgrounds) return;
            this.hasSyncedLyrics = hasSyncedLyrics;
            automaticHalo = enhanceBusyBackgrounds;
            quietSamples = 0;
            if (!automaticHalo) SetAppearance(darkText, false);
            UpdateBackgroundSampling();
        }

        private void SetAppearance(bool useDarkText, bool useHalo)
        {
            if (darkText == useDarkText && glyphHalo == useHalo) return;
            if (darkText != useDarkText) haloCore = haloEdge = haloFeather = null;
            darkText = useDarkText;
            glyphHalo = useHalo;
            UpdateCaptionEffects();
        }

        private void UpdateCaptionEffects()
        {
            // The close pair outlines the edge of each stroke. The wider outer
            // shadow feathers that edge. All four rows share these frozen effects.
            if (glyphHalo && haloCore == null)
            {
                double scale = fontPercent / 100.0;
                Color outline = darkText ? Colors.White : Colors.Black;
                haloCore = MakeShadow(outline, 2.2 * scale, 0, 1);
                haloEdge = MakeShadow(outline, 4.4 * scale, 0, 1);
                haloFeather = MakeShadow(outline, 8 * scale, 0, 1);
            }
            Brush textColor = darkText ? Brushes.Black : Brushes.White;
            Effect shadow = darkText ? LightShadow : DarkShadow;
            Effect core = glyphHalo ? haloCore : shadow;
            Effect edge = glyphHalo ? haloEdge : null;
            Effect feather = glyphHalo ? haloFeather : null;
            foreach (var row in rows) row.SetAppearance(textColor, core, edge, feather);
            spare.SetAppearance(textColor, core, edge, feather);
            if (backgroundSampler != null) backgroundSampler.InvalidateMask();
        }

        private void UpdateBackgroundSampling()
        {
            if (hasSyncedLyrics && hasLyrics && IsVisible && IsLoaded && !dragging && !closed)
            {
                if (!backgroundTimer.IsEnabled)
                {
                    backgroundTimer.Interval = FirstSampleDelay;
                    backgroundTimer.Start();
                }
                return;
            }
            backgroundTimer.Stop();
            if (backgroundSampler != null)
            {
                backgroundSampler.Dispose();
                backgroundSampler = null;
            }
            quietSamples = 0;
            if (!hasSyncedLyrics || !hasLyrics) SetAppearance(false, false);
        }

        private void SampleBackground(object sender, EventArgs args)
        {
            backgroundTimer.Interval = SamplingInterval;
            if (transition != null || wheelGestureTimer.IsEnabled) return;
            var surface = (FrameworkElement)Content;
            var area = Rect.Empty;
            foreach (var row in rows)
            {
                if (String.IsNullOrWhiteSpace(row.Text.Text) || !row.Visual.IsArrangeValid) continue;
                area.Union(row.Visual.TransformToAncestor(surface).TransformBounds(new Rect(row.Visual.RenderSize)));
            }
            if (area.IsEmpty) return;
            double padding = 6 * fontPercent / 100.0;
            area.Inflate(padding, padding);
            area.Intersect(new Rect(surface.RenderSize));
            if (area.IsEmpty || area.Width <= 0 || area.Height <= 0) return;
            if (backgroundSampler == null) backgroundSampler = new BackgroundSampler();
            double score, lightBalance;
            if (!backgroundSampler.TryMeasure(surface, area, out score, out lightBalance))
            {
                quietSamples = 0;
                return;
            }

            ApplyBackgroundSample(score, lightBalance);
        }

        private void ApplyBackgroundSample(double score, double lightBalance)
        {
            // Keep the current color when a mixed backdrop has no clear majority.
            bool useDarkText = darkText ? lightBalance > -0.12 : lightBalance >= 0.12;
            quietSamples = glyphHalo && score <= 0.075 ? quietSamples + 1 : 0;
            bool useHalo = automaticHalo && (score >= 0.14 || (glyphHalo && quietSamples < 2));
            SetAppearance(useDarkText, useHalo);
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
            if (rows[0].Source == previous && rows[1].Source == current && rows[2].Source == next)
                return;

            hasLyrics = !String.IsNullOrWhiteSpace(previous) || !String.IsNullOrWhiteSpace(current) ||
                !String.IsNullOrWhiteSpace(next);
            if (backgroundSampler != null) backgroundSampler.InvalidateMask();
            bool forward = direction == 1 && rows[1].Source == previous && rows[2].Source == current;
            bool backward = direction == -1 && rows[0].Source == current && rows[1].Source == next;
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
                FitCaption(incoming, forward ? next : previous);
                incoming.StartY = CaptionY(direction) * 1.65;
                incoming.StartSize = SideScale;
                incoming.StartOpacity = 0;
                var story = new Storyboard();
                Timeline.SetDesiredFrameRate(story, 60);
                for (int i = 0; i < rows.Length; i++)
                    MoveCaption(story, rows[i], i - 1, rows[i] == incoming, false);
                MoveCaption(story, outgoing, -direction * 2, false, true);
                transition = story;
                story.Completed += delegate { if (transition == story) EndTransition(); };
                story.Begin(this, true);
            }
            else
            {
                FitCaption(rows[0], previous);
                FitCaption(rows[1], current);
                FitCaption(rows[2], next);
                for (int i = 0; i < rows.Length; i++) PlaceCaption(rows[i], i - 1);
            }
            UpdateBackgroundSampling();
        }

        private static string SingleLine(string value)
        {
            return (value ?? "").Replace("\r\n", " ").Replace('\r', ' ').Replace('\n', ' ')
                .Replace('\u0085', ' ').Replace('\u2028', ' ').Replace('\u2029', ' ');
        }

        private const double SideScale = 0.625;
        private void FitCaption(Caption caption, string value)
        {
            double width = stage.ActualWidth > 0 ? stage.ActualWidth : NormalWidth - 2 * SideMargin;
            caption.Fit(value, width, BaseFontSize * LayoutScale);
        }

        private void ReflowCaptions()
        {
            EndTransition();
            foreach (var row in rows) FitCaption(row, row.Source);
            for (int i = 0; i < rows.Length; i++) PlaceCaption(rows[i], i - 1);
            if (backgroundSampler != null) backgroundSampler.InvalidateMask();
        }

        private double CaptionY(int slot)
        {
            if (slot == 0) return 0;
            var neighbor = rows[slot < 0 ? 0 : 2];
            return slot * (RowSpacing + (rows[1].ExtraHeight + neighbor.ExtraHeight * SideScale) / 2);
        }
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
            caption.Offset.Y = CaptionY(slot);
            caption.Scale.ScaleX = caption.Scale.ScaleY = slot == 0 ? 1 : SideScale;
            caption.Visual.Opacity = Math.Abs(slot) > 1 ? 0 : slot == 0 ? 1 : 0.85;
        }

        private void MoveCaption(Storyboard story, Caption caption, int slot, bool entering, bool leaving)
        {
            PlaceCaption(caption, slot);
            AddMotion(story, caption.Visual, SlidePath, caption.StartY, CaptionY(slot));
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
            FitCaption(spare, "");
        }

        private sealed class Caption
        {
            public readonly TextBlock Text;
            private readonly Decorator edgeLayer, featherLayer;
            public readonly Viewbox Visual;
            public readonly ScaleTransform Scale = new ScaleTransform();
            public readonly TranslateTransform Offset = new TranslateTransform();
            public double StartY, StartSize, StartOpacity;
            public string Source { get; private set; }
            public double ExtraHeight { get; private set; }
            private double lastWidth = -1;
            private static readonly Size Unconstrained = new Size(double.PositiveInfinity, double.PositiveInfinity);

            public Caption(Grid stage, FontFamily font, BitmapCache cache, double fontSize)
            {
                Source = "";
                Text = new TextBlock {
                    FontFamily = font, FontSize = fontSize, FontWeight = FontWeights.Medium,
                    Foreground = Brushes.White, TextWrapping = TextWrapping.NoWrap,
                    TextAlignment = TextAlignment.Center, Effect = DarkShadow
                };
                edgeLayer = new Decorator { Child = Text };
                featherLayer = new Decorator { Child = edgeLayer };
                var transform = new TransformGroup();
                transform.Children.Add(Scale);
                transform.Children.Add(Offset);
                Visual = new Viewbox {
                    Child = featherLayer, Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                    RenderTransformOrigin = new Point(0.5, 0.5), RenderTransform = transform, CacheMode = cache
                };
                stage.Children.Add(Visual);
            }

            public void Fit(string source, double width, double fontSize)
            {
                if (source == Source && lastWidth == width && Text.FontSize == fontSize) return;
                Source = source;
                lastWidth = width;
                ExtraHeight = 0;
                Text.FontSize = fontSize;
                Text.Text = source;
                Text.TextWrapping = TextWrapping.NoWrap;
                Text.LineHeight = double.NaN;
                Text.LineStackingStrategy = LineStackingStrategy.MaxHeight;
                Text.MaxWidth = double.PositiveInfinity;
                Text.Measure(Unconstrained);
                Size single = Text.DesiredSize;
                if (single.Width <= width) return;

                // A source phrase space near the middle is often a better break
                // than an arbitrary legal CJK character boundary. Check its actual
                // rendered widths, since character counts differ across scripts.
                int space = -1;
                for (int i = 1; i < source.Length - 1; i++)
                    if (CanBreakAtSpace(source, i) &&
                        (space < 0 || Math.Abs(i - source.Length / 2) < Math.Abs(space - source.Length / 2)))
                        space = i;
                if (space >= 0)
                {
                    Text.Text = source.Substring(0, space) + "\n" + source.Substring(space + 1);
                    Text.Measure(Unconstrained);
                }
                if (space < 0 || Text.DesiredSize.Width > width || Text.DesiredSize.Width > single.Width * 0.66)
                {
                    // Find the narrowest balanced two-line layout with WPF's
                    // Unicode line breaker. The Viewbox fits exceptionally long
                    // cues only after the complete two-line block is laid out.
                    Text.Text = source;
                    Text.TextWrapping = TextWrapping.Wrap;
                    Text.LineHeight = single.Height;
                    Text.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
                    var formatter = new FormattedText(source, Text.Language.GetEquivalentCulture(), Text.FlowDirection,
                        new Typeface(Text.FontFamily, Text.FontStyle, Text.FontWeight, Text.FontStretch),
                        fontSize, Text.Foreground, VisualTreeHelper.GetDpi(Text).PixelsPerDip);
                    // Reserve the width of the longest unbreakable word in a
                    // phrase. A lone oversized token can still wrap at a glyph.
                    double lower = single.Width * 0.45, upper = Math.Ceiling(single.Width) + 1;
                    if (formatter.MinWidth < formatter.Width - 0.5)
                        lower = Math.Max(lower, Math.Min(upper, formatter.MinWidth + 1));
                    while (upper - lower > 0.5)
                    {
                        double middle = (lower + upper) / 2;
                        Text.MaxWidth = middle;
                        Text.Measure(Unconstrained);
                        if (Text.DesiredSize.Height <= 2 * single.Height + 0.5) upper = middle;
                        else lower = middle;
                    }
                    Text.MaxWidth = upper;
                    Text.Measure(Unconstrained);
                }
                double fit = Math.Min(1, width / Math.Max(1, Text.DesiredSize.Width));
                ExtraHeight = Math.Max(0, Text.DesiredSize.Height * fit - single.Height);
            }

            private static bool CanBreakAtSpace(string source, int index)
            {
                char space = source[index];
                if (space != ' ' && space != '\u3000' && space != '\t') return false;
                char next = source[index + 1];
                var before = char.GetUnicodeCategory(source, index - 1);
                var after = char.GetUnicodeCategory(source, index + 1);
                return before != UnicodeCategory.OpenPunctuation && before != UnicodeCategory.InitialQuotePunctuation &&
                    after != UnicodeCategory.ClosePunctuation && after != UnicodeCategory.FinalQuotePunctuation &&
                    ",.:;!?，。？！、：；".IndexOf(next) < 0;
            }

            public void SetAppearance(Brush textColor, Effect core, Effect edge, Effect feather)
            {
                Text.Foreground = textColor;
                Text.Effect = core;
                edgeLayer.Effect = edge;
                featherLayer.Effect = feather;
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
            if (message == 0x0231 && moveMode && !dragging && IsVisible) // WM_ENTERSIZEMOVE
            {
                dragging = true;
                UpdateBackgroundSampling();
                dragBackdrop = DragBackdrop.TryShow(hwnd);
                dragFrame.Background = dragBackdrop == null ? FallbackTint : DragTint;
                dragFrame.Visibility = Visibility.Visible;
            }
            if (message == 0x0047 && dragBackdrop != null) dragBackdrop.Follow(); // WM_WINDOWPOSCHANGED
            if (message == 0x02E0 && backgroundSampler != null) backgroundSampler.InvalidateMask(); // WM_DPICHANGED
            if (message == 0x0232) // WM_EXITSIZEMOVE
            {
                EndDrag();
                RememberPosition();
            }
            if (message == 0x001F || message == 0x0215) EndDrag(); // WM_CANCELMODE or WM_CAPTURECHANGED
            if (message == 0x0018 && wParam == IntPtr.Zero) EndDrag(); // hidden
            if (message == 0x007E || (message == 0x001A && wParam.ToInt64() == 0x002F))
                Dispatcher.BeginInvoke(new Action(PlaceWindow), DispatcherPriority.Background);
            return IntPtr.Zero;
        }

        private void EndDrag()
        {
            if (!dragging) return;
            dragging = false;
            dragFrame.Visibility = Visibility.Collapsed;
            if (dragBackdrop != null)
            {
                var pane = dragBackdrop;
                dragBackdrop = null;
                pane.Dispose();
            }
            UpdateBackgroundSampling();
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
            ReflowCaptions();
            haloCore = haloEdge = haloFeather = null;
            if (glyphHalo) UpdateCaptionEffects();
            Height = ScaledHeight;
            PlaceWindow();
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
            x = Math.Max(0, Math.Min(area.Width - width, x));
            y = Math.Max(0, Math.Min(area.Height - height, y));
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
