using DeepUninstaller.Core.Util;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;

namespace DeepUninstaller.App.Controls;

/// <summary>Barra de título própria (janela sem moldura do Windows), com cantos arredondados do Windows 11.</summary>
public partial class TitleBar : UserControl
{
    public static readonly DependencyProperty TitleProperty =
        DependencyProperty.Register(nameof(Title), typeof(string), typeof(TitleBar), new PropertyMetadata("", (d, e) => ((TitleBar)d).TitleText.Text = (string)e.NewValue));

    public string Title { get => (string)GetValue(TitleProperty); set => SetValue(TitleProperty, value); }

    public bool ShowMaximize { set => MaxBtn.Visibility = value ? Visibility.Visible : Visibility.Collapsed; }

    private Window? _w;

    public TitleBar()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            _w = Window.GetWindow(this);
            if (_w is null) return;
            _w.StateChanged += (_, _) => Sync();
            if (_w.ResizeMode is ResizeMode.NoResize or ResizeMode.CanMinimize) MaxBtn.Visibility = Visibility.Collapsed;
            RoundCorners(_w);
            WorkAreaFix.Attach(_w);   // maximizar sem vazar da tela nem cobrir a barra de tarefas
            Sync();
        };
    }

    private void Sync()
    {
        if (_w?.Content is FrameworkElement root)
            root.Margin = new Thickness(0);   // WorkAreaFix já ajusta o tamanho; sem margem extra
        MaxBtn.Content = _w?.WindowState == WindowState.Maximized ? "" : "";
    }

    private void Min_Click(object sender, RoutedEventArgs e) { if (_w != null) _w.WindowState = WindowState.Minimized; }
    private void Max_Click(object sender, RoutedEventArgs e) { if (_w != null) _w.WindowState = _w.WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized; }
    private void Close_Click(object sender, RoutedEventArgs e) => _w?.Close();

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    public static void RoundCorners(Window w)
    {
        try
        {
            var hwnd = new WindowInteropHelper(w).Handle;
            int round = 2;   // DWMWCP_ROUND
            DwmSetWindowAttribute(hwnd, 33, ref round, sizeof(int));
            int dark = 1;    // DWMWA_USE_IMMERSIVE_DARK_MODE
            DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int));
        }
        catch (Exception swallowed) { Log.Swallowed(swallowed); }
    }
}
