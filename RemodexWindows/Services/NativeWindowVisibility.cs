using System.Runtime.InteropServices;
using WinRT.Interop;

namespace RemodexWindows.Services;

internal static class NativeWindowVisibility
{
    private const int SwHide = 0;
    private const int SwShow = 5;
    private const int SwRestore = 9;

    public static void Hide(Microsoft.UI.Xaml.Window window)
    {
        ShowWindow(WindowNative.GetWindowHandle(window), SwHide);
    }

    public static void Show(Microsoft.UI.Xaml.Window window)
    {
        var hwnd = WindowNative.GetWindowHandle(window);
        ShowWindow(hwnd, SwShow);
        ShowWindow(hwnd, SwRestore);
        SetForegroundWindow(hwnd);
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);
}
