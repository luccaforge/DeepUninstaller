using System.Text.Json;
using System.Text.Json.Serialization;
using DeepUninstaller.Core.Matching;
using DeepUninstaller.Core.Models;
using DeepUninstaller.Core.Util;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;

namespace DeepUninstaller.Core.Online;

/// <summary>Uma linha do índice local: um jogo e os locais onde ele guarda saves/configurações.</summary>
public sealed class GameEntry
{
    [JsonPropertyName("n")] public string Name { get; set; } = "";
    [JsonPropertyName("c")] public string Compact { get; set; } = "";
    [JsonPropertyName("s")] public string? Steam { get; set; }
    [JsonPropertyName("g")] public string? Gog { get; set; }
    [JsonPropertyName("d")] public List<string> InstallDirs { get; set; } = new();
    /// <summary>[modelo, "s"=save | "c"=config]</summary>
    [JsonPropertyName("f")] public List<string[]> Files { get; set; } = new();
    [JsonPropertyName("r")] public List<string[]> Registry { get; set; } = new();
}

/// <summary>
/// Lista pública de locais de saves/configurações de jogos (Ludusavi Manifest, feita a partir do PCGamingWiki).
/// É baixada UMA vez (~18 MB), convertida num índice compacto e consultada localmente — nenhum nome de programa seu sai do PC.
/// (A API do próprio PCGamingWiki bloqueia acessos automáticos, por isso usamos esta lista.)
/// </summary>
public static class LudusaviSource
{
    public const string ManifestUrl = "https://raw.githubusercontent.com/mtkennerly/ludusavi-manifest/master/data/manifest.yaml";
    public static readonly TimeSpan MaxAge = TimeSpan.FromDays(60);
    private static readonly SemaphoreSlim BuildLock = new(1);

    public static string IndexPath(OnlineCache cache) => Path.Combine(cache.Folder, "ludusavi", "index.jsonl");

    public static bool HasFreshIndex(OnlineCache cache)
    {
        try
        {
            var f = new FileInfo(IndexPath(cache));
            return f.Exists && f.Length > 1000 && DateTime.UtcNow - f.LastWriteTimeUtc < MaxAge;
        }
        catch { return false; }
    }

    public static bool HasAnyIndex(OnlineCache cache) => File.Exists(IndexPath(cache));

    /// <summary>Garante que existe um índice recente. Devolve true se há um índice utilizável (novo ou antigo).</summary>
    public static async Task<bool> EnsureIndexAsync(IOnlineClient client, OnlineCache cache, IProgress<string>? progress, CancellationToken ct)
    {
        if (HasFreshIndex(cache)) return true;
        await BuildLock.WaitAsync(ct);
        try
        {
            if (HasFreshIndex(cache)) return true;
            var dir = Path.GetDirectoryName(IndexPath(cache))!;
            Directory.CreateDirectory(dir);
            var yaml = Path.Combine(dir, "manifest.yaml");
            progress?.Report("Baixando a lista de saves dos jogos (só na primeira vez)…");
            if (!await client.DownloadFileAsync(ManifestUrl, yaml, progress, ct)) return HasAnyIndex(cache);
            progress?.Report("Preparando a lista de saves dos jogos…");
            var tmp = IndexPath(cache) + ".tmp";
            var count = await Task.Run(() => BuildIndex(yaml, tmp), ct);
            try { File.Delete(yaml); } catch { }
            if (count < 100) { try { File.Delete(tmp); } catch { } return HasAnyIndex(cache); }
            File.Move(tmp, IndexPath(cache), true);
            return true;
        }
        catch (OperationCanceledException) { throw; }
        catch { return HasAnyIndex(cache); }
        finally { BuildLock.Release(); }
    }

    // ---------------- Conversão YAML → índice ----------------

    private sealed class Frame { public bool IsMap; public bool ExpectKey = true; public string? Key; }

    private sealed class Pending
    {
        public string Template = "";
        public List<string> Tags = new();
        public int WhenCount, WhenWithoutOs;
        public bool WindowsOs, WhenHasOs;
        public bool Applies => WhenCount == 0 || WhenWithoutOs > 0 || WindowsOs;
    }

    /// <summary>Lê o YAML em fluxo (sem montar a árvore inteira na memória) e escreve uma linha JSON por jogo que tenha locais de dados.</summary>
    internal static int BuildIndex(string yamlPath, string outPath)
    {
        using var reader = new StreamReader(yamlPath);
        using var writer = new StreamWriter(outPath, false, new System.Text.UTF8Encoding(false));
        return BuildIndex(reader, writer);
    }

    internal static int BuildIndex(TextReader yaml, TextWriter output)
    {
        var parser = new Parser(yaml);
        var stack = new List<Frame>();
        GameEntry? g = null;
        Pending? cur = null;
        string? gameName = null;
        int written = 0;

        void ValueDone() { if (stack.Count > 0 && stack[^1].IsMap) stack[^1].ExpectKey = true; }
        string? K(int level) => level < stack.Count ? stack[level].Key : null;

        while (parser.MoveNext())
        {
            switch (parser.Current)
            {
                case Scalar sc:
                {
                    var top = stack.Count > 0 ? stack[^1] : null;
                    if (top is { IsMap: true, ExpectKey: true })
                    {
                        top.Key = sc.Value; top.ExpectKey = false;
                        int depth = stack.Count;
                        if (depth == 1) gameName = sc.Value;
                        else if (g != null && depth == 3 && K(1) == "installDir") g.InstallDirs.Add(sc.Value);
                        else if (g != null && depth == 3 && K(1) is "files" or "registry") cur = new Pending { Template = sc.Value };
                        else if (cur != null && depth == 6 && K(3) == "when" && sc.Value == "os") cur.WhenHasOs = true;
                    }
                    else
                    {
                        int depth = stack.Count;
                        if (g != null)
                        {
                            if (depth == 3 && K(1) == "steam" && K(2) == "id") g.Steam = sc.Value;
                            else if (depth == 3 && K(1) == "gog" && K(2) == "id") g.Gog = sc.Value;
                            else if (cur != null && depth == 5 && K(3) == "tags") cur.Tags.Add(sc.Value);
                            else if (cur != null && depth == 6 && K(3) == "when" && K(5) == "os" && sc.Value.Equals("windows", StringComparison.OrdinalIgnoreCase)) cur.WindowsOs = true;
                        }
                        ValueDone();
                    }
                    break;
                }
                case MappingStart:
                    if (g != null && cur != null && stack.Count == 5 && K(3) == "when") { cur.WhenCount++; cur.WhenHasOs = false; }
                    stack.Add(new Frame { IsMap = true });
                    if (stack.Count == 2 && gameName != null) { g = new GameEntry { Name = gameName, Compact = TextNorm.Compact(gameName) }; cur = null; }
                    break;
                case SequenceStart:
                    stack.Add(new Frame { IsMap = false });
                    break;
                case MappingEnd:
                {
                    int depth = stack.Count;                       // antes de remover
                    if (g != null && cur != null && depth == 6 && K(3) == "when" && !cur.WhenHasOs) cur.WhenWithoutOs++;
                    if (g != null && cur != null && depth == 4 && K(1) is "files" or "registry")
                    {
                        var tpl = cur.Template;
                        var bad = tpl.Contains("<root>") || tpl.Contains("<winDir>") || tpl.Contains("<storeGameId>") || tpl.Contains("<xdg");
                        if (cur.Applies && !bad)
                        {
                            var item = new[] { tpl, cur.Tags.Contains("save") ? "s" : "c" };
                            (K(1) == "files" ? g.Files : g.Registry).Add(item);
                        }
                        cur = null;
                    }
                    if (depth == 2 && g != null)
                    {
                        if (g.Files.Count + g.Registry.Count > 0) { output.WriteLine(JsonSerializer.Serialize(g)); written++; }
                        g = null;
                    }
                    stack.RemoveAt(stack.Count - 1);
                    ValueDone();
                    break;
                }
                case SequenceEnd:
                    stack.RemoveAt(stack.Count - 1);
                    ValueDone();
                    break;
            }
        }
        return written;
    }

    // ---------------- Consulta ----------------

    /// <summary>Procura o jogo no índice local: pelo id da Steam/GOG, pelo nome ou pelo nome da pasta de instalação.</summary>
    public static GameEntry? Find(OnlineCache cache, InstalledApp app)
    {
        var path = IndexPath(cache);
        if (!File.Exists(path)) return null;
        var nameKeys = TextNorm.NameVariants(app.Name).Where(n => n.Length >= 4).ToList();
        var leaf = app.InstallLocation != null ? PathUtil.Leaf(app.InstallLocation) : null;
        var leafCompact = TextNorm.Compact(leaf);
        GameEntry? byDir = null;
        try
        {
            foreach (var line in File.ReadLines(path))
            {
                bool idHit = (app.Source == AppSource.Steam && app.StoreId != null && line.Contains($"\"s\":\"{app.StoreId}\""))
                          || (app.Source == AppSource.Gog && app.StoreId != null && line.Contains($"\"g\":\"{app.StoreId}\""));
                bool nameHit = !idHit && nameKeys.Any(n => line.Contains($"\"c\":\"{n}\""));
                if (idHit || nameHit)
                {
                    var e = JsonSerializer.Deserialize<GameEntry>(line);
                    if (e != null) return e;
                }
                else if (byDir is null && leaf is { Length: >= 4 } && leafCompact.Length >= 4 && line.Contains($"\"{leaf}\"", StringComparison.OrdinalIgnoreCase))
                {
                    var e = JsonSerializer.Deserialize<GameEntry>(line);
                    if (e != null && e.InstallDirs.Any(d => d.Equals(leaf, StringComparison.OrdinalIgnoreCase))) byDir = e;
                }
            }
        }
        catch { }
        return byDir;
    }

    /// <summary>Converte o jogo achado em caminhos concretos e VALIDADOS (PathTemplate rejeita o que não for dado do usuário).</summary>
    public static List<DocumentedPath> ToPaths(GameEntry e, InstalledApp app)
    {
        var result = new List<DocumentedPath>();
        var baseDir = PathUtil.Normalize(app.InstallLocation);
        var gameDir = baseDir != null ? PathUtil.Leaf(baseDir) : e.InstallDirs.FirstOrDefault();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in e.Files)
        {
            var p = PathTemplate.ExpandFile(f[0], baseDir, gameDir);
            if (p is null || !seen.Add(p)) continue;
            // Dentro da pasta de instalação já é coberto pela pasta do jogo.
            if (baseDir != null && PathUtil.IsUnderOrEqual(p, baseDir)) continue;
            var cat = f[1] == "s" ? FindingCategory.Saves : FindingCategory.UserData;
            result.Add(new DocumentedPath(FindingKind.Directory, p, cat, "lista pública de saves (PCGamingWiki)"));
        }
        foreach (var r in e.Registry)
        {
            var p = PathTemplate.ExpandRegistry(r[0]);
            if (p is null || !seen.Add(p)) continue;
            result.Add(new DocumentedPath(FindingKind.RegistryKey, p, FindingCategory.Registry, "lista pública de saves (PCGamingWiki)"));
        }
        return result;
    }
}
