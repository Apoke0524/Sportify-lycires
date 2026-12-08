using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using Forms = System.Windows.Forms;

namespace SportifyLyrics
{
    // A WPF AllowsTransparency window already owns a per-pixel surface. Give
    // the desktop compositor its own empty HWND, immediately below the lyrics.
    internal sealed class DragBackdrop : Forms.NativeWindow, IDisposable
    {
        private readonly IntPtr lyrics;
        private bool hasBounds;
        private Rect lastBounds;

        private DragBackdrop(IntPtr lyrics) { this.lyrics = lyrics; }

        internal static DragBackdrop TryShow(IntPtr lyrics, Int32Rect area)
        {
            if (SystemParameters.HighContrast) return null;
            var pane = new DragBackdrop(lyrics);
            try
            {
                if (!new Windows.UI.ViewManagement.UISettings().AdvancedEffectsEnabled) return null;
                pane.CreateHandle(new Forms.CreateParams {
                    Caption = "Spotify 歌詞背景",
                    Style = unchecked((int)0x88000000), // WS_POPUP | WS_DISABLED (visual only)
                    // LAYERED | NOREDIRECTIONBITMAP | NOACTIVATE | TOOLWINDOW | TRANSPARENT
                    ExStyle = 0x00080000 | 0x00200000 | 0x08000000 | 0x00000080 | 0x00000020
                });
                // A layered + transparent surface passes pointer events through
                // across process boundaries. Initialize alpha for live composition.
                if (SetLayeredWindowAttributes(pane.Handle, 0, 254, 2) &&
                    pane.EnableBlur() && pane.Follow(area)) return pane;
            }
            catch (Win32Exception) { }
            catch (COMException) { }
            catch (EntryPointNotFoundException) { }
            pane.Dispose();
            return null;
        }

        private bool EnableBlur()
        {
            // An inactive transient-window system backdrop resolves to a solid
            // material. Accent acrylic keeps sampling behind this no-activate HWND.
            var policy = new AccentPolicy { State = 4, Flags = 2, Tint = 0x35221D19 };
            int bytes = Marshal.SizeOf(typeof(AccentPolicy));
            var data = new AttributeData { Attribute = 19, Size = new IntPtr(bytes), Value = Marshal.AllocHGlobal(bytes) };
            try
            {
                Marshal.StructureToPtr(policy, data.Value, false);
                return SetWindowCompositionAttribute(Handle, ref data);
            }
            finally { Marshal.FreeHGlobal(data.Value); }
        }

        // An empty area covers the full HWND while dragging. Otherwise the area
        // is the fitted lyric rectangle in device pixels relative to the HWND.
        internal bool Follow(Int32Rect area)
        {
            Rect box;
            if (!GetWindowRect(lyrics, out box)) return false;
            if (!area.IsEmpty)
            {
                box.Left += area.X;
                box.Top += area.Y;
                box.Right = box.Left + area.Width;
                box.Bottom = box.Top + area.Height;
            }
            if (hasBounds && box.Left == lastBounds.Left && box.Top == lastBounds.Top &&
                box.Right == lastBounds.Right && box.Bottom == lastBounds.Bottom) return true;
            // Do not activate, or reorder the lyric window. Keep native pixel
            // coordinates so both surfaces track the same mixed-DPI bounds.
            if (!SetWindowPos(Handle, lyrics, box.Left, box.Top, box.Right - box.Left, box.Bottom - box.Top,
                0x0010 | 0x0040 | 0x0200)) return false;
            lastBounds = box;
            hasBounds = true;
            return true;
        }

        protected override void WndProc(ref Forms.Message message)
        {
            if (message.Msg == 0x0084) { message.Result = new IntPtr(-1); return; } // HTTRANSPARENT
            if (message.Msg == 0x0021) { message.Result = new IntPtr(3); return; } // MA_NOACTIVATE
            base.WndProc(ref message);
        }

        public void Dispose()
        {
            if (Handle != IntPtr.Zero) DestroyHandle();
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Rect { public int Left, Top, Right, Bottom; }
        [StructLayout(LayoutKind.Sequential)]
        private struct AccentPolicy { public int State, Flags; public uint Tint; public int Animation; }
        [StructLayout(LayoutKind.Sequential)]
        private struct AttributeData { public int Attribute; public IntPtr Value, Size; }

        [DllImport("user32.dll")]
        private static extern bool SetLayeredWindowAttributes(IntPtr window, uint key, byte alpha, uint flags);
        [DllImport("user32.dll")]
        private static extern bool SetWindowCompositionAttribute(IntPtr window, ref AttributeData data);
        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr window, out Rect rect);
        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
    }
}
