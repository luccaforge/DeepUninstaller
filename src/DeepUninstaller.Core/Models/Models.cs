using DeepUninstaller.Core.Util;
namespace DeepUninstaller.Core.Models;

/// <summary>Portatil = pasta/exe solto, sem instalação formal. Removido = "fantasma": o programa já não existe, só as sobras.</summary>
public enum AppSource { Programa, Msi, Steam, Epic, Gog, Ea, Ubisoft, Portatil, Removido, Loja, Xbox }

public enum FindingKind { Directory, File, RegistryKey, RegistryValue, Service, ScheduledTask, LauncherEntry, PathEntry }

public enum RiskLevel { Safe, Caution, Dangerous }

public enum FindingCategory { InstallFolder, StoreContent, Saves, UserData, Caches, Registry, Shortcuts, Services, Tasks, Leftovers }

public static class Labels
{
    public static string Of(AppSource s) => s switch
    {
        AppSource.Programa => L.T("Programa"),
        AppSource.Msi => L.T("Programa (MSI)"),
        AppSource.Steam => "Steam",
        AppSource.Epic => "Epic Games",
        AppSource.Gog => "GOG",
        AppSource.Ea => "EA app",
        AppSource.Ubisoft => "Ubisoft Connect",
        AppSource.Portatil => L.T("Programa solto"),
        AppSource.Removido => L.T("Já removido"),
        AppSource.Loja => "Microsoft Store",
        AppSource.Xbox => "Xbox",
        _ => s.ToString()
    };

    public static string Of(FindingKind k) => k switch
    {
        FindingKind.Directory => L.T("Pasta"),
        FindingKind.File => L.T("Arquivo"),
        FindingKind.RegistryKey => L.T("Chave do registro"),
        FindingKind.RegistryValue => L.T("Valor do registro"),
        FindingKind.Service => L.T("Serviço"),
        FindingKind.ScheduledTask => L.T("Tarefa agendada"),
        FindingKind.LauncherEntry => L.T("Entrada do launcher"),
        FindingKind.PathEntry => L.T("Entrada do PATH"),
        _ => k.ToString()
    };

    public static string Of(FindingCategory c) => c switch
    {
        FindingCategory.InstallFolder => L.T("Pasta de instalação"),
        FindingCategory.StoreContent => L.T("Conteúdo da loja (Workshop, mods, cache)"),
        FindingCategory.Saves => L.T("Saves e progresso do jogo"),
        FindingCategory.UserData => L.T("Dados e configurações do usuário"),
        FindingCategory.Caches => L.T("Caches e relatórios do Windows (Prefetch, dumps de erro)"),
        FindingCategory.Registry => L.T("Registro do Windows"),
        FindingCategory.Shortcuts => L.T("Atalhos"),
        FindingCategory.Services => L.T("Serviços e drivers"),
        FindingCategory.Tasks => L.T("Tarefas agendadas"),
        FindingCategory.Leftovers => L.T("Outras sobras"),
        _ => c.ToString()
    };

    public static string Of(RiskLevel r) => r switch
    {
        RiskLevel.Safe => L.T("Seguro"),
        RiskLevel.Caution => L.T("Atenção"),
        RiskLevel.Dangerous => L.T("Perigoso"),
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
    /// <summary>App da Microsoft Store/Xbox: nome completo do pacote (Nome_versão_arquitetura__editor).</summary>
    public string? PackageFullName { get; set; }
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

    public bool IsGame => Source is AppSource.Steam or AppSource.Epic or AppSource.Gog or AppSource.Ea or AppSource.Ubisoft or AppSource.Xbox;
    /// <summary>App empacotado (Microsoft Store ou jogo do Xbox): sai pelo Windows, não por um desinstalador próprio.</summary>
    public bool IsPackaged => Source is AppSource.Loja or AppSource.Xbox;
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
    public string DisplayPath => Kind is FindingKind.RegistryValue or FindingKind.LauncherEntry or FindingKind.PathEntry
        ? $"{Path}  →  {(string.IsNullOrEmpty(ValueName) ? L.T("(Padrão)") : ValueName)}"
        : Path;
    public string ReasonText => string.Join("; ", Reasons.Distinct());
    public override string ToString() => $"[{Labels.Of(Risk)} {Confidence}%] {Labels.Of(Kind)}: {DisplayPath} — {ReasonText}{(RiskReason != null ? " | " + RiskReason : "")}";
}
