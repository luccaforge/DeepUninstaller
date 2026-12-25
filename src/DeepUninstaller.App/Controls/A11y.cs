using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace DeepUninstaller.App.Controls;

/// <summary>
/// Nome para leitores de tela (Narrador, NVDA). Os botões do programa têm um símbolo + texto, ou só o símbolo; sem isto, o leitor diria
/// "botão" e mais nada. Ligado nos estilos do tema: usa o texto visível do controle, depois a dica (ToolTip) e, por fim, a linha da lista.
/// Um AutomationProperties.Name escrito no XAML sempre vale mais.
/// </summary>
public static class A11y
{
    public static readonly DependencyProperty AutoProperty =
        DependencyProperty.RegisterAttached("Auto", typeof(bool), typeof(A11y), new PropertyMetadata(false, OnAuto));
    public static void SetAuto(DependencyObject o, bool v) => o.SetValue(AutoProperty, v);
    public static bool GetAuto(DependencyObject o) => (bool)o.GetValue(AutoProperty);

    private static readonly DependencyProperty GeneratedProperty = DependencyProperty.RegisterAttached("Generated", typeof(string), typeof(A11y));

    private static void OnAuto(DependencyObject o, DependencyPropertyChangedEventArgs e)
    {
        if (o is not FrameworkElement el || e.NewValue is not true) return;
        el.Loaded += (_, _) => Update(el);
        el.GotKeyboardFocus += (_, _) => Update(el);        // o texto do botão pode ter mudado ("Escanear" → "Cancelar")
        el.DataContextChanged += (_, _) => { if (el.IsLoaded) Update(el); };
    }

    private static void Update(FrameworkElement el)
    {
        var current = AutomationProperties.GetName(el);
        if (current.Length > 0 && current != (string?)el.GetValue(GeneratedProperty)) return;   // escrito à mão
        var name = NameFor(el);
        if (name.Length == 0) return;
        el.SetValue(GeneratedProperty, name);
        AutomationProperties.SetName(el, name);
    }

    internal static string NameFor(FrameworkElement el)
    {
        var text = el is ContentControl c and not ListBoxItem ? string.Join(" ", Texts(c.Content)).Trim() : "";
        if (text.Length == 0) text = el.ToolTip as string ?? "";
        if (text.Length == 0 && el.DataContext is { } row && row.GetType().Namespace?.StartsWith("DeepUninstaller") == true) text = row.ToString() ?? "";
        return text;
    }

    private static IEnumerable<string> Texts(object? content)
    {
        switch (content)
        {
            case string s when s.Any(ch => ch < '\uE000' || ch > '\uF8FF'):   // símbolos da fonte de ícones não são texto
                yield return s;
                break;
            case TextBlock { Visibility: Visibility.Visible } t:
                var plain = new System.Windows.Documents.TextRange(t.ContentStart, t.ContentEnd).Text;
                if (plain.Any(ch => (ch < '\uE000' || ch > '\uF8FF') && !char.IsWhiteSpace(ch))) yield return plain.Trim();
                break;
            case Panel p:
                foreach (var child in p.Children) foreach (var x in Texts(child)) yield return x;
                break;
            case Decorator d:
                foreach (var x in Texts(d.Child)) yield return x;
                break;
        }
    }
}
