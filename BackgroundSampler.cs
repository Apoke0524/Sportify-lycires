using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace SportifyLyrics
{
    internal sealed class BackgroundSampler : IDisposable
    {
        private const int MaxColumns = 193, MaxRows = 79;
        private static readonly double[] LinearSrgb = MakeLinearSrgbTable();
        private readonly int[] colors = new int[MaxColumns * MaxRows];
        private readonly int[] silhouette = new int[MaxColumns * MaxRows];
        private readonly bool[] clear = new bool[MaxColumns * MaxRows];
        private const int TileColumns = 6, TileRows = 3;
        private readonly int[] tilePairs = new int[TileColumns * TileRows], tileEdges = new int[TileColumns * TileRows];
        private Rect maskArea = Rect.Empty;
        private int maskWidth, maskHeight;
        private IntPtr memoryDC, bitmap, previousBitmap, bits;

        public void InvalidateMask() { maskArea = Rect.Empty; }

        public bool TryMeasure(FrameworkElement surface, Rect area, out double score, out double lightBalance)
        {
            score = lightBalance = 0;
            if (surface == null || !surface.IsVisible || PresentationSource.FromVisual(surface) == null)
                return false;
            area.Intersect(new Rect(surface.RenderSize));
            if (area.IsEmpty || area.Width < 2 || area.Height < 2) return false;
            Point first = surface.PointToScreen(area.TopLeft), last = surface.PointToScreen(area.BottomRight);
            var region = new PixelRect {
                Left = (int)Math.Round(first.X), Top = (int)Math.Round(first.Y),
                Right = (int)Math.Round(last.X), Bottom = (int)Math.Round(last.Y)
            };
            // Ignore off-screen pixels, including gaps in a mixed-monitor layout.
            IntPtr monitor = MonitorFromRect(ref region, 0);
            var info = new MonitorInfo { Size = Marshal.SizeOf(typeof(MonitorInfo)) };
            if (monitor == IntPtr.Zero || !GetMonitorInfo(monitor, ref info)) return false;
            region.Left = Math.Max(region.Left, info.Monitor.Left);
            region.Top = Math.Max(region.Top, info.Monitor.Top);
            region.Right = Math.Min(region.Right, info.Monitor.Right);
            region.Bottom = Math.Min(region.Bottom, info.Monitor.Bottom);
            if (region.Right <= region.Left || region.Bottom <= region.Top) return false;
            area = new Rect(surface.PointFromScreen(new Point(region.Left, region.Top)),
                surface.PointFromScreen(new Point(region.Right, region.Bottom)));
            int width = Math.Min(MaxColumns, Math.Max(4, (int)Math.Ceiling(area.Width / 2.2)));
            int height = Math.Min(MaxRows, Math.Max(4, (int)Math.Ceiling(area.Height / 2.2)));
            if (area != maskArea || width != maskWidth || height != maskHeight)
            {
                try { BuildMask(surface, area, width, height); }
                // WPF can lose its composition target during a display change.
                catch (COMException) { InvalidateMask(); return false; }
            }

            IntPtr desktop = GetDC(IntPtr.Zero);
            if (desktop == IntPtr.Zero) return false;
            try
            {
                return ReadRegion(desktop, region, width, height, out score, out lightBalance);
            }
            finally { ReleaseDC(IntPtr.Zero, desktop); }
        }

        private bool ReadRegion(IntPtr source, PixelRect region, int width, int height, out double score,
            out double lightBalance)
        {
            score = lightBalance = 0;
            // CAPTUREBLT keeps other apps' layered content. The separately drawn
            // alpha mask excludes only our lyrics, including their halo.
            if (!EnsureBuffer(source) || !StretchBlt(memoryDC, 0, 0, width, height,
                source, region.Left, region.Top, region.Right - region.Left, region.Bottom - region.Top,
                0x40CC0020) || !GdiFlush()) return false;
            Marshal.Copy(bits, colors, 0, MaxColumns * height);
            return Measure(width, height, out score, out lightBalance);
        }

        private void BuildMask(FrameworkElement surface, Rect area, int width, int height)
        {
            // Exclude visible strokes and shadows, and keep one extra cell around
            // opaque ink to allow for antialiasing and DPI/pixel rounding.
            var visual = new DrawingVisual();
            using (var drawing = visual.RenderOpen())
            {
                var brush = new VisualBrush(surface) { ViewboxUnits = BrushMappingMode.Absolute,
                    Viewbox = area, Stretch = Stretch.Fill };
                drawing.DrawRectangle(brush, null, new Rect(0, 0, width, height));
            }
            var mask = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            mask.Render(visual);
            mask.CopyPixels(silhouette, width * 4, 0);
            for (int y = 0; y < height; y++)
                for (int x = 0; x < width; x++)
                {
                    bool transparent = (uint)silhouette[y * width + x] >> 24 <= 8;
                    for (int j = Math.Max(0, y - 1); transparent && j <= Math.Min(height - 1, y + 1); j++)
                        for (int i = Math.Max(0, x - 1); i <= Math.Min(width - 1, x + 1); i++)
                            if ((uint)silhouette[j * width + i] >> 24 > 160) { transparent = false; break; }
                    clear[y * width + x] = transparent;
                }
            maskArea = area;
            maskWidth = width;
            maskHeight = height;
        }

        private bool Measure(int width, int height, out double score, out double lightBalance)
        {
            Array.Clear(tilePairs, 0, tilePairs.Length);
            Array.Clear(tileEdges, 0, tileEdges.Length);
            int pairs = 0, edges = 0;
            int samples = 0, light = 0, dark = 0;
            for (int y = 0; y < height; y++)
                for (int x = 0; x < width; x++)
                {
                    int index = y * width + x;
                    if (!clear[index]) continue;
                    int pixel = y * MaxColumns + x;
                    int color = colors[pixel];
                    double luminance = 0.2126 * LinearSrgb[(color >> 16) & 255] +
                        0.7152 * LinearSrgb[(color >> 8) & 255] + 0.0722 * LinearSrgb[color & 255];
                    // Black and white have equal contrast at about 0.18.
                    // Midtones near that crossover don't vote for either color.
                    if (luminance >= 0.20) light++;
                    else if (luminance <= 0.16) dark++;
                    samples++;
                    int neighbors = 0, changes = 0;
                    if (x > 0 && clear[index - 1])
                    {
                        neighbors++;
                        if (Edge(colors[pixel], colors[pixel - 1])) changes++;
                    }
                    if (y > 0 && clear[index - width])
                    {
                        neighbors++;
                        if (Edge(colors[pixel], colors[pixel - MaxColumns])) changes++;
                    }
                    int tile = (y * TileRows / height) * TileColumns + x * TileColumns / width;
                    tilePairs[tile] += neighbors;
                    tileEdges[tile] += changes;
                    pairs += neighbors;
                    edges += changes;
                }
            score = pairs == 0 ? 0 : (double)edges / pairs;
            lightBalance = samples == 0 ? 0 : (double)(light - dark) / samples;
            // A patch of busy text under one part of the current lyric can
            // disappear in the overall average. Require enough local evidence.
            for (int i = 0; i < tilePairs.Length; i++)
                if (tilePairs[i] >= 48)
                    score = Math.Max(score, 0.84 * tileEdges[i] / tilePairs[i]);
            return pairs >= 24;
        }

        private static double[] MakeLinearSrgbTable()
        {
            var table = new double[256];
            for (int i = 0; i < table.Length; i++)
            {
                double channel = i / 255.0;
                table[i] = channel <= 0.04045 ? channel / 12.92 : Math.Pow((channel + 0.055) / 1.055, 2.4);
            }
            return table;
        }

        private static bool Edge(int a, int b)
        {
            int red = ((a >> 16) & 255) - ((b >> 16) & 255);
            int green = ((a >> 8) & 255) - ((b >> 8) & 255);
            int blue = (a & 255) - (b & 255);
            // Luma catches fine type; per-channel contrast catches similarly
            // bright adjacent colors. A smooth gradient yields few local edges.
            return Math.Abs(54 * red + 183 * green + 19 * blue) >= 26 * 256 ||
                Math.Abs(red) >= 64 || Math.Abs(green) >= 64 || Math.Abs(blue) >= 64;
        }

        private bool EnsureBuffer(IntPtr desktop)
        {
            if (bits != IntPtr.Zero) return true;
            memoryDC = CreateCompatibleDC(desktop);
            if (memoryDC == IntPtr.Zero) return false;
            var header = new BitmapInfo { HeaderSize = 40, Width = MaxColumns,
                Height = -MaxRows, Planes = 1, BitCount = 32 };
            bitmap = CreateDIBSection(desktop, ref header, 0, out bits, IntPtr.Zero, 0);
            if (bitmap != IntPtr.Zero && bits != IntPtr.Zero)
            {
                previousBitmap = SelectObject(memoryDC, bitmap);
                // Nearest-pixel sampling preserves fine text that box averaging
                // can reduce to the same shade as a plain surface.
                if (previousBitmap != IntPtr.Zero && previousBitmap != new IntPtr(-1) &&
                    SetStretchBltMode(memoryDC, 3) != 0) return true;
            }
            Dispose();
            return false;
        }

        public void Dispose()
        {
            if (previousBitmap != IntPtr.Zero && previousBitmap != new IntPtr(-1))
                SelectObject(memoryDC, previousBitmap);
            if (bitmap != IntPtr.Zero) DeleteObject(bitmap);
            if (memoryDC != IntPtr.Zero) DeleteDC(memoryDC);
            bits = bitmap = previousBitmap = memoryDC = IntPtr.Zero;
            InvalidateMask();
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PixelRect { public int Left, Top, Right, Bottom; }
        [StructLayout(LayoutKind.Sequential)]
        private struct MonitorInfo { public int Size; public PixelRect Monitor, Work; public int Flags; }
        [StructLayout(LayoutKind.Sequential)]
        private struct BitmapInfo
        {
            public int HeaderSize, Width, Height;
            public ushort Planes, BitCount;
            public int Compression, SizeImage, XPelsPerMeter, YPelsPerMeter, ColorsUsed, ColorsImportant;
            public int ColorTable;
        }

        [DllImport("user32.dll")] private static extern IntPtr MonitorFromRect(ref PixelRect rect, int flags);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
        [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr window);
        [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr window, IntPtr dc);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateDIBSection(IntPtr dc, ref BitmapInfo info, uint usage,
            out IntPtr bits, IntPtr section, uint offset);
        [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr resource);
        [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr resource);
        [DllImport("gdi32.dll")] private static extern int SetStretchBltMode(IntPtr dc, int mode);
        [DllImport("gdi32.dll")] private static extern bool StretchBlt(IntPtr dest, int x, int y, int width, int height,
            IntPtr source, int sourceX, int sourceY, int sourceWidth, int sourceHeight, uint operation);
        [DllImport("gdi32.dll")] private static extern bool GdiFlush();
    }
}
