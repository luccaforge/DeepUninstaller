using CommunityToolkit.Mvvm.ComponentModel;
using DeepUninstaller.Core.Actions;

namespace DeepUninstaller.App;

/// <summary>Uma sessão da quarentena na lista, com caixinha de marcar.</summary>
public partial class QuarantineRow : ObservableObject
{
    public QuarantineSession S { get; }
    public QuarantineRow(QuarantineSession s) { S = s; }

    [ObservableProperty] private bool isChecked;

    public string AppName => S.AppName;
    public string CreatedLabel => S.CreatedLabel;
    public string StateLabel => S.StateLabel;
    public string SizeLabel => S.SizeLabel;
}
