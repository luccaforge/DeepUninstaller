using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using DeepUninstaller.Core.Models;
using DeepUninstaller.Core.Util;

namespace DeepUninstaller.App;

/// <summary>Item da tela de revisão (um achado com checkbox).</summary>
public partial class FindingItem : ObservableObject
{
    public Finding F { get; }
    /// <summary>De qual programa é (só na remoção de vários).</summary>
    public BatchRow? Owner { get; init; }
    public string OwnerName => Owner?.Item.Name ?? "";

    public FindingItem(Finding f)
    {
        F = f;
        isChecked = f.SuggestedSelected;
    }

    [ObservableProperty] private bool isChecked;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(CanCheck))] private bool unlocked;

    partial void OnUnlockedChanged(bool value)
    {
        if (!CanCheck) IsChecked = false;
    }

    public bool CanCheck => !F.IsBlocked && (F.Risk != RiskLevel.Dangerous || Unlocked);

    public string CategoryLabel => Labels.Of(F.Category);
    public FindingCategory Category => F.Category;
    public RiskLevel Risk => F.Risk;
    public string KindGlyph => F.Kind switch
    {
        FindingKind.Directory => "",
        FindingKind.File => "",
        FindingKind.RegistryKey or FindingKind.RegistryValue => "",
        FindingKind.Service => "",
        FindingKind.ScheduledTask => "",
        FindingKind.LauncherEntry => "",
        _ => ""
    };
    public string ShortPath => F.Kind is FindingKind.RegistryValue or FindingKind.LauncherEntry or FindingKind.PathEntry
        ? (string.IsNullOrEmpty(F.ValueName) ? L.T("(Padrão)") : F.ValueName!)
        : F.Path;
    public string SubPath => F.Kind is FindingKind.RegistryValue or FindingKind.LauncherEntry or FindingKind.PathEntry ? F.Path : "";
    /// <summary>Lido pelos leitores de tela.</summary>
    public override string ToString() => $"{RiskLabel}: {DisplayPath}. {ReasonLine}";
    public string ReasonLine => F.RiskReason is null ? F.ReasonText : $"{F.ReasonText}  •  {F.RiskReason}";
    public string KindLabel => Labels.Of(F.Kind);
    public string DisplayPath => F.DisplayPath;
    public string SizeLabel => F.SizeBytes is > 0 ? Format.Bytes(F.SizeBytes.Value) : "";
    public long Size => F.SizeBytes ?? 0;
    public string ConfidenceLabel => $"{F.Confidence}%";
    public string Reason => F.ReasonText;
    public string RiskLabel => F.IsBlocked ? L.T("Bloqueado") : Labels.Of(F.Risk);
    public string RiskDetail => F.RiskReason ?? (F.Risk == RiskLevel.Safe ? L.T("Evidência forte de que pertence a este programa") : "");
    public string Tooltip => L.F($"{F.DisplayPath}\n\nPor que foi encontrado: {F.ReasonText}\nRisco: {RiskLabel}{(F.RiskReason != null ? " — " + F.RiskReason : "")}");

    public Brush RiskSoft => F.IsBlocked ? Brushes_.BlockedSoft : F.Risk switch
    {
        RiskLevel.Safe => Brushes_.SafeSoft,
        RiskLevel.Caution => Brushes_.CautionSoft,
        _ => Brushes_.DangerSoft
    };

    public Brush RiskBrush => F.IsBlocked ? Brushes_.Blocked : F.Risk switch
    {
        RiskLevel.Safe => Brushes_.Safe,
        RiskLevel.Caution => Brushes_.Caution,
        _ => Brushes_.Danger
    };
}

internal static class Brushes_
{
    private static SolidColorBrush B(string hex) { var b = (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!; b.Freeze(); return b; }
    public static readonly SolidColorBrush Muted = B("#8E98AE");
    public static readonly SolidColorBrush Safe = B("#22C55E");
    public static readonly SolidColorBrush Caution = B("#F59E0B");
    public static readonly SolidColorBrush Danger = B("#EF4444");
    public static readonly SolidColorBrush Blocked = B("#6B7280");
    public static readonly SolidColorBrush SafeSoft = B("#2622C55E");
    public static readonly SolidColorBrush CautionSoft = B("#26F59E0B");
    public static readonly SolidColorBrush DangerSoft = B("#26EF4444");
    public static readonly SolidColorBrush BlockedSoft = B("#266B7280");
}
