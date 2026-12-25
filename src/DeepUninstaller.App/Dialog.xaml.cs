using DeepUninstaller.Core.Util;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace DeepUninstaller.App;

public enum DialogKind { Info, Question, Warning, Danger, Success }

/// <summary>Caixa de diálogo no tema escuro (substitui o MessageBox cinza do Windows).</summary>
public partial class Dialog : Window
{
    private Dialog(Window? owner, string title, string message, DialogKind kind, string okText, string? cancelText)
    {
        InitializeComponent();
        if (owner is { IsLoaded: true }) Owner = owner; else WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Title = title;   // lido pelos leitores de tela ao abrir
        TitleText.Text = title;
        MessageText.Text = message;
        OkBtn.Content = okText;
        if (cancelText is null) CancelBtn.Visibility = Visibility.Collapsed; else CancelBtn.Content = cancelText;

        var (glyph, color) = kind switch
        {
            DialogKind.Warning => ("", "#F59E0B"),
            DialogKind.Danger => ("", "#EF4444"),
            DialogKind.Success => ("", "#22C55E"),
            DialogKind.Question => ("", "#6366F1"),
            _ => ("", "#3B82F6"),
        };
        var c = (Color)ColorConverter.ConvertFromString(color);
        IconGlyph.Text = glyph;
        IconGlyph.Foreground = new SolidColorBrush(c);
        IconCircle.Background = new SolidColorBrush(Color.FromArgb(0x26, c.R, c.G, c.B));
        if (kind == DialogKind.Danger) OkBtn.Style = (Style)FindResource("DangerBtn");
        MouseLeftButtonDown += (_, e) => { if (e.ButtonState == MouseButtonState.Pressed) DragMove(); };
    }

    private void Ok_Click(object sender, RoutedEventArgs e) { DialogResult = true; }
    private void Cancel_Click(object sender, RoutedEventArgs e) { DialogResult = false; }

    public static bool Confirm(Window? owner, string title, string message, string? okText = null, string? cancelText = null, DialogKind kind = DialogKind.Question)
        => new Dialog(owner, title, message, kind, okText ?? "Continuar", cancelText ?? "Cancelar").ShowDialog() == true;

    /// <summary>Confirmação com uma caixinha extra (ex.: "Não mostrar novamente"). <paramref name="optionChecked"/> vale qualquer que seja o botão escolhido.</summary>
    public static bool ConfirmWithOption(Window? owner, string title, string message, string optionText, out bool optionChecked,
        string? okText = null, string? cancelText = null, DialogKind kind = DialogKind.Question)
    {
        var d = new Dialog(owner, title, message, kind, okText ?? L.T("Continuar"), cancelText ?? L.T("Cancelar"));
        d.OptionBox.Content = optionText;
        d.OptionBox.Visibility = Visibility.Visible;
        var ok = d.ShowDialog() == true;
        optionChecked = d.OptionBox.IsChecked == true;
        return ok;
    }

    public static void Info(Window? owner, string title, string message, DialogKind kind = DialogKind.Info)
        => new Dialog(owner, title, message, kind, "OK", null).ShowDialog();
}
