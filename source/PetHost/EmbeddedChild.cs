using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace TiaAssistant.AddIn
{
    // Only change the helper's own HWND. The Portal window is never subclassed.
    internal static class EmbeddedChild
    {
        private const int Style = -16, Child = 0x40000000, Popup = unchecked((int)0x80000000);
        [DllImport("user32.dll", EntryPoint="GetWindowLongW")]
        private static extern int GetStyle(IntPtr h, int index);
        [DllImport("user32.dll", EntryPoint="SetWindowLongW", SetLastError=true)]
        private static extern int SetStyle(IntPtr h, int index, int value);
        [DllImport("user32.dll", SetLastError=true)]
        private static extern IntPtr SetParent(IntPtr h, IntPtr parent);
        [DllImport("user32.dll")]
        private static extern IntPtr GetParent(IntPtr h);
        [DllImport("user32.dll", SetLastError=true)]
        private static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int w, int height, uint flags);
        [StructLayout(LayoutKind.Sequential)]
        private struct Rect { public int X,Y,Right,Bottom; }
        [DllImport("user32.dll")]
        private static extern bool GetClientRect(IntPtr h, out Rect r);
        private static IntPtr Handle(Window w) => new WindowInteropHelper(w).Handle;

        internal static bool Valid(IntPtr h, IntPtr parent) =>
            parent != IntPtr.Zero && GetParent(h) == parent && (GetStyle(h, Style) & (Child | Popup)) == Child;

        internal static void Check(Window w, IntPtr parent)
        {
            if (!Valid(Handle(w), parent)) throw new InvalidOperationException("子窗口校验失败");
            AppLog.Info(w.GetType().Name + " WS_CHILD parent=" + parent + " hwnd=" + Handle(w));
        }

        internal static void Attach(Window w, IntPtr parent)
        {
            if (parent == IntPtr.Zero) throw new ArgumentException(nameof(parent));
            w.ShowActivated = false;
            var h = new WindowInteropHelper(w).EnsureHandle();
            var style = GetStyle(h, Style);
            SetStyle(h, Style, (style & ~Popup) | Child | 0x04000000);
            SetParent(h, parent);
            int error = Marshal.GetLastWin32Error();
            if (!Valid(h, parent)) throw new Win32Exception(error, "无法嵌入博途 " + error);
            if (!SetWindowPos(h, IntPtr.Zero, 0,0,0,0, 0x33)) throw new Win32Exception();
        }

        internal static void Raise(Window w) => SetWindowPos(Handle(w), IntPtr.Zero,0,0,0,0,0x13);

        [DllImport("user32.dll")]
        private static extern IntPtr GetWindow(IntPtr hwnd, uint command);
        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hwnd);
        [DllImport("user32.dll")]
        private static extern bool IsWindowEnabled(IntPtr hwnd);
        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr hwnd, out Rect rect);
        [DllImport("user32.dll")]
        private static extern int MapWindowPoints(IntPtr from, IntPtr to, ref Rect rect, uint count);
        [DllImport("user32.dll")]
        private static extern bool RedrawWindow(IntPtr hwnd, ref Rect rect, IntPtr region, uint flags);
        [DllImport("dwmapi.dll")]
        private static extern int DwmFlush();

        // Maintain only sibling order within Portal. Keep settings above the pet.
        internal static void KeepAboveEditors(Window pet, Window settings, IntPtr parent)
        {
            if (!IsWindowEnabled(parent)) return;
            var h = Handle(pet);
            var dialog = settings == null ? IntPtr.Zero : Handle(settings);
            if (dialog != IntPtr.Zero && !Valid(dialog, parent)) return;
            if (PreviousVisible(h) == dialog &&
                (dialog == IntPtr.Zero || PreviousVisible(dialog) == IntPtr.Zero)) return;
            if (dialog != IntPtr.Zero) Raise(settings);
            SetWindowPos(h, dialog, 0,0,0,0, 0x13);
        }

        private static IntPtr PreviousVisible(IntPtr h)
        {
            for (int i = 0; i < 128; i++)
            {
                h = GetWindow(h, 3); // GW_HWNDPREV
                if (h == IntPtr.Zero || IsWindowVisible(h)) return h;
            }
            return IntPtr.Zero;
        }

        internal static Action RepaintFootprint(Window pet, IntPtr parent)
        {
            var h = Handle(pet);
            if (!Valid(h, parent) || !GetWindowRect(h, out Rect old)) return null;
            MapWindowPoints(IntPtr.Zero, parent, ref old, 2);
            return () =>
            {
                if (Valid(h, parent))
                    RedrawRect(parent, old.X, old.Y, old.Right, old.Bottom);
            };
        }

        internal static bool TryFootprint(Window pet, IntPtr parent, out int left, out int top, out int right, out int bottom)
        {
            left = top = right = bottom = 0;
            var h = Handle(pet);
            if (!Valid(h, parent) || !GetWindowRect(h, out Rect old)) return false;
            MapWindowPoints(IntPtr.Zero, parent, ref old, 2);
            left = old.X;
            top = old.Y;
            right = old.Right;
            bottom = old.Bottom;
            return right > left && bottom > top;
        }

        /// <summary>
        /// Erase + immediately repaint the exposed parent pixels, then flush DWM
        /// so a moved/faded layered child cannot leave an old rectangle behind.
        /// </summary>
        internal static void RedrawRect(IntPtr parent, int left, int top, int right, int bottom)
        {
            if (parent == IntPtr.Zero || right <= left || bottom <= top) return;
            var rect = new Rect { X = left, Y = top, Right = right, Bottom = bottom };
            // RDW_INVALIDATE | RDW_ERASE | RDW_ALLCHILDREN | RDW_UPDATENOW | RDW_FRAME
            RedrawWindow(parent, ref rect, IntPtr.Zero, 0x0585);
            FlushComposition();
        }

        internal static void FlushComposition()
        {
            try { DwmFlush(); } catch { }
        }

        internal static void Center(SettingsWindow w, IntPtr parent)
        {
            if (!GetClientRect(parent, out Rect r) || r.Right <= 0 || r.Bottom <= 0) return;
            var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(w);
            int width = Math.Min(r.Right, (int)Math.Round(640 * dpi.DpiScaleX));
            int height = Math.Min(r.Bottom, (int)Math.Round(600 * dpi.DpiScaleY));
            int x = (r.Right-width)/2, y = (r.Bottom-height)/2;
            var bounds = Tuple.Create(x,y,width,height);
            if (bounds.Equals(w.Tag)) return;
            if (SetWindowPos(Handle(w), IntPtr.Zero,x,y,width,height,0x10)) w.Tag = bounds;
        }
    }
}
