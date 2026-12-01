using DeepUninstaller.Core.Inventory;
using DeepUninstaller.Core.Matching;
using DeepUninstaller.Core.Models;
using DeepUninstaller.Core.Online;
using DeepUninstaller.Core.Orphans;
using DeepUninstaller.Core.Scanners;
using DeepUninstaller.Core.Util;
using Microsoft.Win32;
using Xunit;

namespace DeepUninstaller.Core.Tests;

/// <summary>Cliente falso: devolve respostas prontas por trecho da URL. Nenhum teste usa a internet de verdade.</summary>
internal sealed class FakeClient : IOnlineClient
{
    public Dictionary<string, string> Texts { get; } = new();
    public Dictionary<string, byte[]> Bytes { get; } = new();
    public List<string> Requested { get; } = new();
    public bool Offline { get; set; }

    public Task<OnlineResponse<string>> GetStringAsync(string url, CancellationToken ct)
    {
        Requested.Add(url);
        if (Offline) return Task.FromResult(OnlineResponse<string>.Offline);
        var hit = Texts.FirstOrDefault(kv => url.Contains(kv.Key));
        return Task.FromResult(hit.Key is null ? new OnlineResponse<string>(true, 404, "") : new OnlineResponse<string>(true, 200, hit.Value));
    }

    public Task<OnlineResponse<byte[]>> GetBytesAsync(string url, int maxBytes, CancellationToken ct)
    {
        Requested.Add(url);
        if (Offline) return Task.FromResult(OnlineResponse<byte[]>.Offline);
        var hit = Bytes.FirstOrDefault(kv => url.Contains(kv.Key));
        return Task.FromResult(hit.Key is null ? new OnlineResponse<byte[]>(true, 404, Array.Empty<byte>()) : new OnlineResponse<byte[]>(true, 200, hit.Value));
    }

    public Task<bool> DownloadFileAsync(string url, string destination, IProgress<string>? progress, CancellationToken ct) => Task.FromResult(false);
}

public class PathTemplateTests
{
    [Fact]
    public void ExpandsKnownPlaceholders()
    {
        var p = PathTemplate.ExpandFile("<winAppData>/TestGame/saves");
        Assert.Equal(Path.Combine(KnownDirs.Roaming, "TestGame", "saves"), p);
        Assert.Equal(Path.Combine(KnownDirs.UserProfile, "Zomboid"), PathTemplate.ExpandFile("<home>/Zomboid"));
        Assert.Equal(Path.Combine(KnownDirs.Documents, "My Games", "Foo"), PathTemplate.ExpandFile("<winDocuments>/My Games/Foo"));
    }

    [Theory]
    [InlineData("<winAppData>/../Windows")]        // sai da pasta
    [InlineData("<winAppData>/*")]                  // apagaria o AppData inteiro
    [InlineData("<winAppData>/*/saves")]            // curinga logo no 1º nível
    [InlineData("<winDir>/system32/x")]             // marcador não suportado
    [InlineData("<root>/steam/x")]
    [InlineData("//servidor/share/x")]               // UNC
    [InlineData("C:/Windows/System32/x")]           // fora das raízes de dados do usuário
    [InlineData("<home>/Documents")]                // pasta essencial
    [InlineData("<home>")]
    [InlineData("<winLocalAppData>/Microsoft/Foo")] // área da Microsoft
    [InlineData("%SystemRoot%/x")]
    [InlineData("<base>/x")]                         // sem pasta de instalação conhecida
    [InlineData("")]
    public void RejectsUnsafeTemplates(string tpl) => Assert.Null(PathTemplate.ExpandFile(tpl));

    [Fact]
    public void BaseDirIsAllowedWhenKnown()
    {
        var baseDir = @"C:\Jogos\MeuJogo";
        Assert.Equal(@"C:\Jogos\MeuJogo\saves", PathTemplate.ExpandFile("<base>/saves", baseDir, "MeuJogo"));
    }

    [Theory]
    [InlineData("HKEY_CURRENT_USER/SOFTWARE/Studio/Game", @"HKCU\Software\Studio\Game")]
    [InlineData("HKEY_LOCAL_MACHINE/SOFTWARE/Studio/Game", @"HKLM\SOFTWARE\Studio\Game")]
    [InlineData("HKEY_LOCAL_MACHINE/SOFTWARE/Wow6432Node/Studio/Game", @"HKLM\SOFTWARE\Wow6432Node\Studio\Game")]
    public void ExpandsRegistry(string tpl, string expected) => Assert.Equal(expected, PathTemplate.ExpandRegistry(tpl));

    [Theory]
    [InlineData("HKEY_CURRENT_USER/SOFTWARE/Valve")]                 // só 1 nível
    [InlineData("HKEY_CURRENT_USER/SOFTWARE/Studio")]
    [InlineData("HKEY_LOCAL_MACHINE/SOFTWARE/Microsoft/Windows")]    // área da Microsoft
    [InlineData("HKEY_CURRENT_USER/SOFTWARE/*/Game")]                // curinga
    [InlineData("HKEY_LOCAL_MACHINE/SYSTEM/CurrentControlSet/Services/x")]
    [InlineData("HKEY_CLASSES_ROOT/Foo/Bar")]
    [InlineData("HKEY_CURRENT_USER/SOFTWARE/Classes/Foo")]
    [InlineData("HKEY_LOCAL_MACHINE/SOFTWARE/Wow6432Node/Studio")]   // Wow6432Node não conta como nível
    public void RejectsUnsafeRegistry(string tpl) => Assert.Null(PathTemplate.ExpandRegistry(tpl));

    [Fact]
    public void GlobResolvesOnlyExistingPaths()
    {
        var root = Path.Combine(Path.GetTempPath(), "du_glob_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "uid1", "Saves"));
        Directory.CreateDirectory(Path.Combine(root, "uid2"));
        try
        {
            var found = PathTemplate.ResolveExisting(Path.Combine(root, "*", "Saves")).ToList();
            Assert.Single(found);
            Assert.EndsWith(@"uid1\Saves", found[0]);
            Assert.Empty(PathTemplate.ResolveExisting(Path.Combine(root, "nao-existe")));
        }
        finally { Directory.Delete(root, true); }
    }
}

public class LudusaviTests
{
    private const string Yaml = """
        ---
        "Test Game":
          files:
            "<winAppData>/TestGame/saves":
              tags:
                - save
              when:
                - os: windows
            "<home>/.linuxonly":
              tags:
                - config
              when:
                - os: linux
            "<root>/steam/x":
              tags:
                - save
            "<winLocalAppData>/TestGame/config.ini":
              tags:
                - config
          registry:
            HKEY_CURRENT_USER/SOFTWARE/Studio/TestGame:
              tags:
                - config
          installDir:
            TestGame: {}
          steam:
            id: 123456
        "Only Id":
          steam:
            id: 1
        """;

    [Fact]
    public void BuildsIndexKeepingOnlyWindowsDataLocations()
    {
        var sw = new StringWriter();
        var n = LudusaviSource.BuildIndex(new StringReader(Yaml), sw);
        Assert.Equal(1, n);                      // "Only Id" não tem locais de dados
        var game = System.Text.Json.JsonSerializer.Deserialize<GameEntry>(sw.ToString().Trim())!;
        Assert.Equal("Test Game", game.Name);
        Assert.Equal("123456", game.Steam);
        Assert.Contains("TestGame", game.InstallDirs);
        Assert.Equal(2, game.Files.Count);       // o do Linux e o <root> ficaram de fora
        Assert.Contains(game.Files, f => f[0] == "<winAppData>/TestGame/saves" && f[1] == "s");
        Assert.Contains(game.Files, f => f[0].EndsWith("config.ini") && f[1] == "c");
        Assert.Single(game.Registry);
    }

    [Fact]
    public void FindsByStoreIdAndNameAndConvertsToSafePaths()
    {
        var folder = Path.Combine(Path.GetTempPath(), "du_cache_" + Guid.NewGuid().ToString("N"));
        var cache = new OnlineCache(folder);
        try
        {
            var idx = LudusaviSource.IndexPath(cache);
            Directory.CreateDirectory(Path.GetDirectoryName(idx)!);
            var sw = new StringWriter();
            LudusaviSource.BuildIndex(new StringReader(Yaml), sw);
            File.WriteAllText(idx, sw.ToString());

            var byId = new InstalledApp { Id = "steam:123456", Name = "Qualquer Nome", Source = AppSource.Steam, StoreId = "123456" };
            var byName = new InstalledApp { Id = "x", Name = "Test Game", Source = AppSource.Programa };
            var none = new InstalledApp { Id = "y", Name = "Outro Jogo Totalmente Diferente", Source = AppSource.Programa };
            Assert.NotNull(LudusaviSource.Find(cache, byId));
            Assert.NotNull(LudusaviSource.Find(cache, byName));
            Assert.Null(LudusaviSource.Find(cache, none));

            var paths = LudusaviSource.ToPaths(LudusaviSource.Find(cache, byId)!, byId);
            Assert.Contains(paths, p => p.Path == Path.Combine(KnownDirs.Roaming, "TestGame", "saves") && p.Category == FindingCategory.Saves);
            Assert.Contains(paths, p => p.Kind == FindingKind.RegistryKey && p.Path == @"HKCU\Software\Studio\TestGame");
        }
        finally { try { Directory.Delete(folder, true); } catch { } }
    }
}

public class WikidataTests
{
    private static FakeClient Fake()
    {
        var c = new FakeClient();
        c.Texts["wbsearchentities"] = """
            {"search":[
              {"id":"Q111","label":"Project Zomboid","description":"2013 open world survival horror video game"},
              {"id":"Q222","label":"Project Zomboid","description":"species of plant"}]}
            """;
        c.Texts["ids=Q111&props=claims"] = """
            {"entities":{"Q111":{"claims":{
               "P856":[{"mainsnak":{"datavalue":{"value":"https://projectzomboid.com/"}}}],
               "P154":[{"mainsnak":{"datavalue":{"value":"Zomboid logo.png"}}}],
               "P178":[{"mainsnak":{"datavalue":{"value":{"entity-type":"item","id":"Q999"}}}}]}}}}
            """;
        c.Texts["ids=Q999&props=labels"] = """{"entities":{"Q999":{"labels":{"en":{"value":"The Indie Stone"}}}}}""";
        return c;
    }

    private static OnlineCache TempCache(out string folder)
    {
        folder = Path.Combine(Path.GetTempPath(), "du_wd_" + Guid.NewGuid().ToString("N"));
        return new OnlineCache(folder);
    }

    [Fact]
    public async Task PicksTheSoftwareEntryAndReadsWebsiteAndDeveloper()
    {
        var cache = TempCache(out var folder);
        try
        {
            var info = await WikidataSource.LookupAsync(Fake(), cache, "Project Zomboid", CancellationToken.None);
            Assert.NotNull(info);
            Assert.Equal("Q111", info!.Id);
            Assert.Equal("https://projectzomboid.com/", info.Website);
            Assert.Equal("The Indie Stone", info.Developer);
            Assert.Equal("Zomboid logo.png", info.LogoFile);
        }
        finally { try { Directory.Delete(folder, true); } catch { } }
    }

    [Fact]
    public async Task RejectsEntriesThatAreNotSoftware()
    {
        var cache = TempCache(out var folder);
        try
        {
            var c = new FakeClient();
            c.Texts["wbsearchentities"] = """{"search":[{"id":"Q5","label":"Notepad","description":"genus of plants"}]}""";
            Assert.Null(await WikidataSource.LookupAsync(c, cache, "Notepad", CancellationToken.None));
        }
        finally { try { Directory.Delete(folder, true); } catch { } }
    }

    [Fact]
    public async Task OfflineReturnsNullAndIsNotCached()
    {
        var cache = TempCache(out var folder);
        try
        {
            var c = new FakeClient { Offline = true };
            Assert.Null(await WikidataSource.LookupAsync(c, cache, "Project Zomboid", CancellationToken.None));
            // Voltou a internet: a resposta "não achei" NÃO pode ter ficado guardada.
            var info = await WikidataSource.LookupAsync(Fake(), cache, "Project Zomboid", CancellationToken.None);
            Assert.NotNull(info);
        }
        finally { try { Directory.Delete(folder, true); } catch { } }
    }

    [Fact]
    public async Task SecondLookupComesFromCache()
    {
        var cache = TempCache(out var folder);
        try
        {
            var c = Fake();
            await WikidataSource.LookupAsync(c, cache, "Project Zomboid", CancellationToken.None);
            var before = c.Requested.Count;
            var again = await WikidataSource.LookupAsync(c, cache, "Project Zomboid", CancellationToken.None);
            Assert.NotNull(again);
            Assert.Equal(before, c.Requested.Count);
        }
        finally { try { Directory.Delete(folder, true); } catch { } }
    }

    [Fact]
    public void IconSniffOnlyAcceptsRealImages()
    {
        var png = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 0, 0, 0, 0, 0 };
        var html = System.Text.Encoding.UTF8.GetBytes("<html><script>alert(1)</script></html>");
        var svg = System.Text.Encoding.UTF8.GetBytes("<svg xmlns='http://www.w3.org/2000/svg'><script/></svg>");
        Assert.Equal(".png", IconSource.Sniff(png));
        Assert.Null(IconSource.Sniff(html));
        Assert.Null(IconSource.Sniff(svg));
    }

    [Fact]
    public async Task IconIsFetchedAndSavedOnlyWhenItIsAnImage()
    {
        var cache = TempCache(out var folder);
        try
        {
            var c = new FakeClient();
            c.Bytes["faviconV2"] = System.Text.Encoding.UTF8.GetBytes("<html>nao sou imagem</html>");
            Assert.Null(await IconSource.FetchAsync(c, cache, "Meu App", "https://exemplo.com/", null, CancellationToken.None));
            Assert.Null(cache.FindIcon("Meu App"));

            c.Bytes["faviconV2"] = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3, 4, 5, 6, 7, 8 };
            cache.Clear();
            var path = await IconSource.FetchAsync(c, cache, "Meu App", "https://exemplo.com/", null, CancellationToken.None);
            Assert.NotNull(path);
            Assert.True(File.Exists(path));
        }
        finally { try { Directory.Delete(folder, true); } catch { } }
    }
}

public class PortableTests
{
    private static string Tmp()
    {
        var p = Path.Combine(Path.GetTempPath(), "du_portable_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(p);
        return p;
    }

    private static void Exe(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new byte[] { 0x4D, 0x5A, 0, 0 });
    }

    [Fact]
    public void FindsLooseProgramsAndIgnoresInstallersAndCodeProjects()
    {
        var root = Tmp();
        try
        {
            Exe(Path.Combine(root, "FerramentaA", "FerramentaA.exe"));
            Exe(Path.Combine(root, "SoInstalador", "setup.exe"));
            Exe(Path.Combine(root, "Projeto", "Projeto.exe"));
            Directory.CreateDirectory(Path.Combine(root, "Projeto", ".git"));
            Exe(Path.Combine(root, "Jogos", "JogoB", "bin", "JogoB.exe"));

            var found = PortableInventory.Load(new List<InstalledApp>(), new[] { root });
            bool Has(string dir) => found.Any(a => string.Equals(a.InstallLocation, Path.Combine(root, dir), StringComparison.OrdinalIgnoreCase));
            Assert.True(Has("FerramentaA"), "pasta com exe deve ser achada");
            Assert.True(Has(Path.Combine("Jogos", "JogoB")), "Jogo\\bin\\jogo.exe deve resultar em 'JogoB', não em 'bin'");
            Assert.False(Has("SoInstalador"), "pasta só com instalador não é programa");
            Assert.False(Has("Projeto"), "projeto de código (.git) não é programa");
            Assert.All(found.Where(a => a.InstallLocation != null && a.InstallLocation.StartsWith(root, StringComparison.OrdinalIgnoreCase)),
                a => Assert.Equal(AppSource.Portatil, a.Source));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void FolderOfAnInstalledProgramIsNotLoose()
    {
        var root = Tmp();
        try
        {
            Exe(Path.Combine(root, "JaInstalado", "x.exe"));
            Exe(Path.Combine(root, "Solto", "solto.exe"));
            var installed = new List<InstalledApp>
            {
                new() { Id = "a", Name = "Ja Instalado", Source = AppSource.Programa, InstallLocation = Path.Combine(root, "JaInstalado") }
            };
            var found = PortableInventory.Load(installed, new[] { root });
            Assert.DoesNotContain(found, a => string.Equals(a.InstallLocation, Path.Combine(root, "JaInstalado"), StringComparison.OrdinalIgnoreCase));
            Assert.Contains(found, a => string.Equals(a.InstallLocation, Path.Combine(root, "Solto"), StringComparison.OrdinalIgnoreCase));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void Rot13DecodesUserAssistNames()
    {
        Assert.Equal(@"C:\Users\x\foo.exe", RunHistory.Rot13(@"P:\Hfref\k\sbb.rkr"));
    }

    [Fact]
    public void PortableAppIsRemovedWithItsFolderAndNeverNeedsAnUninstaller()
    {
        var root = Tmp();
        try
        {
            Exe(Path.Combine(root, "MeuSolto", "MeuSolto.exe"));
            var app = new InstalledApp { Id = "p", Name = "MeuSolto", Source = AppSource.Portatil, InstallLocation = Path.Combine(root, "MeuSolto"), MainExePath = Path.Combine(root, "MeuSolto", "MeuSolto.exe") };
            Assert.False(DeepUninstaller.Core.Actions.NativeUninstaller.HasNativeUninstaller(app));
            var ev = EvidenceBuilder.Build(app, new List<InstalledApp>());
            var findings = ScanEngine.RunAsync(ev).GetAwaiter().GetResult();
            Assert.Contains(findings, f => f.Kind == FindingKind.Directory && f.Path == Path.Combine(root, "MeuSolto") && f.Category == FindingCategory.InstallFolder);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void SingleExeWithoutFolderBecomesAFileFinding()
    {
        var root = Tmp();
        try
        {
            var exe = Path.Combine(root, "Soltinho.exe");
            Exe(exe);
            var app = new InstalledApp { Id = "p2", Name = "Soltinho", Source = AppSource.Portatil, MainExePath = exe };
            var ev = EvidenceBuilder.Build(app, new List<InstalledApp>());
            Assert.Contains(exe, ev.ExtraFiles);
            Assert.True(ev.References($"\"{exe}\" --tray"));
            var findings = ScanEngine.RunAsync(ev).GetAwaiter().GetResult();
            Assert.Contains(findings, f => f.Kind == FindingKind.File && f.Path == exe);
        }
        finally { Directory.Delete(root, true); }
    }
}

[Collection("registry")]
public class OrphanTests : IDisposable
{
    private const string Key = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\DUGhostZetaTest";

    public OrphanTests()
    {
        using var k = Registry.CurrentUser.CreateSubKey(Key);
        k.SetValue("DisplayName", "DUGhost Zeta Program");
        k.SetValue("Publisher", "DUGhostStudio");
        k.SetValue("InstallLocation", @"C:\DUGhostZetaNaoExiste\Programa");
        k.SetValue("UninstallString", @"""C:\DUGhostZetaNaoExiste\Programa\unins000.exe""");
    }

    public void Dispose() { try { Registry.CurrentUser.DeleteSubKeyTree(Key, false); } catch { } }

    [Fact]
    public void BrokenUninstallEntryBecomesAGhost()
    {
        var ghosts = OrphanFinder.FindGhosts(new List<InstalledApp>(), new List<InstalledApp>());
        var g = ghosts.FirstOrDefault(x => x.Name == "DUGhost Zeta Program");
        Assert.NotNull(g);
        Assert.Equal(AppSource.Removido, g!.Source);
        Assert.EndsWith("DUGhostZetaTest", g.UninstallKeyPath);
        Assert.NotEmpty(g.GhostProofs);
    }

    [Fact]
    public void ProgramThatIsInstalledAgainIsNotAGhost()
    {
        var live = new List<InstalledApp> { new() { Id = "l", Name = "DUGhost Zeta Program", Source = AppSource.Programa } };
        var ghosts = OrphanFinder.FindGhosts(live, new List<InstalledApp>());
        Assert.DoesNotContain(ghosts, x => x.Name == "DUGhost Zeta Program");
    }

    [Fact]
    public async Task GhostFindingsAreNeverPreSelected()
    {
        var g = OrphanFinder.FindGhosts(new List<InstalledApp>(), new List<InstalledApp>()).First(x => x.Name == "DUGhost Zeta Program");
        var ev = EvidenceBuilder.Build(g, new List<InstalledApp>());
        var findings = await ScanEngine.RunAsync(ev);
        Assert.Contains(findings, f => f.Kind == FindingKind.RegistryKey && f.Path.EndsWith("DUGhostZetaTest"));
        Assert.All(findings, f => Assert.False(f.SuggestedSelected));
    }

    [Fact]
    public void MissingFolderMustBeUnderAContainerAndDiskPresent()
    {
        var containers = OrphanFinder.Containers();
        // Pasta que sumiu logo abaixo de Program Files: é um programa desinstalado.
        var gone = Path.Combine(KnownDirs.ProgramFiles, "DUNaoExisteMesmo_" + Guid.NewGuid().ToString("N"));
        Assert.Equal(gone, OrphanFinder.MissingAppFolder(Path.Combine(gone, "app", "x.exe"), containers));
        // Exe sumiu mas a pasta continua (atualização de versão): não é desinstalação.
        Assert.Null(OrphanFinder.MissingAppFolder(Path.Combine(KnownDirs.ProgramFiles, "x.exe"), containers));
        // Dentro de WindowsApps: nunca.
        Assert.Null(OrphanFinder.MissingAppFolder(Path.Combine(KnownDirs.ProgramFiles, "WindowsApps", "Foo_1.0", "foo.exe"), containers));
        // Disco que não existe: não conta como "sumiu".
        Assert.False(OrphanFinder.Missing(@"Q:\\pasta\\x.exe") && !Directory.Exists(@"Q:\"));
    }
}

public class LiveSameNameTests
{
    [Fact]
    public async Task GhostLeftoverWithTheNameOfALiveProgramIsDangerousNotSafe()
    {
        // Cenário do Bloodborne: o programa instalado agora tem um .exe com o mesmo nome do que foi removido antes.
        var liveDir = Path.Combine(Path.GetTempPath(), "du_live_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(liveDir);
        File.WriteAllBytes(Path.Combine(liveDir, "DUBloodTest.exe"), new byte[] { 0x4D, 0x5A, 0, 0 });
        var shared = Path.Combine(KnownDirs.Roaming, "DUBloodTest");
        Directory.CreateDirectory(shared);
        File.WriteAllText(Path.Combine(shared, "save.dat"), "x");
        try
        {
            var live = new InstalledApp { Id = "live", Name = "DUPortableLive", Source = AppSource.Portatil, InstallLocation = liveDir, MainExePath = Path.Combine(liveDir, "DUBloodTest.exe") };
            var ghost = new InstalledApp { Id = "ghost:x", Name = "DUBloodTest", Source = AppSource.Removido, InstallLocation = @"C:\DUAntigoNaoExiste\DUBloodTest" };
            var ev = EvidenceBuilder.Build(ghost, new List<InstalledApp> { live });
            Assert.Contains(ev.Warnings, w => w.Contains("programa instalado com nome parecido"));
            var findings = await ScanEngine.RunAsync(ev);
            var f = findings.FirstOrDefault(x => x.Path == shared);
            Assert.NotNull(f);
            Assert.Equal(RiskLevel.Dangerous, f!.Risk);
            Assert.False(f.SuggestedSelected);
        }
        finally { Directory.Delete(liveDir, true); Directory.Delete(shared, true); }
    }

    [Fact]
    public async Task GhostLeftoverWithoutAnyLiveNamesakeStaysAttentionNotDangerous()
    {
        var folder = Path.Combine(KnownDirs.Roaming, "DUSemHomonimo");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "a.dat"), "x");
        try
        {
            var ghost = new InstalledApp { Id = "ghost:y", Name = "DUSemHomonimo", Source = AppSource.Removido, InstallLocation = @"C:\DUAntigoNaoExiste2\DUSemHomonimo" };
            var ev = EvidenceBuilder.Build(ghost, new List<InstalledApp>());
            var f = (await ScanEngine.RunAsync(ev)).First(x => x.Path == folder);
            Assert.NotEqual(RiskLevel.Dangerous, f.Risk);
        }
        finally { Directory.Delete(folder, true); }
    }
}

public class WebFindingTests
{
    [Fact]
    public void MergeKeepsFromWebOnlyWhenNoLocalSourceConfirmed()
    {
        var web = new Finding { Kind = FindingKind.Directory, Path = @"C:\x\Foo", FromWeb = true, Confidence = 90 };
        var local = new Finding { Kind = FindingKind.Directory, Path = @"C:\x\Foo", FromWeb = false, Confidence = 80 };
        var merged = ScanEngine.Merge(new List<Finding> { web, local });
        Assert.Single(merged);
        Assert.False(merged[0].FromWeb);

        var web2 = new Finding { Kind = FindingKind.Directory, Path = @"C:\x\Bar", FromWeb = true, Confidence = 90 };
        var web3 = new Finding { Kind = FindingKind.Directory, Path = @"C:\x\Bar", FromWeb = true, Confidence = 90 };
        Assert.True(ScanEngine.Merge(new List<Finding> { web2, web3 })[0].FromWeb);
    }

    [Fact]
    public async Task DocumentedPathsAreFoundButNeverPreSelected()
    {
        var dir = Path.Combine(KnownDirs.Roaming, "DUWebDocTest_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "a.sav"), "x");
        try
        {
            var app = new InstalledApp { Id = "w", Name = "DUWebDocTest Program", Source = AppSource.Programa };
            var ev = EvidenceBuilder.Build(app, new List<InstalledApp>());
            ev.OnlinePaths.Add(new DocumentedPath(FindingKind.Directory, dir, FindingCategory.UserData, "teste"));
            var findings = await ScanEngine.RunAsync(ev);
            var f = findings.FirstOrDefault(x => x.Path == dir);
            Assert.NotNull(f);
            Assert.True(f!.FromWeb);
            Assert.False(f.SuggestedSelected);
        }
        finally { Directory.Delete(dir, true); }
    }
}

public class FolderAuditTests
{
    [Fact]
    public async Task ClassifiesFoldersByProgramAndMarksUnknownOnesAsPossibleWaste()
    {
        var root = Path.Combine(Path.GetTempPath(), "du_audit_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(Path.Combine(root, "DUAppInstalado"));
        File.WriteAllText(Path.Combine(root, "DUAppInstalado", "a.dat"), "x");
        Directory.CreateDirectory(Path.Combine(root, "DUAppInstaladoCache"));          // começa com o nome do programa → parecida
        File.WriteAllText(Path.Combine(root, "DUAppInstaladoCache", "b.dat"), "xx");
        Directory.CreateDirectory(Path.Combine(root, "DUPastaSemDono"));
        File.WriteAllText(Path.Combine(root, "DUPastaSemDono", "c.dat"), new string('x', 5000));
        Directory.CreateDirectory(Path.Combine(root, "DUPastaVazia"));
        try
        {
            var app = new InstalledApp { Id = "i", Name = "DUAppInstalado", Source = AppSource.Programa, Publisher = "DUEstudioFicticio" };
            var entries = await FolderAudit.ScanAsync(new[] { FolderAudit.CustomRoot(root) }, new List<InstalledApp> { app }, new List<InstalledApp>());
            FolderEntry E(string n) => entries.First(e => e.Name == n);

            Assert.Equal(FolderAssoc.Installed, E("DUAppInstalado").Assoc);
            Assert.Equal("DUAppInstalado", E("DUAppInstalado").Program);
            Assert.Equal(RiskLevel.Dangerous, E("DUAppInstalado").Finding.Risk);         // dados de programa instalado: perigoso

            Assert.Equal(FolderAssoc.Likely, E("DUAppInstaladoCache").Assoc);
            Assert.Equal(RiskLevel.Caution, E("DUAppInstaladoCache").Finding.Risk);

            var orphan = E("DUPastaSemDono");
            Assert.Equal(FolderAssoc.Unknown, orphan.Assoc);
            Assert.True(orphan.SizeBytes >= 5000);
            Assert.Equal(RiskLevel.Caution, orphan.Finding.Risk);
            Assert.False(orphan.Finding.IsBlocked);

            Assert.True(E("DUPastaVazia").IsEmpty);
            Assert.Equal(FolderAssoc.Unknown, E("DUPastaVazia").Assoc);

            // Ordem: certeza alta de ser inútil primeiro (a vazia). A pasta com dados recém-criados NÃO pode ser "certeza alta".
            Assert.Equal("DUPastaVazia", entries[0].Name);
            Assert.Equal(UselessCertainty.High, entries[0].Usage!.Certainty);
            Assert.NotEqual(UselessCertainty.High, orphan.Usage!.Certainty);
        }
        finally { Directory.Delete(root, true); }
    }

    /// <summary>O identificador decide pelo que há no PC, não por listas de nomes: nome "comum" de fabricante não é sistema.</summary>
    [Fact]
    public async Task IdentifiesOwnersByEvidenceInsteadOfNameLists()
    {
        var root = Path.Combine(Path.GetTempPath(), "du_ident_" + Guid.NewGuid().ToString("N")[..8]);
        void Dir(string rel, string? file = null)
        {
            var d = Path.Combine(root, rel); Directory.CreateDirectory(d);
            if (file != null) File.WriteAllText(Path.Combine(d, file), "x");
        }
        Dir("Riot Games", "cfg.json");                       // nome do fabricante (antes: "Sistema")
        Dir(@"Contoso Games\Contoso Racer", "save.dat");     // pasta de fabricante: a subpasta é de um programa instalado
        Dir(@"Acme\AcmeApp", "acme.dat");                    // programa instalado AQUI dentro
        Dir("AMDToolInstaladoX", "a.dat");                   // começa com "amd", mas é um programa instalado (antes: "Sistema")
        Dir("NVIDIA", "shader.bin");                         // fabricante de driver sem programa ligado → driver, protegido
        Dir("cache", "c.bin");                               // nome genérico (antes: "Sistema")
        Dir("data", "d.bin");
        Dir("instalador123.tmp", "t.bin");                   // temporário de instalador (antes: "Sistema")
        Dir("MicrosoftAlgumaCoisaX", "m.bin");               // nome da Microsoft sem prova de programa → sistema
        Dir("MeuProjeto", "MeuProjeto.sln");                 // projeto do usuário: não é sobra de programa
        try
        {
            var apps = new List<InstalledApp>
            {
                new() { Id = "v", Name = "VALORANT", Publisher = "Riot Games, Inc", Source = AppSource.Programa },
                new() { Id = "c", Name = "Contoso Racer", Publisher = "Contoso Interactive", Source = AppSource.Programa },
                new() { Id = "a", Name = "Acme Studio Pro", Publisher = "Acme Corp", Source = AppSource.Programa, InstallLocation = Path.Combine(root, "Acme", "AcmeApp") },
                new() { Id = "x", Name = "AMDToolInstaladoX", Publisher = "Fornecedor Qualquer", Source = AppSource.Programa },
            };
            var entries = await FolderAudit.ScanAsync(new[] { FolderAudit.CustomRoot(root) }, apps, new List<InstalledApp>());
            FolderEntry E(string n) => entries.First(e => e.Name == n);

            Assert.Equal(FolderAssoc.Installed, E("Riot Games").Assoc);
            Assert.Equal("VALORANT", E("Riot Games").Program);

            Assert.NotEqual(FolderAssoc.System, E("Contoso Games").Assoc);
            Assert.Equal("Contoso Racer", E("Contoso Games").Program);
            Assert.Contains(E("Contoso Games").Proofs, p => p.Contains("Contoso Racer"));

            Assert.Equal(FolderAssoc.Installed, E("Acme").Assoc);
            Assert.Equal("Acme Studio Pro", E("Acme").Program);

            Assert.Equal(FolderAssoc.Installed, E("AMDToolInstaladoX").Assoc);

            Assert.Equal(FolderAssoc.System, E("NVIDIA").Assoc);
            Assert.Equal("driver NVIDIA", E("NVIDIA").Program);

            foreach (var generic in new[] { "cache", "data", "instalador123.tmp" })
                Assert.Equal(FolderAssoc.Unknown, E(generic).Assoc);

            Assert.Equal(FolderAssoc.System, E("MicrosoftAlgumaCoisaX").Assoc);

            var proj = E("MeuProjeto");
            Assert.Equal(FolderAssoc.Unknown, proj.Assoc);
            Assert.True(proj.IsUserContent);
            Assert.NotEqual(UselessCertainty.High, proj.Usage!.Certainty);

            // Toda classificação vem com as provas que a justificam.
            Assert.All(entries, e => Assert.NotEmpty(e.Proofs));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void RegistryKeyOwnerIsTheVendorBelowSoftware()
    {
        Assert.Equal("Riot Games", ReferenceIndex.VendorOfKey(@"HKCU\Software\Riot Games\Riot Client"));
        Assert.Equal("Valve", ReferenceIndex.VendorOfKey(@"HKLM\SOFTWARE\WOW6432Node\Valve\Steam"));
        Assert.Null(ReferenceIndex.VendorOfKey(@"HKCU\Software\Microsoft\Windows"));
    }

    [Fact]
    public async Task SystemFoldersAreNeverSelectableTargets()
    {
        var entries = await FolderAudit.ScanAsync(new[] { FolderAudit.DefaultRoots()[1] }, new List<InstalledApp>(), new List<InstalledApp>());
        var ms = entries.FirstOrDefault(e => e.Name.Equals("Microsoft", StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(ms);
        Assert.Equal(FolderAssoc.System, ms!.Assoc);
        Assert.Equal(RiskLevel.Dangerous, ms.Finding.Risk);
    }
}

[Collection("registry")]
public class UsageAnalyzerTests
{
    private static string NewRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "du_usage_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);
        return root;
    }

    private static async Task<FolderEntry> ScanOne(string root, string name)
    {
        var list = await FolderAudit.ScanAsync(new[] { FolderAudit.CustomRoot(root) }, new List<InstalledApp>(), new List<InstalledApp>());
        return list.First(e => e.Name == name);
    }

    [Fact]
    public async Task OldUntouchedFolderWithNoReferencesIsHighCertaintyUseless()
    {
        var root = NewRoot();
        try
        {
            var dir = Path.Combine(root, "DUAntigaSemUso"); Directory.CreateDirectory(dir);
            var f = Path.Combine(dir, "dados.bin"); File.WriteAllText(f, new string('x', 2000));
            File.SetLastWriteTimeUtc(f, DateTime.UtcNow.AddDays(-800)); Directory.SetLastWriteTimeUtc(dir, DateTime.UtcNow.AddDays(-800));
            var e = await ScanOne(root, "DUAntigaSemUso");
            Assert.NotNull(e.Usage);
            Assert.Equal(UselessCertainty.High, e.Usage!.Certainty);
            Assert.Contains(e.Usage.Signals, s => s.Kind == SignalKind.Dormant);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task RecentlyModifiedFolderIsNeverHighCertainty()
    {
        var root = NewRoot();
        try
        {
            var dir = Path.Combine(root, "DURecente"); Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "agora.log"), "x");   // modificado agora
            var e = await ScanOne(root, "DURecente");
            Assert.NotEqual(UselessCertainty.High, e.Usage!.Certainty);
            Assert.Contains(e.Usage.Signals, s => s.Kind == SignalKind.RecentlyModified);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task FolderWithAStartupEntryPointingIntoItIsInUse()
    {
        var root = NewRoot();
        const string runKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string valName = "DUUsageTestRun";
        try
        {
            var dir = Path.Combine(root, "DUComInicializacao"); Directory.CreateDirectory(dir);
            var exe = Path.Combine(dir, "app.exe"); File.WriteAllBytes(exe, new byte[] { 0x4D, 0x5A, 0, 0 });
            File.SetLastWriteTimeUtc(exe, DateTime.UtcNow.AddDays(-900));
            using (var k = Registry.CurrentUser.CreateSubKey(runKey)) k.SetValue(valName, $"\"{exe}\" --tray");
            var e = await ScanOne(root, "DUComInicializacao");
            Assert.Equal(UselessCertainty.InUse, e.Usage!.Certainty);
            Assert.Contains(e.Usage.Signals, s => s.Kind == SignalKind.ActiveReference);
            Assert.Equal(RiskLevel.Dangerous, e.Finding.Risk);   // na revisão, só com desbloqueio
        }
        finally
        {
            try { using var k = Registry.CurrentUser.OpenSubKey(runKey, true); k?.DeleteValue(valName, false); } catch { }
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task EmptyFolderIsHighCertainty()
    {
        var root = NewRoot();
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "DUVaziaTotal"));
            var e = await ScanOne(root, "DUVaziaTotal");
            Assert.Equal(UselessCertainty.High, e.Usage!.Certainty);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void ReferenceIndexExtractsPathsFromCommandLinesAndFindsThemByFolder()
    {
        var ix = new ReferenceIndex();
        ix.AddText(@"""C:\Program Files\DUFoo\bar.exe"" --minimized /x", "teste", strong: true);
        ix.AddText(@"C:\Users\Alguem\AppData\Local\DUBaz\run.exe -silent", "teste2", strong: true);
        Assert.NotEmpty(ix.Find(@"C:\Program Files\DUFoo"));
        Assert.NotEmpty(ix.Find(@"C:\Users\Alguem\AppData\Local\DUBaz"));
        Assert.Empty(ix.Find(@"C:\Program Files\OutraCoisa"));
        Assert.False(ix.Find(@"C:\Program Files\DUFoo")[0].TargetExists);   // arquivo fictício: referência "quebrada"
    }

    [Fact]
    public void FolderStatsMeasuresSizeCountsAndNewestFile()
    {
        var root = NewRoot();
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "sub"));
            File.WriteAllText(Path.Combine(root, "a.exe"), "12345");
            File.WriteAllText(Path.Combine(root, "sub", "b.dll"), "123");
            var newest = Path.Combine(root, "sub", "c.txt"); File.WriteAllText(newest, "1");
            File.SetLastWriteTimeUtc(Path.Combine(root, "a.exe"), DateTime.UtcNow.AddDays(-5));
            var st = FolderStats.Walk(root);
            Assert.Equal(3, st.Files); Assert.Equal(1, st.Exes); Assert.Equal(1, st.Dlls); Assert.Equal(9, st.Size);
            Assert.True((DateTime.UtcNow - st.NewestWriteUtc).TotalMinutes < 5);
            Assert.Contains(newest, st.SampleFiles);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task RestartManagerSeesAnotherProcessHoldingAFileOpen()
    {
        var root = NewRoot();
        var file = Path.Combine(root, "aberto.txt");
        System.Diagnostics.Process? p = null;
        try
        {
            // Um processo FILHO mantém o arquivo aberto (o próprio programa de teste é ignorado de propósito).
            p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c ping -n 12 127.0.0.1 > \"{file}\"") { CreateNoWindow = true, UseShellExecute = false });
            await Task.Delay(1500);
            var users = LiveUse.ProcessesUsing(new[] { file });
            Assert.NotEmpty(users);
            Assert.NotEmpty(UsageAnalyzer.InUseRightNow(root));
        }
        finally
        {
            try { p?.Kill(true); } catch { }
            await Task.Delay(300);
            try { Directory.Delete(root, true); } catch { }
        }
    }
}

[Collection("registry")]
public class ToolsAndFilesTests
{
    [Fact]
    public void KnownFoldersRecognizeToolsSecretsAndBackups()
    {
        Assert.Equal(KnownKind.Secret, KnownFolders.Lookup(".ssh")!.Kind);
        Assert.Equal(KnownKind.Tool, KnownFolders.Lookup(".windows-mcp")!.Kind);
        Assert.Contains("windowsmcp", KnownFolders.Lookup(".windows-mcp-custom")!.Probes);
        Assert.Equal(KnownKind.Personal, KnownFolders.Lookup("Documentos")!.Kind);
        Assert.Equal(KnownKind.Tool, KnownFolders.LookupFile(".claude.json")!.Kind);
        Assert.Equal(KnownKind.Cache, KnownFolders.LookupFile(".claude.json.bak-windows-mcp")!.Kind);
        Assert.True(KnownFolders.IsWindowsProfileFile("NTUSER.DAT"));
        Assert.True(KnownFolders.IsWindowsProfileFile("ntuser.dat.LOG1"));
        Assert.False(KnownFolders.IsWindowsProfileFile("meuarquivo.txt"));
        Assert.Null(KnownFolders.Lookup("PastaQualquerDoUsuario"));
    }

    [Fact]
    public async Task ClaudeMcpConfigAssociatesAndProtectsTheFoldersItUses()
    {
        var profile = Path.Combine(Path.GetTempPath(), "du_profile_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(profile);
        try
        {
            var mcpDir = Path.Combine(profile, ".mcp-custom"); Directory.CreateDirectory(mcpDir);
            var server = Path.Combine(mcpDir, "server.py"); File.WriteAllText(server, "print(1)");
            File.SetLastWriteTimeUtc(server, DateTime.UtcNow.AddDays(-900));
            Directory.CreateDirectory(Path.Combine(profile, ".windows-mcp")); File.WriteAllText(Path.Combine(profile, ".windows-mcp", "cfg.json"), "{}");
            Directory.CreateDirectory(Path.Combine(profile, ".ssh")); File.WriteAllText(Path.Combine(profile, ".ssh", "id_rsa"), "x");
            var json = "{\"mcpServers\":{\"windows-mcp\":{\"command\":\"uvx\",\"args\":[\"windows-mcp\"]},\"meu\":{\"command\":\"python\",\"args\":[\""
                       + server.Replace("\\", "\\\\") + "\"]}}}";
            File.WriteAllText(Path.Combine(profile, ".claude.json"), json);
            var oldLog = Path.Combine(profile, "lixo.log"); File.WriteAllText(oldLog, "x"); File.SetLastWriteTimeUtc(oldLog, DateTime.UtcNow.AddDays(-800));
            var oldFoto = Path.Combine(profile, "foto.jpg"); File.WriteAllText(oldFoto, "x"); File.SetLastWriteTimeUtc(oldFoto, DateTime.UtcNow.AddDays(-800));

            var list = await FolderAudit.ScanAsync(new[] { FolderAudit.CustomRoot(profile) }, new List<InstalledApp>(), new List<InstalledApp>(), profileDir: profile);
            FolderEntry E(string n) => list.First(e => e.Name == n);

            // Servidor MCP citado no .claude.json por CAMINHO → usado.
            Assert.Equal(UselessCertainty.InUse, E(".mcp-custom").Usage!.Certainty);
            Assert.Contains(E(".mcp-custom").Usage!.Signals, s => s.Text.Contains(".claude.json"));
            // Ferramenta conhecida e citada na configuração → associada (não "sem dono").
            Assert.NotEqual(FolderAssoc.Unknown, E(".windows-mcp").Assoc);
            Assert.NotEqual(FolderAssoc.Unknown, E(".windows-mcp").Assoc);
            // Credenciais: nunca sugerir.
            Assert.Equal(FolderAssoc.System, E(".ssh").Assoc);
            // Arquivos soltos entram na lista.
            Assert.True(E(".claude.json").IsFile);
            Assert.True(E("lixo.log").IsFile);
            Assert.Equal(UselessCertainty.High, E("lixo.log").Usage!.Certainty);            // antigo, sem dono, sem uso
            Assert.Equal(FindingKind.File, E("lixo.log").Finding.Kind);
            Assert.NotEqual(UselessCertainty.High, E("foto.jpg").Usage!.Certainty);        // arquivo pessoal: nunca "certeza alta"
        }
        finally { Directory.Delete(profile, true); }
    }

    [Fact]
    public void ConfigIndexSeparatesExplicitServerPathsFromPlainMentions()
    {
        var profile = Path.Combine(Path.GetTempPath(), "du_cfg_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(profile);
        try
        {
            File.WriteAllText(Path.Combine(profile, ".claude.json"),
                @"{""mcpServers"":{""x"":{""command"":""node"",""args"":[""C:\\Users\\Alguem\\.minhaferramenta\\run.js""]}},""history"":[""C:\\Users\\Alguem\\antigo""]}");
            var ix = ConfigIndex.Build(profile);
            Assert.Contains(ix.Texts, t => t.Strong && t.Text.Contains(".minhaferramenta"));
            Assert.Contains(ix.Texts, t => !t.Strong);                                       // o arquivo todo, como citação fraca
            Assert.True(ix.Mentions.ContainsKey("minhaferramenta") || ix.Mentions.Keys.Any(k => k.Contains("minhaferramenta")));
            Assert.NotNull(ix.FindMention(".minhaferramenta"));
        }
        finally { Directory.Delete(profile, true); }
    }

    [Fact]
    public void RunningCommandLinesAreReadable()
    {
        var lines = LiveUse.RunningCommandLines();
        Assert.NotEmpty(lines);
        Assert.Contains(lines, l => l.cmd.Length > 0);
    }
}
