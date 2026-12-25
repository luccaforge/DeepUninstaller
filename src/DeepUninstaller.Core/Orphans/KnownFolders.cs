using DeepUninstaller.Core.Util;

namespace DeepUninstaller.Core.Orphans;

public enum KnownKind
{
    /// <summary>Pasta pessoal do Windows (Documentos, Downloads…): nunca é "sobra".</summary>
    Personal,
    /// <summary>Guarda chaves, senhas ou credenciais (.ssh, .aws…): nunca sugerir.</summary>
    Secret,
    /// <summary>Compartilhada por várias ferramentas (.config, .cache, .local): não dá para dizer de quem é.</summary>
    Shared,
    /// <summary>Dados/configuração de uma ferramenta conhecida.</summary>
    Tool,
    /// <summary>Cache de uma ferramenta conhecida (recriado sozinho).</summary>
    Cache,
}

/// <param name="Probes">Nomes (sem extensão, minúsculos) que provam que a ferramenta está neste PC: executável no PATH, programa instalado ou citada em configurações.</param>
public sealed record KnownFolder(string Owner, KnownKind Kind, string[] Probes);

/// <summary>
/// Quem é o "dono" de pastas famosas que não aparecem na lista de programas instalados: ferramentas de linha de comando,
/// servidores MCP do Claude, editores, SDKs e as pastas pessoais do Windows.
/// </summary>
public static class KnownFolders
{
    private static KnownFolder T(string owner, params string[] probes) => new(owner, KnownKind.Tool, probes);
    private static KnownFolder C(string owner, params string[] probes) => new(owner, KnownKind.Cache, probes);
    private static KnownFolder S(string why) => new(why, KnownKind.Secret, Array.Empty<string>());
    private static KnownFolder Sh(string why) => new(why, KnownKind.Shared, Array.Empty<string>());
    private static KnownFolder P(string why) => new(why, KnownKind.Personal, Array.Empty<string>());

    /// <summary>Pastas com ponto na frente (estilo Linux), do jeito que aparecem em C:\Users\você.</summary>
    private static readonly Dictionary<string, KnownFolder> Dot = new(StringComparer.OrdinalIgnoreCase)
    {
        // Claude e agentes de IA
        [".claude"] = T("Claude Code", "claude", "claudecode"),
        [".windows-mcp"] = T(L.T("Windows-MCP (servidor MCP do Claude)"), "windowsmcp", "claude", "uvx"),
        [".windows-mcp-custom"] = T(L.T("Windows-MCP personalizado (servidor MCP do Claude)"), "windowsmcp", "claude", "uvx"),
        [".mcp-auth"] = T(L.T("MCP (autenticação do mcp-remote)"), "mcpremote", "claude", "npx"),
        [".mcp"] = T("Servidores MCP", "claude", "mcp"),
        [".cursor"] = T("Cursor", "cursor"),
        [".codex"] = T("Codex CLI", "codex"),
        [".gemini"] = T("Gemini CLI", "gemini"),
        [".continue"] = T(L.T("Continue (extensão do VS Code)"), "code", "continue"),
        [".ollama"] = T("Ollama", "ollama"),
        [".lmstudio"] = T("LM Studio", "lmstudio"),
        // Editores
        [".vscode"] = T(L.T("Visual Studio Code (extensões)"), "code", "visualstudiocode"),
        [".vscode-insiders"] = T("VS Code Insiders", "codeinsiders"),
        [".vscode-server"] = T(L.T("VS Code Server (WSL/remoto)"), "code", "wsl"),
        [".vs"] = T("Visual Studio", "devenv", "visualstudio"),
        [".idea"] = T("JetBrains IDE", "idea", "pycharm", "rider", "webstorm"),
        // Node / JavaScript
        [".npm"] = T("npm (Node.js)", "npm", "node"),
        [".nvm"] = T("nvm (Node.js)", "nvm", "node"),
        [".node-gyp"] = C("node-gyp (Node.js)", "node"),
        [".pnpm-store"] = C("pnpm", "pnpm"),
        [".yarn"] = T("Yarn", "yarn"),
        [".bun"] = T("Bun", "bun"),
        [".deno"] = T("Deno", "deno"),
        // Python / dados
        [".conda"] = T("Conda", "conda", "anaconda", "miniconda"),
        [".anaconda"] = T("Anaconda", "conda", "anaconda"),
        [".ipython"] = T("IPython", "ipython", "python"),
        [".jupyter"] = T("Jupyter", "jupyter", "python"),
        [".matplotlib"] = C("Matplotlib (Python)", "python"),
        [".keras"] = T("Keras (Python)", "python"),
        [".pyenv"] = T("pyenv", "pyenv"),
        [".virtualenvs"] = T("virtualenvwrapper (Python)", "python"),
        [".streamlit"] = T("Streamlit (Python)", "streamlit", "python"),
        [".pylint.d"] = C("Pylint (Python)", "pylint", "python"),
        // .NET / Java / Rust / Go / Android
        [".nuget"] = T("NuGet / .NET", "dotnet", "nuget"),
        [".dotnet"] = T(L.T("Ferramentas .NET"), "dotnet"),
        [".templateengine"] = C(".NET (templates)", "dotnet"),
        [".gradle"] = T("Gradle (Java/Android)", "gradle", "java"),
        [".m2"] = T("Maven (Java)", "mvn", "maven", "java"),
        [".cargo"] = T("Rust (Cargo)", "cargo", "rustup"),
        [".rustup"] = T("Rust (rustup)", "rustup", "cargo"),
        [".android"] = T("Android Studio / SDK", "studio64", "adb", "androidstudio"),
        [".docker"] = T("Docker", "docker", "dockerdesktop"),
        [".minikube"] = T("Minikube", "minikube"),
        // Segredos: nunca sugerir
        [".ssh"] = S(L.T("Chaves SSH — nunca apagar sem ter certeza")),
        [".gnupg"] = S(L.T("Chaves GPG — nunca apagar sem ter certeza")),
        [".aws"] = S(L.T("Credenciais da AWS")),
        [".azure"] = S(L.T("Credenciais do Azure")),
        [".kube"] = S(L.T("Configuração/credenciais do Kubernetes")),
        // Compartilhadas
        [".config"] = Sh(L.T("Configurações de várias ferramentas (estilo Linux)")),
        [".cache"] = Sh(L.T("Cache de várias ferramentas (estilo Linux)")),
        [".local"] = Sh(L.T("Dados de várias ferramentas (uv, pipx…)")),
        [".wsl"] = Sh("Windows Subsystem for Linux"),
    };

    /// <summary>Pastas pessoais do Windows e algumas conhecidas (comparação sem acento/símbolos).</summary>
    private static readonly Dictionary<string, KnownFolder> Plain = new()
    {
        ["desktop"] = P(L.T("Pasta pessoal do Windows")), ["areadetrabalho"] = P(L.T("Pasta pessoal do Windows")),
        ["documents"] = P(L.T("Pasta pessoal do Windows")), ["documentos"] = P(L.T("Pasta pessoal do Windows")),
        ["downloads"] = P(L.T("Pasta pessoal do Windows")), ["pictures"] = P(L.T("Pasta pessoal do Windows")), ["imagens"] = P(L.T("Pasta pessoal do Windows")),
        ["music"] = P(L.T("Pasta pessoal do Windows")), ["musicas"] = P(L.T("Pasta pessoal do Windows")),
        ["videos"] = P(L.T("Pasta pessoal do Windows")), ["onedrive"] = P(L.T("Pasta pessoal do Windows (nuvem)")),
        ["savedgames"] = P(L.T("Pasta pessoal do Windows (jogos salvos)")), ["jogossalvos"] = P(L.T("Pasta pessoal do Windows (jogos salvos)")),
        ["links"] = P(L.T("Pasta pessoal do Windows")), ["contacts"] = P(L.T("Pasta pessoal do Windows")), ["favorites"] = P(L.T("Pasta pessoal do Windows")),
        ["favoritos"] = P(L.T("Pasta pessoal do Windows")), ["searches"] = P(L.T("Pasta pessoal do Windows")), ["3dobjects"] = P(L.T("Pasta pessoal do Windows")),
        ["appdata"] = P(L.T("Dados de programas (AppData)")),
        ["npm"] = T("npm (Node.js)", "npm", "node"),
        ["nuget"] = T("NuGet / .NET", "dotnet", "nuget"),
        ["pip"] = C("pip (Python)", "pip", "python"),
    };

    /// <summary>Arquivos soltos conhecidos na raiz do perfil.</summary>
    private static readonly Dictionary<string, KnownFolder> FilesMap = new(StringComparer.OrdinalIgnoreCase)
    {
        [".claude.json"] = T("Claude Code", "claude", "claudecode"),
        [".gitconfig"] = T("Git", "git"),
        [".gitignore_global"] = T("Git", "git"),
        [".git-credentials"] = new(L.T("Credenciais do Git — nunca sugerir"), KnownKind.Secret, Array.Empty<string>()),
        [".npmrc"] = T("npm (Node.js)", "npm", "node"),
        [".yarnrc"] = T("Yarn", "yarn"),
        [".condarc"] = T("Conda", "conda", "anaconda", "miniconda"),
        [".wslconfig"] = T("WSL", "wsl"),
        [".bash_history"] = Sh(L.T("Histórico do terminal (bash)")), [".bashrc"] = Sh(L.T("Configuração do terminal (bash)")),
        [".bash_profile"] = Sh(L.T("Configuração do terminal (bash)")), [".profile"] = Sh(L.T("Configuração do terminal")),
        [".zshrc"] = Sh(L.T("Configuração do terminal (zsh)")), [".viminfo"] = Sh(L.T("Histórico do Vim")), [".lesshst"] = Sh(L.T("Histórico do less")),
        [".python_history"] = Sh(L.T("Histórico do Python")), [".node_repl_history"] = Sh(L.T("Histórico do Node.js")), [".sqlite_history"] = Sh(L.T("Histórico do SQLite")),
        [".psql_history"] = Sh(L.T("Histórico do PostgreSQL")), [".mysql_history"] = Sh(L.T("Histórico do MySQL")),
    };

    public static KnownFolder? LookupFile(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return null;
        if (FilesMap.TryGetValue(fileName.Trim(), out var f)) return f;
        // Cópias de segurança da configuração do Claude Code (.claude.json.backup, .claude.json.corrupted.1700…)
        if (fileName.StartsWith(".claude.json.", StringComparison.OrdinalIgnoreCase)) return C(L.T("Claude Code (cópia da configuração)"), "claude", "claudecode");
        return null;
    }

    /// <summary>Arquivos que o Windows mantém na raiz do perfil (hive do registro, logs de transação, desktop.ini…).</summary>
    public static bool IsWindowsProfileFile(string fileName) =>
        fileName.StartsWith("ntuser", StringComparison.OrdinalIgnoreCase) || fileName.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)
        || fileName.Equals("thumbs.db", StringComparison.OrdinalIgnoreCase) || fileName.EndsWith(".blf", StringComparison.OrdinalIgnoreCase)
        || fileName.EndsWith(".regtrans-ms", StringComparison.OrdinalIgnoreCase) || fileName.EndsWith(".tmcontainer", StringComparison.OrdinalIgnoreCase)
        || fileName.StartsWith("$", StringComparison.Ordinal);

    public static KnownFolder? Lookup(string leaf)
    {
        if (string.IsNullOrWhiteSpace(leaf)) return null;
        if (Dot.TryGetValue(leaf.Trim(), out var d)) return d;
        return Plain.TryGetValue(TextNorm.Compact(leaf), out var p) ? p : null;
    }

    // ===================================================================================
    // Base curta usada pelo identificador de pastas (FolderIdentifier). Ela NÃO decide sozinha
    // de quem é uma pasta: só nomeia o que é do Windows de verdade e o que é nome genérico.
    // O dono é sempre decidido pelas provas do próprio PC.
    // ===================================================================================

    /// <summary>Pastas que o próprio Windows cria no perfil/ProgramData (nome compacto → motivo).</summary>
    private static readonly Dictionary<string, string> WindowsDirs = new()
    {
        ["comms"] = L.T("Comunicação do Windows (Mail/Calendário)"),
        ["connecteddevicesplatform"] = L.T("Plataforma de dispositivos conectados do Windows"),
        ["crashdumps"] = L.T("Relatórios de travamento do Windows"),
        ["d3dscache"] = L.T("Cache de shaders do DirectX (Windows)"),
        ["publishers"] = L.T("Dados de editores de apps do Windows"),
        ["virtualstore"] = L.T("Redirecionamento de arquivos do Windows (UAC)"),
        ["toastnotificationmanagercompat"] = L.T("Notificações do Windows"),
        ["packages"] = L.T("Aplicativos da Microsoft Store"),
        ["softwaredistribution"] = "Windows Update",
        ["usoprivate"] = L.T("Windows Update (orquestrador)"),
        ["usoshared"] = L.T("Windows Update (orquestrador)"),
        ["whesvc"] = L.T("Serviço de saúde do Windows"),
        ["packagecache"] = L.T("Cache de instaladores — necessário para desinstalar/reparar programas"),
        ["peruser"] = L.T("Dados do Windows por usuário"),
        ["temporaryinternetfiles"] = L.T("Cache do Windows (Internet)"),
        ["applicationdata"] = L.T("Atalho de compatibilidade do Windows"),
    };

    private static readonly HashSet<string> WindowsFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "IconCache.db", "desktop.ini", "thumbs.db", "ntuser.ini",
    };

    /// <summary>Pasta/arquivo do Windows? Devolve o motivo, ou null.</summary>
    public static string? WindowsItem(string name, bool isFile)
    {
        if (isFile) return WindowsFiles.Contains(name) ? L.T("Arquivo do Windows") : null;
        var c = TextNorm.Compact(name);
        if (WindowsDirs.TryGetValue(c, out var why)) return why;
        if (name.StartsWith("regid.", StringComparison.OrdinalIgnoreCase)) return L.T("Etiqueta de software do Windows (SWID)");
        return null;
    }

    /// <summary>Nomes que não dizem de quem é a pasta (sem outra prova, ficam como "não associado — nome genérico").</summary>
    private static readonly HashSet<string> Generic = new()
    {
        "cache", "caches", "data", "config", "configs", "settings", "logs", "log", "temp", "tmp", "games", "game", "user", "users",
        "default", "common", "shared", "bin", "lib", "tools", "updates", "update", "downloads", "backup", "backups", "profiles", "profile",
        "plugins", "mods", "saves", "save", "content", "app", "apps", "software", "client", "launcher", "local", "roaming", "locallow",
        "crashreports", "crashpad", "gpucache", "webcache", "inetcache", "shadercache", "files", "misc", "other", "novapasta", "newfolder",
        "installer", "installers", "setup", "output", "build", "dist", "release", "debug", "test", "tests", "old", "new", "storage",
        "database", "db", "assets", "resources", "media", "programs", "program", "documents", "projects", "workspace", "packages",
    };

    public static bool IsGenericName(string compact) => Generic.Contains(compact);

    /// <summary>Fabricantes de driver/hardware: pasta deles sem nenhum programa ligado = dados do driver (protegidos, mas NÃO "Windows").</summary>
    private static readonly (string token, string vendor)[] DriverVendors =
    {
        ("nvidia", "NVIDIA"), ("advancedmicrodevices", "AMD"), ("amd", "AMD"), ("ati", "AMD"), ("intel", "Intel"), ("realtek", "Realtek"),
    };

    /// <summary>Fabricante de driver pelo nome ou pela empresa gravada nos executáveis.</summary>
    public static string? DriverVendor(string? text, bool prefix)
    {
        var c = TextNorm.Compact(text);
        if (c.Length == 0) return null;
        foreach (var (t, v) in DriverVendors)
            if (c == t || c == t + "corporation" || c == t + "inc" || (prefix && t.Length >= 3 && c.StartsWith(t) && t != "ati")) return v;
        return null;
    }

    /// <summary>Marcadores de projeto/arquivos do próprio usuário (código-fonte, repositório): não é pasta de programa.</summary>
    private static readonly string[] ProjectMarkers = { ".git", ".svn", ".hg", ".vscode", ".idea" };
    private static readonly string[] ProjectFilePatterns = { "*.sln", "*.csproj", "package.json", "pyproject.toml", "requirements.txt", "Cargo.toml", "go.mod", "pom.xml", "build.gradle", "CMakeLists.txt", "Makefile" };

    /// <summary>A pasta parece um projeto de código do usuário (procura na própria pasta e um nível abaixo)?</summary>
    public static string? UserProjectMarker(string dir)
    {
        try
        {
            foreach (var d in new[] { dir }.Concat(PathUtil.Dirs(dir).Take(25)))
            {
                foreach (var m in ProjectMarkers) if (Directory.Exists(Path.Combine(d, m)) && m is ".git" or ".svn" or ".hg") return m;
                foreach (var pat in ProjectFilePatterns)
                    if (Directory.EnumerateFiles(d, pat, PathUtil.Shallow).Any()) return pat.TrimStart('*');
            }
        }
        catch (Exception swallowed) { Log.Swallowed(swallowed); }
        return null;
    }
}
