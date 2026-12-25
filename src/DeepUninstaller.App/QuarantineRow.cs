using DeepUninstaller.Core.Util;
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

    /// <summary>Quando a limpeza automática vai oferecer a exclusão.</summary>
    public string ExpiresLabel
    {
        get
        {
            if (QuarantineManager.ExpiresUtc(S, App.Settings.AutoPurgeDays, App.Settings.AutoPurgeSavesDays) is not { } due) return "";
            var days = (int)Math.Ceiling((due - DateTime.UtcNow).TotalDays);
            var when = days <= 0 ? L.T("prazo vencido") : days == 1 ? L.T("vence amanhã") : L.F($"vence em {days} dias");
            return S.HasSaves ? L.T("guarda saves  •  ") + when : when;
        }
    }

    public override string ToString() => $"{AppName}, {CreatedLabel}, {StateLabel}";
}

/// <summary>Um item de uma sessão: dá para restaurar só ele.</summary>
public partial class QuarantineItemRow : ObservableObject
{
    public QuarantineItem I { get; }
    public QuarantineItemRow(QuarantineItem i) { I = i; }

    [ObservableProperty] private bool isChecked;
    public Action? Changed { get; set; }
    partial void OnIsCheckedChanged(bool value) => Changed?.Invoke();

    public bool CanCheck => I.Status == ItemStatus.Done;
    public string DisplayPath => I.DisplayPath;
    public string KindLabel => I.KindLabel;
    public string StatusLabel => I.StatusLabel;
    public string? Error => I.Error;
    public override string ToString() => I.ToString();
}
