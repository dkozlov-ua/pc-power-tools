using System;
using System.Runtime.InteropServices;

namespace PcPowerTools.Services
{
    /// <summary>The few Win32 calls the window and the tray icon need.</summary>
    internal static partial class NativeMethods
    {
        private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
        private const int DWMWCP_ROUND = 2;
        public const uint MONITOR_DEFAULTTOPRIMARY = 1;
        private const int SM_CXSMICON = 49;

        [StructLayout(LayoutKind.Sequential)]
        public struct Rect
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MonitorInfo
        {
            public int Size;
            public Rect Monitor;
            public Rect Work;
            public uint Flags;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct Point
        {
            public int X;
            public int Y;
        }

        [LibraryImport("dwmapi.dll")]
        private static partial int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

        [LibraryImport("user32.dll")]
        public static partial IntPtr MonitorFromPoint(Point pt, uint flags);

        [LibraryImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

        [LibraryImport("user32.dll")]
        private static partial int GetSystemMetrics(int index);

        [LibraryImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static partial bool DestroyIcon(IntPtr icon);

        /// <summary>
        /// Asks Windows 11 to round the captionless window's corners and give it the system border
        /// and shadow. Earlier Windows ignores it; failure is harmless.
        /// </summary>
        public static void TryRoundCorners(IntPtr hwnd)
        {
            int preference = DWMWCP_ROUND;
            _ = DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref preference, sizeof(int));
        }

        public static bool TryGetMonitorRects(IntPtr monitor, out Rect bounds, out Rect work)
        {
            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            if (monitor != IntPtr.Zero && GetMonitorInfo(monitor, ref info))
            {
                bounds = info.Monitor;
                work = info.Work;
                return true;
            }
            bounds = default;
            work = default;
            return false;
        }

        /// <summary>The size of a small icon (the tray's), in pixels at the system DPI.</summary>
        public static int SmallIconSize
        {
            get
            {
                int size = GetSystemMetrics(SM_CXSMICON);
                return size > 0 ? size : 16;
            }
        }
    }
}
