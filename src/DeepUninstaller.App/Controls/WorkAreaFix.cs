using DeepUninstaller.Core.Util;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace DeepUninstaller.App.Controls;

/// <summary>
/// Janela sem moldura (WindowStyle=None) maximizada passa por cima da barra de tarefas e vaza para fora da tela.
/// Este gancho diz ao Windows para maximizar exatamente na ÁREA ÚTIL do monitor onde a janela está.
/// </summary>
public static class WorkAreaFix
{
    private const int WM_GETMINMAXINFO = 0x0024;
    private const int MONITOR_DEFAULTTONEAREST = 2;

    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    private struct MINMAXINFO { public POINT Reserved, MaxSize, MaxPosition, MinTrackSize, MaxTrackSize; }
    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO { public int Size; public RECT Monitor, Work; public int Flags; }

    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd, int flags);
    [DllImport("user32.dll")] private static extern bool GetMonitorInfo(IntPtr monitor, ref MONITORINFO info);

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Window, object> Attached = new();

    public static void Attach(Window window)
    {
        if (Attached.TryGetValue(window, out _)) return;
        Attached.Add(window, new object());
        void Hook()
        {
            var src = HwndSource.FromHwnd(new WindowInteropHelper(window).Handle);
            src?.AddHook((IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled) =>
            {
                if (msg != WM_GETMINMAXINFO) return IntPtr.Zero;
                try { Fix(window, hwnd, lParam); handled = true; } catch (Exception swallowed) { Log.Swallowed(swallowed); }
                return IntPtr.Zero;
            });
        }
        if (new WindowInteropHelper(window).Handle != IntPtr.Zero) Hook();
        else window.SourceInitialized += (_, _) => Hook();
    }

    private static void Fix(Window w, IntPtr hwnd, IntPtr lParam)
    {
        var mmi = Marshal.PtrToStructure<MINMAXINFO>(lParam);
        var monitor = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
        if (monitor != IntPtr.Zero)
        {
            var info = new MONITORINFO { Size = Marshal.SizeOf<MONITORINFO>() };
            if (GetMonitorInfo(monitor, ref info))
            {
                // Posição relativa ao monitor; tamanho = área útil (sem a barra de tarefas).
                mmi.MaxPosition.X = info.Work.Left - info.Monitor.Left;
                mmi.MaxPosition.Y = info.Work.Top - info.Monitor.Top;
                mmi.MaxSize.X = info.Work.Right - info.Work.Left;
                mmi.MaxSize.Y = info.Work.Bottom - info.Work.Top;
                mmi.MaxTrackSize.X = mmi.MaxSize.X;
                mmi.MaxTrackSize.Y = mmi.MaxSize.Y;
            }
        }
        // Tamanho mínimo da janela (MinWidth/MinHeight) em pixels reais.
        var dpi = VisualTreeHelper.GetDpi(w);
        if (w.MinWidth > 0) mmi.MinTrackSize.X = (int)Math.Ceiling(w.MinWidth * dpi.DpiScaleX);
        if (w.MinHeight > 0) mmi.MinTrackSize.Y = (int)Math.Ceiling(w.MinHeight * dpi.DpiScaleY);
        Marshal.StructureToPtr(mmi, lParam, true);
    }
}
