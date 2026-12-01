using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace DeepUninstaller.App.Controls;

/// <summary>Texto vazio/nulo → Collapsed; qualquer texto → Visible (ex.: contadores do menu lateral).</summary>
public sealed class NonEmptyToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        string.IsNullOrWhiteSpace(value as string) ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
}
