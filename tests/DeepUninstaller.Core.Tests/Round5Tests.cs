using System.Security.Cryptography;
using System.Text;
using DeepUninstaller.Core.Actions;
using DeepUninstaller.Core.Inventory;
using DeepUninstaller.Core.Matching;
using DeepUninstaller.Core.Models;
using DeepUninstaller.Core.Online;
using DeepUninstaller.Core.Processes;
using DeepUninstaller.Core.Scanners;
using DeepUninstaller.Core.Util;
using Microsoft.Win32;
using Xunit;

namespace DeepUninstaller.Core.Tests;

public sealed class TempDir : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "DU5_" + Guid.NewGuid().ToString("N"));
    public TempDir() => Directory.CreateDirectory(Path);
    public string File(string rel, string content = "x")
    {
        var p = System.IO.Path.Combine(Path, rel);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(p)!);
        System.IO.File.WriteAllText(p, content);
        return p;
    }
    public void Dispose() { try { Directory.Delete(Path, true); } catch { } }
}

[Collection("registry")]
public class LooseProgramScanTests
{
    /// <summary>Um .exe solto, sem pasta própria, também precisa ter inicialização e MUICache encontrados.</summary>
    [Fact]
    public async Task FindsStartupAndMuiCacheOfLooseExe()
    {
        var name = "DuSolto" + Guid.NewGuid().ToString("N")[..8];
        using var tmp = new TempDir();
        var exe = tmp.File(name + ".exe");
        const string run = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string mui = @"Software\Classes\Local Settings\Software\Microsoft\Windows\Shell\MuiCache";
        try
        {
            using (var k = Registry.CurrentUser.CreateSubKey(run)) k.SetValue("ZZ" + name, $"\"{exe}\" /tray");
            using (var k = Registry.CurrentUser.CreateSubKey(mui)) k.SetValue(exe + ".FriendlyAppName", "Teste");
            var ev = new Evidence { App = new InstalledApp { Id = "t", Name = name, Source = AppSource.Portatil, MainExePath = exe } };
            ev.ExtraFiles.Add(exe);
            var found = await Task.Run(() => new RegistryScanner().Scan(ev, default).ToList());
            Assert.Contains(found, f => f.ValueName == "ZZ" + name && f.Path.EndsWith(@"\Run"));
            Assert.Contains(found, f => f.ValueName == exe + ".FriendlyAppName");
        }
        finally
        {
            using (var k = Registry.CurrentUser.OpenSubKey(run, true)) k?.DeleteValue("ZZ" + name, false);
            using (var k = Registry.CurrentUser.OpenSubKey(mui, true)) k?.DeleteValue(exe + ".FriendlyAppName", false);
        }
    }

    [Fact]
    public async Task FindsContextMenuButNeverTheWindowsKeyItself()
    {
        var name = "DuMenu" + Guid.NewGuid().ToString("N")[..8];
        using var tmp = new TempDir();
        var exe = tmp.File(name + @"\app.exe");
        var verb = $@"Software\Classes\Directory\shell\{name}";
        try
        {
            using (var k = Registry.CurrentUser.CreateSubKey(verb + @"\command")) k.SetValue(null, $"\"{exe}\" \"%1\"");
            var ev = new Evidence { App = new InstalledApp { Id = "t", Name = name } };
            ev.InstallDirs.Add(Path.GetDirectoryName(exe)!);
            var found = await Task.Run(() => new RegistryScanner().Scan(ev, default).ToList());
            Assert.Contains(found, f => f.Kind == FindingKind.RegistryKey && f.Path.Equals(@"HKCU\" + verb, StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(found, f => f.Path.EndsWith(@"\Classes\Directory", StringComparison.OrdinalIgnoreCase));
        }
        finally { Registry.CurrentUser.DeleteSubKeyTree(verb, false); }
    }
}

[Collection("registry")]
public class PathVariableTests
{
    [Fact]
    public void RemovesOneEntryAndPutsItBackInPlace()
    {
        const string sub = @"Software\DeepUninstallerTest_Path", key = @"HKCU\" + sub;
        const string original = @"%SystemRoot%\x;C:\App\bin;D:\outra coisa";
        try
        {
            using (var k = Registry.CurrentUser.CreateSubKey(sub)) k.SetValue("Path", original, RegistryValueKind.ExpandString);
            var pos = PathVariable.Remove(key, @"C:\App\bin");
            Assert.Equal(1, pos);
            Assert.Equal(new[] { @"%SystemRoot%\x", @"D:\outra coisa" }, PathVariable.Entries(key));
            PathVariable.Add(key, @"C:\App\bin", pos);
            PathVariable.Add(key, @"C:\App\bin", pos);   // repetir não duplica
            using var r = Registry.CurrentUser.OpenSubKey(sub)!;
            Assert.Equal(original, r.GetValue("Path", null, RegistryValueOptions.DoNotExpandEnvironmentNames));
            Assert.Equal(RegistryValueKind.ExpandString, r.GetValueKind("Path"));
            Assert.Throws<IOException>(() => PathVariable.Remove(key, @"C:\nao\existe"));
        }
        finally { Registry.CurrentUser.DeleteSubKeyTree(sub, false); }
    }
}

public class RestoreTests
{
    private static Finding Dir(string p, FindingCategory c = FindingCategory.UserData) => new() { Kind = FindingKind.Directory, Path = p, Category = c };

    [Fact]
    public void RestoresOnlyTheChosenItem()
    {
        using var t = new TempDir();
        t.File(@"um\a.txt", "a"); t.File(@"dois\b.txt", "b");
        string um = Path.Combine(t.Path, "um"), dois = Path.Combine(t.Path, "dois");
        var s = QuarantineManager.Execute("DU teste item", new[] { Dir(um), Dir(dois) }, false);
        try
        {
            Assert.Equal(2, s.DoneCount);
            Assert.Empty(QuarantineManager.Restore(s, null, s.Items.Where(i => i.OriginalPath == um).ToList()));
            Assert.True(File.Exists(Path.Combine(um, "a.txt")));
            Assert.False(Directory.Exists(dois));
            Assert.False(s.Restored);
            Assert.Empty(QuarantineManager.Restore(s));
            Assert.True(s.Restored);
            Assert.Equal("b", File.ReadAllText(Path.Combine(dois, "b.txt")));
        }
        finally { QuarantineManager.Purge(s); }
    }

    [Theory]
    [InlineData(RestoreConflict.MergeKeepCurrent, "novo", "antigo", "save (quarentena).dat")]
    [InlineData(RestoreConflict.MergePreferQuarantine, "antigo", "novo", "save (atual).dat")]
    public void MergeNeverLosesEitherVersion(RestoreConflict mode, string inPlace, string aside, string asideName)
    {
        using var t = new TempDir();
        var d = Path.Combine(t.Path, "Jogo");
        t.File(@"Jogo\save.dat", "antigo"); t.File(@"Jogo\sub\so-antigo.txt", "1"); t.File(@"Jogo\igual.txt", "=");
        var s = QuarantineManager.Execute("DU teste mescla", new[] { Dir(d) }, false);
        try
        {
            t.File(@"Jogo\save.dat", "novo"); t.File(@"Jogo\sub\so-novo.txt", "2"); t.File(@"Jogo\igual.txt", "=");
            Assert.Single(QuarantineManager.Restore(s));                 // sem escolher mesclar: não toca em nada
            Assert.Equal("novo", File.ReadAllText(Path.Combine(d, "save.dat")));
            Assert.True(QuarantineSession.Conflicts(s.Items[0]));
            Assert.Empty(QuarantineManager.Restore(s, null, null, mode));
            Assert.Equal(inPlace, File.ReadAllText(Path.Combine(d, "save.dat")));
            Assert.Equal(aside, File.ReadAllText(Path.Combine(d, asideName)));
            Assert.True(File.Exists(Path.Combine(d, "sub", "so-antigo.txt")) && File.Exists(Path.Combine(d, "sub", "so-novo.txt")));
            Assert.Equal(2, Directory.GetFiles(d, "save*").Length);
            Assert.Single(Directory.GetFiles(d, "igual*"));
            Assert.True(s.Restored);
        }
        finally { QuarantineManager.Purge(s); }
    }
}

public class ExpiryTests
{
    private static QuarantineSession S(int daysAgo, FindingCategory c) => new()
    { CreatedUtc = DateTime.UtcNow.AddDays(-daysAgo), Items = { new QuarantineItem { Status = ItemStatus.Done, Category = c } } };

    [Fact]
    public void SavesLastLongerAndKeepLongerWins()
    {
        var now = DateTime.UtcNow;
        Assert.True(QuarantineManager.ExpiresUtc(S(31, FindingCategory.UserData), 30, 180) < now);
        Assert.True(QuarantineManager.ExpiresUtc(S(31, FindingCategory.Saves), 30, 180) > now);
        Assert.True(QuarantineManager.ExpiresUtc(S(31, FindingCategory.Saves), 60, 10) > now);   // saves nunca vencem antes do resto
        Assert.Null(QuarantineManager.ExpiresUtc(S(900, FindingCategory.UserData), 0, 180));
        Assert.Null(QuarantineManager.ExpiresUtc(S(900, FindingCategory.Saves), 30, 0));
        var kept = S(31, FindingCategory.UserData); kept.KeepUntilUtc = now.AddDays(5);
        Assert.True(QuarantineManager.ExpiresUtc(kept, 30, 180) > now);
    }
}

public class SilentUninstallTests
{
    [Fact]
    public void DetectsNsisBySignatureNotByName()
    {
        using var t = new TempDir();
        var nsis = Path.Combine(t.Path, "Uninstall.exe");
        File.WriteAllBytes(nsis, new byte[3000].Concat(new byte[] { 0xEF, 0xBE, 0xAD, 0xDE }).Concat(Encoding.ASCII.GetBytes("NullsoftInst")).Concat(new byte[50]).ToArray());
        var other = t.File(@"b\Uninstall.exe", "outro desinstalador");
        InstalledApp App(string exe) => new() { Id = "x", Name = "X", UninstallString = $"\"{exe}\" _?={t.Path}" };

        var psi = NativeUninstaller.Build(App(nsis), silent: true)!;
        Assert.Equal($"/S _?={t.Path}", psi.Arguments);
        Assert.True(NativeUninstaller.SupportsSilent(App(nsis)));
        Assert.DoesNotContain("/S", NativeUninstaller.Build(App(nsis), silent: false)!.Arguments);
        Assert.DoesNotContain("/S", NativeUninstaller.Build(App(other), silent: true)!.Arguments);
        Assert.False(NativeUninstaller.SupportsSilent(App(other)));
    }
}

[Collection("registry")]
public class BlockJournalTests
{
    private static BlockChange Svc(string name) => new() { Kind = BlockKind.Service, Target = name, Applied = true, PrevStart = "auto", Title = "Serviço" };

    [Fact]
    public void RestoringAServiceOrTaskThatNoLongerExistsIsNotAnError()
    {
        var rec = new BlockedProcess { Name = "DU sumiu", ExeName = "x.exe" };
        rec.Changes.Add(Svc("DU_nao_existe_" + Guid.NewGuid().ToString("N")));
        rec.Changes.Add(new BlockChange { Kind = BlockKind.ScheduledTask, Target = @"\DU_nao_existe_" + Guid.NewGuid().ToString("N"), Applied = true, Title = "Tarefa" });
        Assert.Empty(ProcessBlocker.Restore(rec));
        Assert.DoesNotContain(ProcessBlocker.Load(), r => r.Id == rec.Id);
    }

    [Fact]
    public void InterruptedBlockIsReconciled()
    {
        const string sub = @"Software\DeepUninstallerTest_Journal";
        try
        {
            using (var k = Registry.CurrentUser.CreateSubKey(sub)) { k.SetValue("Feito", 0); k.SetValue("NaoFeito", 5); }
            BlockChange C(string n) => new() { Kind = BlockKind.RegistryValue, Target = @"HKCU\" + sub, ValueName = n, ValueKind = "DWord", NewData = "0", PrevExists = true, PrevKind = "DWord", PrevData = "5", Pending = true };
            var rec = new BlockedProcess { Changes = { C("Feito"), C("NaoFeito") } };
            Assert.True(ProcessBlocker.Reconcile(new() { rec }));
            Assert.True(rec.Changes[0].Applied);
            Assert.False(rec.Changes[1].Applied);
            Assert.All(rec.Changes, c => Assert.False(c.Pending));
            Assert.False(ProcessBlocker.Reconcile(new() { rec }));
        }
        finally { Registry.CurrentUser.DeleteSubKeyTree(sub, false); }
    }

    [Fact]
    public void ForgetRemovesFromTheListWithoutTouchingWindows()
    {
        const string sub = @"Software\DeepUninstallerTest_Forget";
        try
        {
            var plan = new BlockPlan { Group = new ProcGroup { Name = "DU esquecer", ExeName = "x.exe" } };
            plan.Changes.Add(new() { Kind = BlockKind.RegistryValue, Target = @"HKCU\" + sub, ValueName = "V", ValueKind = "DWord", NewData = "1", Title = "a" });
            var rec = ProcessBlocker.Apply(plan);
            Assert.Contains(ProcessBlocker.Load(), r => r.Id == rec.Id);
            ProcessBlocker.Forget(rec);
            Assert.DoesNotContain(ProcessBlocker.Load(), r => r.Id == rec.Id);
            using var k = Registry.CurrentUser.OpenSubKey(sub);
            Assert.Equal(1, k!.GetValue("V"));
        }
        finally { Registry.CurrentUser.DeleteSubKeyTree(sub, false); }
    }
}

public class SettingsFolderTests
{
    [Theory]
    [InlineData(null)] [InlineData("")] [InlineData("   ")] [InlineData("relativa")] [InlineData(@"C:\a|b")]
    public void InvalidBackupFolderFallsBackToDefault(string? f) =>
        Assert.Equal(AppSettings.DefaultBackupFolder, new AppSettings { BackupFolder = f }.EffectiveBackupFolder);

    [Fact]
    public void ValidFolderIsKept() => Assert.Equal(@"C:\Meus Backups", new AppSettings { BackupFolder = @"C:\Meus Backups " }.EffectiveBackupFolder);
}

public class SafeUpdateTests
{
    private sealed class Net(byte[] content) : IOnlineClient
    {
        public int Downloads;
        public Task<OnlineResponse<string>> GetStringAsync(string url, CancellationToken ct) => throw new NotSupportedException();
        public Task<OnlineResponse<byte[]>> GetBytesAsync(string url, int maxBytes, CancellationToken ct) => throw new NotSupportedException();
        public async Task<bool> DownloadFileAsync(string url, string destination, IProgress<string>? progress, CancellationToken ct)
        { Downloads++; await File.WriteAllBytesAsync(destination, content, ct); return true; }
    }
    private static UpdateInfo Info(string? sha) => new(new Version(9, 0, 0), "v9.0.0", $"https://github.com/{UpdateChecker.Repo}/releases/download/v9.0.0/{UpdateChecker.AssetName}", sha, "", "");

    [Fact]
    public async Task RefusesWithoutHashOrWithWrongHashAndLocksTheFile()
    {
        var data = Encoding.UTF8.GetBytes("instalador");
        var sha = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
        var net = new Net(data);
        Assert.Null(await UpdateChecker.DownloadAsync(net, Info(null), default));
        Assert.Equal(0, net.Downloads);   // sem hash, nem baixa
        Assert.Null(await UpdateChecker.DownloadAsync(net, Info(new string('0', 64)), default));
        var file = await UpdateChecker.DownloadAsync(net, Info(sha), default);
        try
        {
            Assert.NotNull(file);
            Assert.False(PathUtil.IsUnderOrEqual(file!, KnownDirs.Temp));
            using var locked = UpdateChecker.OpenVerified(file!, sha);
            Assert.NotNull(locked);
            Assert.ThrowsAny<Exception>(() => File.WriteAllText(file!, "trocado"));
            Assert.ThrowsAny<Exception>(() => File.Delete(file!));
            var everyone = new FileInfo(file!).Directory!.Parent!;
            var acl = System.IO.FileSystemAclExtensions.GetAccessControl(new FileInfo(file!).Directory!);
            Assert.True(acl.AreAccessRulesProtected);
        }
        finally { UpdateChecker.CleanUp(); }
    }
}

public class StoreAppTests
{
    [Fact]
    public void ParsesNamesAndHidesWindowsParts()
    {
        var p = StoreInventory.ParseFullName("SpotifyAB.SpotifyMusic_1.2.3.0_x64__zpdnekdrzrea0")!.Value;
        Assert.Equal(("SpotifyAB.SpotifyMusic", "1.2.3.0", "SpotifyAB.SpotifyMusic_zpdnekdrzrea0"), p);
        Assert.Null(StoreInventory.ParseFullName("qualquer coisa"));
        Assert.True(StoreInventory.IsEssential("Microsoft.WindowsStore"));
        Assert.True(StoreInventory.IsEssential("Microsoft.VCLibs.140.00"));
        Assert.False(StoreInventory.IsEssential("Microsoft.WindowsCalculator"));
        Assert.All(StoreInventory.Load(), a => { Assert.False(string.IsNullOrWhiteSpace(a.Name)); Assert.DoesNotContain("ms-resource", a.Name); });
    }

    [Fact]
    public void PicksTheLogoVariantClosestTo48()
    {
        using var t = new TempDir();
        t.File(@"Assets\Logo.targetsize-16.png"); t.File(@"Assets\Logo.targetsize-48_contrast-black.png"); t.File(@"Assets\LogoGrande.scale-200.png");
        var best = t.File(@"Assets\Logo.targetsize-48.png");
        Assert.Equal(best, StoreInventory.LogoFile(t.Path, @"Assets\Logo.png"));
    }

    [Fact]
    public void OwnPackageDataIsNotDangerousButOthersAre()
    {
        var ev = new Evidence { App = new InstalledApp { Id = "s", Name = "X", Source = AppSource.Loja, StoreId = "A.B_8wekyb3d8bbwe" } };
        Finding F(string fam) => new() { Kind = FindingKind.Directory, Path = Path.Combine(KnownDirs.Local, "Packages", fam), Category = FindingCategory.UserData, Confidence = 100 };
        var mine = F("A.B_8wekyb3d8bbwe"); var other = F("A.C_8wekyb3d8bbwe");
        RiskClassifier.Classify(mine, ev); RiskClassifier.Classify(other, ev);
        Assert.NotEqual(RiskLevel.Dangerous, mine.Risk);
        Assert.Equal(RiskLevel.Dangerous, other.Risk);
    }
}

public class ReportTests
{
    [Fact]
    public void EscapesHtmlAndSpreadsheetFormulas()
    {
        var s = new QuarantineSession { AppName = "<b>App</b>", Items = { new QuarantineItem { Kind = FindingKind.File, OriginalPath = @"C:\a;b.txt", Status = ItemStatus.Failed, Error = "=1+1" } } };
        var html = RemovalReport.Html(new[] { s }, DateTime.Now);
        Assert.DoesNotContain("<b>App</b>", html);
        Assert.Contains("&lt;b&gt;App", html);
        var csv = RemovalReport.Csv(new[] { s });
        Assert.Contains("\"C:\\a;b.txt\"", csv);
        Assert.Contains("'=1+1", csv);
        Assert.Equal(3, csv.Split("\r\n").Length);
    }
}

public class AppLocatorTests
{
    [Fact]
    public void FindsByFolderShortcutAndSteamLink()
    {
        using var t = new TempDir();
        var exe = t.File(@"Meu App\bin\meuapp.exe");
        var url = t.File("jogo.url", "[InternetShortcut]\nURL=steam://rungameid/123");
        var app = new InstalledApp { Id = "1", Name = "Meu App", InstallLocation = Path.Combine(t.Path, "Meu App") };
        var game = new InstalledApp { Id = "2", Name = "Jogo", Source = AppSource.Steam, StoreId = "123" };
        var all = new[] { app, game };
        Assert.Same(app, AppLocator.Find(exe, all));
        Assert.Same(app, AppLocator.Find(app.InstallLocation!, all));
        Assert.Same(game, AppLocator.Find(url, all));
        Assert.Null(AppLocator.Find(Path.Combine(t.Path, "outro.exe"), all));
        t.File(@"Fotos\foto.jpg");
        Assert.Null(AppLocator.AsLoose(Path.Combine(t.Path, "Fotos")));      // pasta sem programa
        Assert.Null(AppLocator.AsLoose(KnownDirs.Windows));
        Assert.NotNull(AppLocator.AsLoose(exe));
    }
}

[Collection("registry")]
public class StartupManagerTests
{
    [Fact]
    public void DisableAndEnableUseTaskManagerFormat()
    {
        var name = "DU_teste_" + Guid.NewGuid().ToString("N")[..8];
        const string run = @"Software\Microsoft\Windows\CurrentVersion\Run", approved = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
        try
        {
            using (var k = Registry.CurrentUser.CreateSubKey(run)) k.SetValue(name, @"""C:\nao existe\x.exe"" /a");
            var item = Assert.Single(StartupManager.List(), i => i.Name == name);
            Assert.True(item.Enabled && item.Broken);
            StartupManager.SetEnabled(item, false);
            Assert.False(Assert.Single(StartupManager.List(), i => i.Name == name).Enabled);
            StartupManager.SetEnabled(item, true);
            Assert.True(Assert.Single(StartupManager.List(), i => i.Name == name).Enabled);
        }
        finally
        {
            using (var k = Registry.CurrentUser.OpenSubKey(run, true)) k?.DeleteValue(name, false);
            using (var k = Registry.CurrentUser.OpenSubKey(approved, true)) k?.DeleteValue(name, false);
        }
    }
}
