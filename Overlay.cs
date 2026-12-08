using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using Screen = System.Windows.Forms.Screen;

namespace SportifyLyrics
{
    public sealed class Overlay : Window
    {
        private const double NormalWidth = 860;
        private const double NormalHeight = 138;
        private const int GwlExStyle = -20;
        private const int WsExTransparent = 0x20;
        private const int WsExToolWindow = 0x80;
        private const int WsExNoActivate = 0x08000000;
        private const uint KeepZOrderAndFocus = 0x0004 | 0x0010;

        private readonly TextBlock[] lines = new TextBlock[3];
        private readonly string positionFile = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SportifyLyrics", "overlay-position.txt");
        private IntPtr hwnd;
        private bool moveMode;
        private string savedScreen;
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

            Grid stack = new Grid { Margin = new Thickness(12, 8, 12, 8) };
            for (int i = 0; i < lines.Length; i++)
            {
                bool current = i == 1;
                stack.RowDefinitions.Add(new RowDefinition {
                    Height = new GridLength(current ? 50 : 36, GridUnitType.Star)
                });
                lines[i] = new TextBlock {
                    FontFamily = new FontFamily("Segoe UI, Microsoft JhengHei UI, Microsoft JhengHei"),
                    FontSize = current ? 35 : 21,
                    FontWeight = current ? FontWeights.SemiBold : FontWeights.Normal,
                    Foreground = Brushes.White,
                    Opacity = current ? 1 : 0.90,
                    TextAlignment = TextAlignment.Center,
                    TextWrapping = TextWrapping.NoWrap,
                    Effect = new DropShadowEffect {
                        Color = Colors.Black, Opacity = 0.90,
                        BlurRadius = 4, ShadowDepth = 1.2, Direction = 270
                    }
                };
                Viewbox fit = new Viewbox {
                    Child = lines[i],
                    Stretch = Stretch.Uniform,
                    StretchDirection = StretchDirection.DownOnly,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
                Grid.SetRow(fit, i);
                stack.Children.Add(fit);
            }
            Content = stack;
            ReadPosition();
            SourceInitialized += delegate {
                hwnd = new WindowInteropHelper(this).Handle;
                HwndSource.FromHwnd(hwnd).AddHook(WindowMessage);
                ApplyMouseStyle();
            };
            Loaded += delegate { PlaceWindow(); };
            MouseLeftButtonDown += delegate(object sender, MouseButtonEventArgs e) {
                if (!moveMode || e.LeftButton != MouseButtonState.Pressed) return;
                e.Handled = true;
                DragMove();
                RememberPosition();
            };
        }

        public bool MoveMode
        {
            get { return moveMode; }
            set
            {
                moveMode = value;
                Cursor = value ? Cursors.SizeAll : null;
                ApplyMouseStyle();
            }
        }

        public void SetLines(string previous, string current, string next)
        {
            SetText(lines[0], previous);
            SetText(lines[1], current);
            SetText(lines[2], next);
        }

        private static void SetText(TextBlock line, string value)
        {
            string text = (value ?? "").Replace("\r\n", " ").Replace('\r', ' ').Replace('\n', ' ')
                .Replace('\u0085', ' ').Replace('\u2028', ' ').Replace('\u2029', ' ');
            if (line.Text != text) line.Text = text;
        }

        private void ApplyMouseStyle()
        {
            if (hwnd == IntPtr.Zero) return;
            int style = GetWindowLong(hwnd, GwlExStyle) | WsExToolWindow | WsExNoActivate;
            SetWindowLong(hwnd, GwlExStyle, moveMode ? style & ~WsExTransparent : style | WsExTransparent);
        }

        private IntPtr WindowMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (message == 0x0021) // WM_MOUSEACTIVATE
            {
                handled = true;
                return new IntPtr(3); // MA_NOACTIVATE
            }
            if (message == 0x007E || (message == 0x001A && wParam.ToInt64() == 0x002F))
                Dispatcher.BeginInvoke(new Action(PlaceWindow), DispatcherPriority.Background);
            return IntPtr.Zero;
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
            SetWindowPos(hwnd, IntPtr.Zero, area.Left + x, area.Top + y, width, height, KeepZOrderAndFocus);
        }

        private void RememberPosition()
        {
            NativeRect rect;
            if (!GetWindowRect(hwnd, out rect)) return;
            Screen screen = Screen.FromHandle(hwnd);
            var area = screen.WorkingArea;
            savedScreen = screen.DeviceName;
            horizontalFraction = Fraction(rect.Left - area.Left, area.Width - (rect.Right - rect.Left));
            verticalFraction = Fraction(rect.Top - area.Top, area.Height - (rect.Bottom - rect.Top));
            PlaceWindow();
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(positionFile));
                File.WriteAllLines(positionFile, new[] { savedScreen,
                    horizontalFraction.ToString("R", CultureInfo.InvariantCulture),
                    verticalFraction.ToString("R", CultureInfo.InvariantCulture) });
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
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
                if (parts.Length == 3 &&
                    double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out horizontalFraction) &&
                    double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out verticalFraction) &&
                    horizontalFraction >= 0 && horizontalFraction <= 1 && verticalFraction >= 0 && verticalFraction <= 1)
                    savedScreen = parts[0];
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
    }
}
