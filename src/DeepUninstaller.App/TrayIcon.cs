using System.Windows;
using DeepUninstaller.Core.Util;
using WinForms = System.Windows.Forms;

namespace DeepUninstaller.App;

/// <summary>Ícone perto do relógio: mantém o monitor de instalações ligado sem a janela aberta.</summary>
sealed class TrayIcon : IDisposable
{
    private readonly WinForms.NotifyIcon _icon;
    private readonly WinForms.ToolStripMenuItem _auto;

    public TrayIcon(Action open, Action exit, Action<bool> setAutoMonitor)
    {
        using var stream = Application.GetResourceStream(new Uri("pack://application:,,,/DeepUninstaller;component/icon.ico")).Stream;
        _icon = new WinForms.NotifyIcon { Icon = new System.Drawing.Icon(stream, WinForms.SystemInformation.SmallIconSize), Text = "DeepUninstaller" };
        _auto = new WinForms.ToolStripMenuItem(L.T("Detectar instalações sozinho")) { CheckOnClick = true };
        _auto.Click += (_, _) => setAutoMonitor(_auto.Checked);
        var menu = new WinForms.ContextMenuStrip();
        menu.Items.Add(new WinForms.ToolStripMenuItem(L.T("Abrir o DeepUninstaller"), null, (_, _) => open()) { Font = new System.Drawing.Font(menu.Font, System.Drawing.FontStyle.Bold) });
        menu.Items.Add(_auto);
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add(L.T("Sair"), null, (_, _) => exit());
        menu.Opening += (_, _) => _auto.Checked = App.Settings.AutoMonitor;
        _icon.ContextMenuStrip = menu;
        _icon.MouseClick += (_, e) => { if (e.Button == WinForms.MouseButtons.Left) open(); };
        _icon.BalloonTipClicked += (_, _) => open();
    }

    public bool Visible { get => _icon.Visible; set => _icon.Visible = value; }

    public void Balloon(string title, string text)
    {
        try { if (_icon.Visible) _icon.ShowBalloonTip(6000, title, text, WinForms.ToolTipIcon.Info); }
        catch (Exception ex) { Log.Swallowed(ex); }
    }

    public void Dispose() { _icon.Visible = false; _icon.ContextMenuStrip?.Dispose(); _icon.Icon?.Dispose(); _icon.Dispose(); }
}
