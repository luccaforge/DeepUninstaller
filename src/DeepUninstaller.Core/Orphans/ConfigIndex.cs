using System.Text.Json;
using System.Text.RegularExpressions;
using DeepUninstaller.Core.Util;

namespace DeepUninstaller.Core.Orphans;

/// <summary>
/// Lê os arquivos de configuração das ferramentas do usuário (.claude.json, claude_desktop_config.json, mcp.json, config.toml, .gitconfig,
/// perfis do PowerShell…) para descobrir quem usa o quê: nomes citados ("windows-mcp") e caminhos apontados (args dos servidores MCP).
/// </summary>
public sealed class ConfigIndex
{
    /// <summary>Texto de configuração que aponta caminhos. Strong = configuração explícita de uso (ex.: servidores MCP), não histórico.</summary>
    public sealed record ConfigText(string Text, string Source, bool Strong);

    /// <summary>nome citado (compacto) → arquivo que cita.</summary>
    public Dictionary<string, string> Mentions { get; } = new();
    public List<ConfigText> Texts { get; } = new();
    public int FilesRead { get; private set; }

    private static readonly Regex TokenRx = new(@"[A-Za-z0-9][A-Za-z0-9._-]{4,59}", RegexOptions.Compiled);
    private static readonly HashSet<string> Noise = new()
    {
        "command", "version", "enabled", "disabled", "description", "default", "package", "packages", "include", "include", "model", "models",
        "options", "settings", "theme", "editor", "false", "string", "number", "object", "array", "source", "sources", "target", "output",
        "global", "project", "projects", "history", "history", "analytics", "firstStartTime", "numStartups", "installMethod", "autoUpdates",
    };

    public static ConfigIndex Build(string? profileDir = null)
    {
        var profile = profileDir ?? KnownDirs.UserProfile;
        var ix = new ConfigIndex();
        foreach (var (file, label) in Discover(profile))
        {
            try
            {
                var fi = new FileInfo(file);
                var max = file.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? 8_000_000 : 1_500_000;
                if (!fi.Exists || fi.Length == 0 || fi.Length > max) continue;
                var text = File.ReadAllText(file);
                ix.FilesRead++;
                ix.AddMentions(text, label);
                if (file.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) ix.AddJsonPaths(text, label);
                else ix.Texts.Add(new ConfigText(text, label, Strong: true));
            }
            catch (Exception swallowed) { Log.Swallowed(swallowed); }
        }
        return ix;
    }

    private static bool ConfigLike(string file)
    {
        var name = Path.GetFileName(file);
        if (name.Contains("history", StringComparison.OrdinalIgnoreCase) || name.Contains("cache", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".log", StringComparison.OrdinalIgnoreCase)) return false;
        var ext = Path.GetExtension(file).ToLowerInvariant();
        if (ext is ".json" or ".toml" or ".yaml" or ".yml" or ".ini" or ".cfg" or ".conf" or ".config" or ".xml" or ".ps1" or ".sh" or ".bat" or ".cmd" or ".rc") return true;
        return name.StartsWith('.') && ext.Length == 0;   // .gitconfig, .npmrc, .bashrc…
    }

    private static IEnumerable<(string file, string label)> Discover(string profile)
    {
        // 1) arquivos soltos na raiz do perfil (.claude.json, .gitconfig, .npmrc…)
        foreach (var f in PathUtil.Files(profile)) if (ConfigLike(f)) yield return (f, Path.GetFileName(f));
        // 2) arquivos de configuração no 1º nível das pastas com ponto (.claude\settings.json, .cursor\mcp.json…)
        foreach (var d in PathUtil.Dirs(profile).Where(d => PathUtil.Leaf(d).StartsWith('.')))
            foreach (var f in PathUtil.Files(d)) if (ConfigLike(f)) yield return (f, $"{PathUtil.Leaf(d)}\\{Path.GetFileName(f)}");
        // 3) configurações de editores/agentes no AppData
        foreach (var rel in new[] { "Claude", @"Code\User", @"Cursor\User", @"Windsurf\User", "Codex", "Zed" })
        {
            var dir = Path.Combine(KnownDirs.Roaming, rel);
            foreach (var f in PathUtil.Files(dir, "*.json")) yield return (f, $"{rel}\\{Path.GetFileName(f)}");
        }
        // 4) perfis do PowerShell
        foreach (var rel in new[] { "PowerShell", "WindowsPowerShell" })
            foreach (var f in PathUtil.Files(Path.Combine(KnownDirs.Documents, rel), "*.ps1")) yield return (f, $"{rel}\\{Path.GetFileName(f)}");
    }

    private void AddMentions(string text, string source)
    {
        foreach (Match m in TokenRx.Matches(text.Length > 3_000_000 ? text[..3_000_000] : text))
        {
            var c = TextNorm.Compact(m.Value);
            if (c.Length < 5 || Noise.Contains(c) || c.All(char.IsDigit)) continue;
            if (!c.Any(char.IsLetter)) continue;
            Mentions.TryAdd(c, source);
        }
    }

    /// <summary>JSON: o que está dentro de "mcpServers"/"servers" é uso explícito (forte); o resto do arquivo é só citação fraca.</summary>
    private void AddJsonPaths(string json, string source)
    {
        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            var strong = new List<string>();
            Collect(doc.RootElement, false, strong, 0);
            foreach (var s in strong) Texts.Add(new ConfigText(s, source + L.T(" (servidor MCP/ferramenta)"), Strong: true));
        }
        catch (Exception swallowed) { Log.Swallowed(swallowed); }
        if (json.Length <= 2_000_000) Texts.Add(new ConfigText(json.Replace(@"\\", @"\"), source, Strong: false));
    }

    private static void Collect(JsonElement e, bool inside, List<string> strong, int depth)
    {
        if (depth > 12) return;
        switch (e.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var p in e.EnumerateObject())
                    Collect(p.Value, inside || p.Name is "mcpServers" or "servers" or "mcp" or "mcp_servers", strong, depth + 1);
                break;
            case JsonValueKind.Array:
                foreach (var i in e.EnumerateArray()) Collect(i, inside, strong, depth + 1);
                break;
            case JsonValueKind.String:
                if (inside && e.GetString() is { Length: > 3 } s) strong.Add(s);
                break;
        }
    }

    /// <summary>Procura o nome da pasta (sem o ponto) entre os nomes citados nas configurações. Devolve (arquivo, exato?).</summary>
    public (string source, bool exact)? FindMention(string folderName)
    {
        var n = TextNorm.Compact(folderName);
        if (n.Length < 5) return null;
        if (Mentions.TryGetValue(n, out var src)) return (src, true);
        foreach (var (t, s) in Mentions)
            if (t.Length >= 6 && n.Length >= 6 && (n.Contains(t) || t.Contains(n)) && Math.Min(t.Length, n.Length) * 10 >= Math.Max(t.Length, n.Length) * 6)
                return (s, false);
        return null;
    }
}
