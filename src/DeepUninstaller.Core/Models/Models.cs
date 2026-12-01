namespace DeepUninstaller.Core.Models;

/// <summary>Portatil = pasta/exe solto, sem instalação formal. Removido = "fantasma": o programa já não existe, só as sobras.</summary>
public enum AppSource { Programa, Msi, Steam, Epic, Gog, Ea, Ubisoft, Portatil, Removido }

public enum FindingKind { Directory, File, RegistryKey, RegistryValue, Service, ScheduledTask, LauncherEntry }

public enum RiskLevel { Safe, Caution, Dangerous }

public enum FindingCategory { InstallFolder, StoreContent, Saves, UserData, Caches, Registry, Shortcuts, Services, Tasks, Leftovers }

public static class Labels
{
    public static string Of(AppSource s) => s switch
    {
        AppSource.Programa => "Programa",
        AppSource.Msi => "Programa (MSI)",
        AppSource.Steam => "Steam",
        AppSource.Epic => "Epic Games",
        AppSource.Gog => "GOG",
        AppSource.Ea => "EA app",
        AppSource.Ubisoft => "Ubisoft Connect",
        AppSource.Portatil => "Programa solto",
        AppSource.Removido => "Já removido",
        _ => s.ToString()
    };

    public static string Of(FindingKind k) => k switch
    {
        FindingKind.Directory => "Pasta",
        FindingKind.File => "Arquivo",
        FindingKind.RegistryKey => "Chave do registro",
        FindingKind.RegistryValue => "Valor do registro",
        FindingKind.Service => "Serviço",
        FindingKind.ScheduledTask => "Tarefa agendada",
        FindingKind.LauncherEntry => "Entrada do launcher",
        _ => k.ToString()
    };

    public static string Of(FindingCategory c) => c switch
    {
        FindingCategory.InstallFolder => "Pasta de instalação",
        FindingCategory.StoreContent => "Conteúdo da loja (Workshop, mods, cache)",
        FindingCategory.Saves => "Saves e progresso do jogo",
        FindingCategory.UserData => "Dados e configurações do usuário",
        FindingCategory.Caches => "Caches e relatórios do Windows (Prefetch, dumps de erro)",
        FindingCategory.Registry => "Registro do Windows",
        FindingCategory.Shortcuts => "Atalhos",
        FindingCategory.Services => "Serviços e drivers",
        FindingCategory.Tasks => "Tarefas agendadas",
        FindingCategory.Leftovers => "Outras sobras",
        _ => c.ToString()
    };

    public static string Of(RiskLevel r) => r switch
    {
        RiskLevel.Safe => "Seguro",
        RiskLevel.Caution => "Atenção",
        RiskLevel.Dangerous => "Perigoso",
        _ => r.ToString()
    };
}

public sealed class InstalledApp
{
    public required string Id { get; init; }
    public required string Name { get; set; }
    public AppSource Source { get; set; }
    public string? Publisher { get; set; }
    public string? Version { get; set; }
    public string? InstallLocation { get; set; }
    public string? UninstallString { get; set; }
    public string? QuietUninstallString { get; set; }
    public string? DisplayIcon { get; set; }
    public string? ProductCode { get; set; }
    public bool IsWindowsInstaller { get; set; }
    /// <summary>appid da Steam, AppName da Epic, gameID da GOG, id da Ubisoft.</summary>
    public string? StoreId { get; set; }
    /// <summary>Caminho completo da chave Uninstall (ex.: HKLM\SOFTWARE\...\Uninstall\X).</summary>
    public string? UninstallKeyPath { get; set; }
    /// <summary>Manifesto da loja (appmanifest_X.acf, .item da Epic).</summary>
    public string? ManifestPath { get; set; }
    /// <summary>Biblioteca da Steam onde o jogo está.</summary>
    public string? LibraryPath { get; set; }
    public long? SizeBytes { get; set; }
    /// <summary>Executável principal (programas soltos).</summary>
    public string? MainExePath { get; set; }
    /// <summary>Site oficial, quando a internet informou.</summary>
    public string? WebsiteUrl { get; set; }
    /// <summary>Ícone baixado da internet (arquivo no cache), usado só se o programa não tiver ícone próprio.</summary>
    public string? OnlineIconPath { get; set; }
    /// <summary>Programa fantasma: por que achamos que ele existiu (ex.: "a entrada de desinstalação aponta para uma pasta que não existe mais").</summary>
    public List<string> GhostProofs { get; } = new();
    /// <summary>Exes que sabemos que existiram (programa fantasma) — usados para limpar Prefetch/dumps.</summary>
    public List<string> KnownExePaths { get; } = new();

    public bool IsGhost => Source == AppSource.Removido;
    public bool IsPortable => Source == AppSource.Portatil;

    public bool IsGame => Source is AppSource.Steam or AppSource.Epic or AppSource.Gog or AppSource.Ea or AppSource.Ubisoft;
    public string SourceLabel => Labels.Of(Source);
    public string SizeLabel => SizeBytes is > 0 ? Util.Format.Bytes(SizeBytes.Value) : "";
    public override string ToString() => Name;
}

public sealed class Finding
{
    public required FindingKind Kind { get; init; }
    public required string Path { get; init; }
    public string? ValueName { get; init; }
    public FindingCategory Category { get; set; }
    public int Confidence { get; set; }
    public List<string> Reasons { get; } = new();
    public RiskLevel Risk { get; set; } = RiskLevel.Safe;
    public string? RiskReason { get; set; }
    /// <summary>Nunca pode ser removido (raiz do sistema, pasta do Windows...).</summary>
    public bool IsBlocked { get; set; }
    /// <summary>Força nível "Atenção" com o motivo informado.</summary>
    public string? CautionNote { get; set; }
    /// <summary>Pasta do fabricante (pode ser compartilhada com outros programas).</summary>
    public bool IsPublisherFolder { get; set; }
    /// <summary>Arquivo do componente que fica dentro da pasta do programa principal.</summary>
    public bool IsComponentFile { get; set; }
    public long? SizeBytes { get; set; }
    public bool SuggestedSelected { get; set; }
    /// <summary>Achado só porque uma fonte da internet documenta este caminho — nunca vem pré-marcado.</summary>
    public bool FromWeb { get; set; }
    /// <summary>Programa instalado agora que provavelmente é o dono deste item (só preenchido na busca de sobras de programas removidos).</summary>
    public string? LiveOwner { get; set; }

    public string Key => $"{Kind}|{Path.ToLowerInvariant()}|{ValueName?.ToLowerInvariant()}";
    public string DisplayPath => Kind == FindingKind.RegistryValue || Kind == FindingKind.LauncherEntry
        ? $"{Path}  →  {(string.IsNullOrEmpty(ValueName) ? "(Padrão)" : ValueName)}"
        : Path;
    public string ReasonText => string.Join("; ", Reasons.Distinct());
    public override string ToString() => $"[{Labels.Of(Risk)} {Confidence}%] {Labels.Of(Kind)}: {DisplayPath} — {ReasonText}{(RiskReason != null ? " | " + RiskReason : "")}";
}
