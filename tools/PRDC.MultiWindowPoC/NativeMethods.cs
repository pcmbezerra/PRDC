using System.Runtime.InteropServices;
using System.Text;

namespace PRDC.MultiWindowPoC;

internal static class NativeMethods
{
    public const uint GrGdiObjects = 0;
    public const uint GrUserObjects = 1;
    public const uint GaRoot = 2;

    public delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern uint GetGuiResources(IntPtr hProcess, uint uiFlags);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool EnumChildWindows(IntPtr hWndParent, EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern IntPtr GetParent(IntPtr hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern IntPtr GetAncestor(IntPtr hWnd, uint gaFlags);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern uint GetDpiForWindow(IntPtr hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern IntPtr MonitorFromPoint(NativePoint pt, uint dwFlags);

    [DllImport("shcore.dll")]
    public static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

    public const uint MonitorDefaultToNearest = 2;
    public const int MdtEffectiveDpi = 0;

    [StructLayout(LayoutKind.Sequential)]
    public struct NativePoint
    {
        public int X;
        public int Y;
    }

    public static (uint DpiX, uint DpiY) GetMonitorEffectiveDpi(Screen screen)
    {
        NativePoint pt = new()
        {
            X = screen.Bounds.Left + (screen.Bounds.Width / 2),
            Y = screen.Bounds.Top + (screen.Bounds.Height / 2)
        };
        IntPtr hMon = MonitorFromPoint(pt, MonitorDefaultToNearest);
        if (hMon != IntPtr.Zero && GetDpiForMonitor(hMon, MdtEffectiveDpi, out uint dx, out uint dy) == 0)
        {
            return (dx, dy);
        }

        return (96, 96);
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetWindowRect(IntPtr hWnd, out NativeRect lpRect);

    [StructLayout(LayoutKind.Sequential)]
    public struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;

        public int Width => Right - Left;
        public int Height => Bottom - Top;
    }

    public static IReadOnlyList<ChildWindowSnapshot> GetChildWindows(IntPtr parentHandle)
    {
        if (parentHandle == IntPtr.Zero)
        {
            return [];
        }

        List<ChildWindowSnapshot> children = [];
        EnumChildWindows(
            parentHandle,
            (hwnd, _) =>
            {
                StringBuilder className = new(256);
                _ = GetClassName(hwnd, className, className.Capacity);
                children.Add(new ChildWindowSnapshot(hwnd.ToInt64(), className.ToString()));
                return true;
            },
            IntPtr.Zero);

        return children;
    }
}

internal sealed record ChildWindowSnapshot(long Handle, string ClassName);
