using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using DeepUninstaller.Core.Models;
using DeepUninstaller.Core.Orphans;
using DeepUninstaller.Core.Util;

namespace DeepUninstaller.App;

/// <summary>Uma pasta do "Escanear pastas", com caixinha de marcar e a que programa ela provavelmente pertence.</summary>
public partial class FolderRow : ObservableObject
{
    public FolderEntry E { get; }
    public FolderRow(FolderEntry e) { E = e; }

    [ObservableProperty] private bool isChecked;
    public override string ToString() => $"{Name}, {CertaintyLabel}, {SizeLabel}";

    public string Name => E.Name;
    public bool IsFile => E.IsFile;
    /// <summary>Ícone: documento para arquivo solto, pasta para pasta.</summary>
    public string Glyph => E.IsFile ? "\uE8A5" : "\uE838";
    public string FullPath => E.Path;
    public string RootLabel => E.RootLabel;
    public long Size => E.SizeBytes;
    public string SizeLabel => E.Assoc == FolderAssoc.System ? "—" : E.SizeBytes > 0 ? Format.Bytes(E.SizeBytes) : (E.IsEmpty ? L.T("vazia") : "0 B");
    public string LastWriteLabel => E.LastWriteUtc == DateTime.MinValue ? "" : E.LastWriteUtc.ToLocalTime().ToString(L.Date);

    /// <summary>Pode ser marcada? Pastas do sistema nunca.</summary>
    public bool CanCheck => E.Assoc != FolderAssoc.System;

    /// <summary>Certeza alta de ser inútil: a ÚNICA que o "selecionar" em massa marca.</summary>
    public bool IsHigh => E.Usage?.Certainty == UselessCertainty.High;
    public bool IsBulkSelectable => IsHigh;

    public string CertaintyLabel => E.Usage is null ? "—" : E.Usage.Certainty switch
    {
        UselessCertainty.High => L.T("Inútil — certeza alta"),
        UselessCertainty.Medium => L.T("Talvez inútil — média"),
        UselessCertainty.InUse => E.Usage.InUseNow ? L.T("EM USO agora") : L.T("Em uso por programa"),
        _ => L.T("Incerto — certeza baixa"),
    };
    public Brush CertaintyBrush => E.Usage is null ? Frozen("#6B7280") : E.Usage.Certainty switch
    {
        UselessCertainty.High => Frozen("#22C55E"),
        UselessCertainty.Medium => Frozen("#FBBF24"),
        UselessCertainty.InUse => Frozen("#EF4444"),
        _ => Frozen("#94A3B8"),
    };
    public string UsageDetail => E.Usage is null ? "" : E.Usage.Summary(2);
    public string UsageTooltip => E.Usage is null ? E.Reason : E.Usage.Label + Environment.NewLine + Environment.NewLine + E.Usage.Details;

    public string AssocLabel => E.Assoc switch
    {
        FolderAssoc.Installed => L.F($"Instalado: {E.Program}"),
        FolderAssoc.Likely => L.F($"Provavelmente: {E.Program}"),
        FolderAssoc.Removed => L.F($"Já removido: {E.Program}"),
        FolderAssoc.System => E.Program switch
        {
            null => L.T("Sistema / Windows"),
            var p when p.StartsWith("driver ") => L.F($"Driver / hardware ({p[7..]})"),
            var p => L.F($"Protegida — {p}"),
        },
        _ => E.IsEmpty ? (E.IsFile ? L.T("Vazio") : L.T("Vazia"))
            : E.IsUserContent ? L.T("Arquivos seus (projeto)")
            : E.Hint != null ? L.T("Não associado — talvez ") + E.Hint
            : L.T("Não associado a nenhum programa"),
    };

    public string Detail => E.Assoc == FolderAssoc.Unknown && E.Hint == null && !E.IsUserContent && E.Reason == L.T("Nenhuma prova de dono: o nome não bate com programa instalado ou removido e nada no sistema aponta para cá")
        ? L.T("Nenhuma prova de dono — confira o conteúdo") : E.Reason;

    /// <summary>Tudo o que levou à classificação, para o usuário conferir (tooltip da coluna "a que pertence").</summary>
    public string ProofsTooltip
    {
        get
        {
            var lines = E.Proofs.Count > 0 ? E.Proofs : new List<string> { E.Reason };
            var nl = Environment.NewLine;
            return L.F($"{AssocLabel}{nl}{nl}Por que o DeepUninstaller acha isso:{nl}• ") + string.Join(nl + "• ", lines.Distinct().Take(6))
                   + L.F($"{nl}{nl}Certeza da identificação: {E.Confidence}%");
        }
    }

    public Brush AssocBrush => E.Assoc switch
    {
        FolderAssoc.Installed => Frozen("#60A5FA"),
        FolderAssoc.Likely => Frozen("#A5B4FC"),
        FolderAssoc.Unknown when E.IsUserContent => Frozen("#67E8F9"),
        FolderAssoc.Removed => Frozen("#FB923C"),
        FolderAssoc.System => Frozen("#6B7280"),
        _ => Frozen("#FBBF24"),
    };

    /// <summary>Filtro da lista: "unassoc" (não associadas + restos), "assoc" (instaladas/parecidas) ou "system".</summary>
    public string Group => E.Assoc switch
    {
        FolderAssoc.Unknown or FolderAssoc.Removed => "unassoc",
        FolderAssoc.Installed or FolderAssoc.Likely => "assoc",
        _ => "system",
    };

    private static SolidColorBrush Frozen(string hex) { var b = (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!; b.Freeze(); return b; }
}
