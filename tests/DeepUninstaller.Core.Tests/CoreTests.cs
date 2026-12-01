using DeepUninstaller.Core.Actions;
using DeepUninstaller.Core.Matching;
using DeepUninstaller.Core.Models;
using DeepUninstaller.Core.Scanners;
using DeepUninstaller.Core.Util;
using Microsoft.Win32;

namespace DeepUninstaller.Core.Tests;

public class VdfTests
{
    [Fact]
    public void ParsesAppManifest()
    {
        const string text = """
        "AppState"
        {
            "appid"		"108600"
            "name"		"Project Zomboid"
            "installdir"		"ProjectZomboid"
            // comentário
            "UserConfig" { "language" "brazilian" }
        }
        """;
        var st = Vdf.Parse(text).Node("AppState")!;
        Assert.Equal("108600", st.Get("appid"));
        Assert.Equal("ProjectZomboid", st.Get("installdir"));
        Assert.Equal("brazilian", st.Node("UserConfig")!.Get("language"));
    }

    [Fact]
    public void ParsesLibraryFoldersWithEscapes()
    {
        const string text = "\"libraryfolders\" { \"0\" { \"path\" \"C:\\\\Program Files (x86)\\\\Steam\" } \"1\" { \"path\" \"D:\\\\SteamLibrary\" } }";
        var lf = Vdf.Parse(text).Node("libraryfolders")!;
        Assert.Equal(@"D:\SteamLibrary", lf.Node("1")!.Get("path"));
        Assert.Equal(@"C:\Program Files (x86)\Steam", lf.Node("0")!.Get("path"));
    }
}

public class TextAndPathTests
{
    [Theory]
    [InlineData("Counter-Strike 2", "counterstrike2")]
    [InlineData("Recomeço – App", "recomecoapp")]
    [InlineData("HWiNFO® 64", "hwinfo64")]
    public void Compact(string input, string expected) => Assert.Equal(expected, TextNorm.Compact(input));

    [Fact]
    public void NameVariantsStripVersionAndArch()
    {
        var v = TextNorm.NameVariants("7-Zip 23.01 (x64)").ToList();
        Assert.Contains("7zip", v);
        var w = TextNorm.NameVariants("WinRAR 7.23 (64-bit)").ToList();
        Assert.Contains("winrar", w);
    }

    [Fact]
    public void PublisherVariantsStripCorporateSuffix()
    {
        Assert.Contains("valve", TextNorm.PublisherVariants("Valve Corporation"));
        Assert.Contains("riotgames", TextNorm.PublisherVariants("Riot Games, Inc."));
    }

    [Theory]
    [InlineData("\"C:\\Program Files\\App\\unins000.exe\" /SILENT", @"C:\Program Files\App\unins000.exe")]
    [InlineData(@"C:\Program Files\App\app.exe,0", @"C:\Program Files\App\app.exe")]
    [InlineData(@"C:\Program Files\My App\uninstall.exe /S", @"C:\Program Files\My App\uninstall.exe")]
    public void ExtractExePath(string cmd, string expected) => Assert.Equal(expected, PathUtil.ExtractExePath(cmd));

    [Fact]
    public void ReferencesRequiresPathBoundary()
    {
        var dirs = new[] { @"C:\Games\Foo" };
        Assert.True(PathUtil.References(@"""C:\Games\Foo\foo.exe"" -x", dirs));
        Assert.True(PathUtil.References(@"c:\games\foo", dirs));
        Assert.False(PathUtil.References(@"C:\Games\FooBar\x.exe", dirs));
    }

    [Fact]
    public void PackGuidMatchesMsiFormat() =>
        Assert.Equal("BE6A2F54A6E4E254396C7A4C1C1C4B3D", RegUtil.PackGuid("{45F2A6EB-4E6A-452E-93C6-A7C4C1C1B4D3}"));

    [Theory]
    [InlineData(@"C:\Riot Games\VALORANT\live", "valorant")]
    [InlineData(@"C:\Program Files\BraveSoftware\Brave-Browser\Application", "bravebrowser")]
    [InlineData(@"C:\Program Files\Cheat Engine", "cheatengine")]
    public void MeaningfulLeafSkipsGenericNames(string dir, string expected) =>
        Assert.Equal(expected, EvidenceBuilder.MeaningfulLeaf(dir));
}

public class MatchingTests
{
    private static Evidence Ev(string name, string? publisher = null, string? dir = null, params InstalledApp[] others)
    {
        var app = new InstalledApp { Id = "t", Name = name, Publisher = publisher, InstallLocation = dir };
        return EvidenceBuilder.Build(app, others.Append(app).ToList());
    }

    [Fact]
    public void ExactNameIsStrongMatch()
    {
        var ev = Ev("Cheat Engine 7.7", "Cheat Engine", @"C:\Program Files\Cheat Engine");
        var m = NameMatcher.MatchName("Cheat Engine", ev, false)!;
        Assert.True(m.Confidence >= 80);
    }

    [Fact]
    public void GenericFolderNamesNeverMatch()
    {
        var ev = Ev("Microsoft Thing", "Microsoft Corporation");
        Assert.Null(NameMatcher.MatchName("Microsoft", ev, false));
        Assert.Null(NameMatcher.MatchName("Temp", ev, false));
    }

    [Fact]
    public void FolderOfAnotherInstalledAppIsDangerous()
    {
        var other = new InstalledApp { Id = "o", Name = "ELDEN RING NIGHTREIGN" };
        var ev = Ev("ELDEN RING", "FromSoftware", null, other);
        var m = NameMatcher.MatchName("ELDEN RING NIGHTREIGN", ev, false)!;
        Assert.NotNull(m);
        var f = new Finding { Kind = FindingKind.Directory, Path = @"C:\Users\x\AppData\Roaming\ELDEN RING NIGHTREIGN", Category = FindingCategory.UserData, Confidence = m.Confidence };
        RiskClassifier.Classify(f, ev);
        Assert.Equal(RiskLevel.Dangerous, f.Risk);
    }

    [Fact]
    public void SystemFoldersAreBlocked()
    {
        var ev = Ev("Foo");
        foreach (var p in new[] { KnownDirs.Windows, KnownDirs.ProgramFiles, KnownDirs.Roaming, @"C:\" })
        {
            var f = new Finding { Kind = FindingKind.Directory, Path = p, Confidence = 100 };
            RiskClassifier.Classify(f, ev);
            Assert.True(f.IsBlocked, p);
        }
    }

    [Fact]
    public void SavesAreNeverPreselected()
    {
        var ev = Ev("Foo Game");
        var f = new Finding { Kind = FindingKind.Directory, Path = @"C:\Users\x\Documents\Foo Game", Category = FindingCategory.Saves, Confidence = 100 };
        RiskClassifier.Classify(f, ev);
        Assert.Equal(RiskLevel.Caution, f.Risk);
    }

    [Fact]
    public void ComponentNeverRemovesHostFolder()
    {
        var obs = new InstalledApp { Id = "obs", Name = "OBS Studio", InstallLocation = @"C:\Program Files\obs-studio" };
        var ev = Ev("StreamElements SE.Live", "StreamElements", @"C:\Program Files\obs-studio", obs);
        Assert.Empty(ev.InstallDirs);                       // a pasta do OBS não é "pasta de instalação" do plugin
        Assert.Single(ev.HostDirs);
        var host = new Finding { Kind = FindingKind.Directory, Path = @"C:\Program Files\obs-studio", Category = FindingCategory.InstallFolder, Confidence = 100 };
        RiskClassifier.Classify(host, ev);
        Assert.True(host.IsBlocked);
        var plugin = new Finding { Kind = FindingKind.File, Path = @"C:\Program Files\obs-studio\obs-plugins4bit\streamelements.dll", Category = FindingCategory.InstallFolder, Confidence = 90, IsComponentFile = true };
        RiskClassifier.Classify(plugin, ev);
        Assert.Equal(RiskLevel.Safe, plugin.Risk);
    }

    [Fact]
    public void HostRemovalTakesComponentAlong()
    {
        var se = new InstalledApp { Id = "se", Name = "StreamElements SE.Live", InstallLocation = @"C:\Program Files\obs-studio" };
        var ev = Ev("OBS Studio", "OBS Project", @"C:\Program Files\obs-studio", se);
        Assert.Contains("StreamElements SE.Live", ev.HostedComponents);
        var f = new Finding { Kind = FindingKind.Directory, Path = @"C:\Program Files\obs-studio", Category = FindingCategory.InstallFolder, Confidence = 100 };
        RiskClassifier.Classify(f, ev);
        Assert.Equal(RiskLevel.Safe, f.Risk);
    }

    [Fact]
    public void PluginInSubfolderBelongsToHost()
    {
        var plugin = new InstalledApp { Id = "p", Name = "Super Plugin", InstallLocation = @"C:\Program Files\HostApp\plugins\Super Plugin" };
        var ev = Ev("Super Plugin", "X", @"C:\Program Files\HostApp\plugins\Super Plugin",
            new InstalledApp { Id = "h", Name = "HostApp", InstallLocation = @"C:\Program Files\HostApp" });
        Assert.Contains(@"C:\Program Files\HostApp\plugins\Super Plugin", ev.InstallDirs);
        var f = new Finding { Kind = FindingKind.Directory, Path = @"C:\Program Files\HostApp", Confidence = 80 };
        RiskClassifier.Classify(f, ev);
        Assert.Equal(RiskLevel.Dangerous, f.Risk);
        _ = plugin;
    }

    [Fact]
    public void CollapseRemovesChildrenOfFoundFolder()
    {
        var parent = new Finding { Kind = FindingKind.Directory, Path = @"C:\A\App", Category = FindingCategory.UserData, Confidence = 90 };
        var child = new Finding { Kind = FindingKind.Directory, Path = @"C:\A\App\Cache", Category = FindingCategory.UserData, Confidence = 80 };
        var sibling = new Finding { Kind = FindingKind.Directory, Path = @"C:\A\AppOther", Category = FindingCategory.UserData, Confidence = 80 };
        var result = ScanEngine.Collapse(new() { parent, child, sibling });
        Assert.Contains(parent, result);
        Assert.Contains(sibling, result);
        Assert.DoesNotContain(child, result);
    }

    [Fact]
    public void MergeKeepsHighestConfidenceAndAllReasons()
    {
        var a = new Finding { Kind = FindingKind.File, Path = @"C:\x.lnk", Confidence = 70 }; a.Reasons.Add("nome");
        var b = new Finding { Kind = FindingKind.File, Path = @"c:\X.lnk", Confidence = 95 }; b.Reasons.Add("alvo");
        var m = Assert.Single(ScanEngine.Merge(new() { a, b }));
        Assert.Equal(95, m.Confidence);
        Assert.Contains("nome", m.Reasons);
    }
}

public class QuarantineTests
{
    [Fact]
    public void FileAndRegistryRoundTrip()
    {
        var dir = Path.Combine(Path.GetTempPath(), "DU_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(dir, "sub"));
        File.WriteAllText(Path.Combine(dir, "sub", "a.txt"), "olá");
        var keyPath = @"HKCU\Software\DeepUninstallerTest_" + Guid.NewGuid().ToString("N")[..8];
        using (var k = Registry.CurrentUser.CreateSubKey(keyPath[5..]))
        {
            k.SetValue("str", "valor");
            k.SetValue("num", 42, RegistryValueKind.DWord);
            k.SetValue("multi", new[] { "a", "b" }, RegistryValueKind.MultiString);
            k.CreateSubKey("child")!.SetValue("x", "y");
        }

        var findings = new List<Finding>
        {
            new() { Kind = FindingKind.Directory, Path = dir, Confidence = 100 },
            new() { Kind = FindingKind.RegistryValue, Path = keyPath, ValueName = "multi", Confidence = 100 },
            new() { Kind = FindingKind.RegistryKey, Path = keyPath + @"\child", Confidence = 100 },
        };
        var s = QuarantineManager.Execute("Teste", findings, dryRun: false);
        try
        {
            Assert.All(s.Items, i => Assert.Equal(ItemStatus.Done, i.Status));
            Assert.False(Directory.Exists(dir));
            Assert.False(RegUtil.Exists(keyPath + @"\child"));
            using (var k = RegUtil.Open(keyPath)) Assert.Null(k!.GetValue("multi"));

            var errors = QuarantineManager.Restore(s);
            Assert.Empty(errors);
            Assert.Equal("olá", File.ReadAllText(Path.Combine(dir, "sub", "a.txt")));
            Assert.Equal("y", RegUtil.GetString(keyPath + @"\child", "x"));
            using (var k = RegUtil.Open(keyPath)) Assert.Equal(new[] { "a", "b" }, (string[])k!.GetValue("multi")!);
            Assert.False(Directory.Exists(s.Folder)); // sessão totalmente restaurada é limpa
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
            Registry.CurrentUser.DeleteSubKeyTree(keyPath[5..], false);
            QuarantineManager.Purge(s);
        }
    }

    [Fact]
    public void DryRunTouchesNothing()
    {
        var file = Path.GetTempFileName();
        var s = QuarantineManager.Execute("Teste", new[] { new Finding { Kind = FindingKind.File, Path = file, Confidence = 100 } }, dryRun: true);
        Assert.True(File.Exists(file));
        Assert.Equal(ItemStatus.Simulated, s.Items[0].Status);
        File.Delete(file);
    }

    [Fact]
    public void BlockedItemsAreNeverProcessed()
    {
        var file = Path.GetTempFileName();
        var s = QuarantineManager.Execute("Teste", new[] { new Finding { Kind = FindingKind.File, Path = file, Confidence = 100, IsBlocked = true } }, dryRun: false);
        Assert.Empty(s.Items);
        Assert.True(File.Exists(file));
        File.Delete(file);
        QuarantineManager.Purge(s);
    }

    [Fact]
    public async Task ZipBackupIncludesFilesAndIndex()
    {
        var dir = Path.Combine(Path.GetTempPath(), "DU_zip_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "save1.sav"), "progresso");
        var zip = dir + ".zip";
        var (files, skipped) = await ZipBackup.CreateAsync(zip, new[] { dir });
        Assert.Equal(1, files);
        Assert.Empty(skipped);
        using var z = System.IO.Compression.ZipFile.OpenRead(zip);
        Assert.Contains(z.Entries, e => e.FullName.EndsWith("save1.sav"));
        Assert.Contains(z.Entries, e => e.FullName.StartsWith("LEIA-ME"));
        z.Dispose();
        File.Delete(zip);
        Directory.Delete(dir, true);
    }
}

