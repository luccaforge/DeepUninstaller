using System.Windows.Markup;
using DeepUninstaller.Core.Util;

namespace DeepUninstaller.App.Controls;

/// <summary>Texto do XAML no idioma escolhido: <c>Text="{c:T 'Cancelar'}"</c>.</summary>
[MarkupExtensionReturnType(typeof(string))]
public sealed class T(string text) : MarkupExtension
{
    [ConstructorArgument("text")] public string Text { get; set; } = text;
    public override object ProvideValue(IServiceProvider serviceProvider) => L.T(Text);
}
