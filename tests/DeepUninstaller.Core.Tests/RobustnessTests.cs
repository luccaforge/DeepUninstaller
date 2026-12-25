using System.Diagnostics;
using System.Text.Json;
using DeepUninstaller.Core.Actions;
using DeepUninstaller.Core.Matching;
using DeepUninstaller.Core.Models;
using DeepUninstaller.Core.Online;
using DeepUninstaller.Core.Util;
using Microsoft.Win32;
using Xunit;

namespace DeepUninstaller.Core.Tests;

public class AtomicFileTests
{
    [Fact]
    public void WritesReplacesAndKeepsBackup()
    {
        var dir = Path.Combine(Path.GetTempPath(), "DU_atomic_" + Guid.NewGuid().ToString("N"));
        var file = Path.Combine(dir, "a.json");
        try
        {
            AtomicFile.WriteAllText(file, "um");
            Assert.Equal("um", File.ReadAllText(file));
            AtomicFile.WriteAllText(file, "dois", keepBackup: true);
            Assert.Equal("dois", File.ReadAllText(file));
            Assert.Equal("um", File.ReadAllText(file + ".bak"));
            Assert.Empty(Directory.GetFiles(dir, "*.tmp")); // nenhum temporário esquecido
        }
        finally { Directory.Delete(dir, true); }
    }
}

public class QuarantineJournalTests
{
    /// <summary>Simula uma queda no meio da remoção: um item já tinha sido movido, outro não.</summary>
    [Fact]
    public void InterruptedSessionIsReconciledAndRestorable()
    {
        var id = "teste-queda_" + Guid.NewGuid().ToString("N")[..8];
        var folder = Path.Combine(QuarantineManager.Root, id);
        var moved = Path.Combine(Path.GetTempPath(), "DU_moved_" + Guid.NewGuid().ToString("N"));
        var untouched = Path.Combine(Path.GetTempPath(), "DU_untouched_" + Guid.NewGuid().ToString("N"));
        var stored = Path.Combine(folder, "0001", PathUtil.Leaf(moved));
        Directory.CreateDirectory(stored);                               // já está na quarentena...
        File.WriteAllText(Path.Combine(stored, "save.dat"), "progresso");
        Directory.CreateDirectory(untouched);                            // ...e este nem chegou a sair do lugar
        var session = new QuarantineSession
        {
            Id = id, AppName = "Teste queda", CreatedUtc = DateTime.UtcNow, Completed = false,
            Items =
            {
                new QuarantineItem { Kind = FindingKind.Directory, OriginalPath = moved, StoredPath = stored, Status = ItemStatus.Pending },
                new QuarantineItem { Kind = FindingKind.Directory, OriginalPath = untouched, StoredPath = Path.Combine(folder, "0002", "x"), Status = ItemStatus.Pending },
            }
        };
        File.WriteAllText(Path.Combine(folder, "manifest.json"), JsonSerializer.Serialize(session));
        try
        {
            var s = QuarantineManager.ListSessions().Single(x => x.Id == id);
            Assert.True(s.Recovered);
            Assert.True(s.Completed);
            Assert.Equal(ItemStatus.Done, s.Items[0].Status);
            Assert.Equal(ItemStatus.Failed, s.Items[1].Status);

            var errors = QuarantineManager.Restore(s);
            Assert.Empty(errors);
            Assert.Equal("progresso", File.ReadAllText(Path.Combine(moved, "save.dat")));
        }
        finally
        {
            foreach (var d in new[] { moved, untouched, folder }) try { Directory.Delete(d, true); } catch { }
        }
    }

    [Fact]
    public void CompletedSessionHasManifestMarkedComplete()
    {
        var file = Path.GetTempFileName();
        var s = QuarantineManager.Execute("Teste manifesto", new[] { new Finding { Kind = FindingKind.File, Path = file, Confidence = 100 } }, dryRun: false);
        try
        {
            var onDisk = JsonSerializer.Deserialize<QuarantineSession>(File.ReadAllText(Path.Combine(s.Folder, "manifest.json")))!;
            Assert.True(onDisk.Completed);
            Assert.Equal(ItemStatus.Done, onDisk.Items.Single().Status);
            Assert.False(File.Exists(file));
            Assert.True(File.Exists(onDisk.Items[0].StoredPath));
        }
        finally { QuarantineManager.Purge(s); }
    }

    [Fact]
    public void ForceDeleteDoesNotFollowJunctions()
    {
        var outside = Path.Combine(Path.GetTempPath(), "DU_outside_" + Guid.NewGuid().ToString("N"));
        var q = Path.Combine(Path.GetTempPath(), "DU_q_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outside);
        Directory.CreateDirectory(q);
        var precious = Path.Combine(outside, "precioso.txt");
        File.WriteAllText(precious, "não mexa");
        File.SetAttributes(precious, FileAttributes.ReadOnly);
        try
        {
            var (code, _) = ProcUtil.Run("cmd.exe", $"/c mklink /J \"{Path.Combine(q, "link")}\" \"{outside}\"");
            Assert.Equal(0, code);
            QuarantineManager.ForceDelete(q);
            Assert.False(Directory.Exists(q));
            Assert.True(File.Exists(precious));
            Assert.True(File.GetAttributes(precious).HasFlag(FileAttributes.ReadOnly)); // nem o atributo foi tocado
        }
        finally
        {
            try { File.SetAttributes(precious, FileAttributes.Normal); Directory.Delete(outside, true); } catch { }
            try { Directory.Delete(q, true); } catch { }
        }
    }
}

public class SafetyRuleTests
{
    [Theory]
    [InlineData(@"HKCU\Software\Microsoft\Windows\CurrentVersion\Uninstall\Discord", true)]
    [InlineData(@"HKU\S-1-5-21-1\Software\Microsoft\Windows\CurrentVersion\Uninstall\X", true)]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\7-Zip", false)]
    [InlineData(null, false)]
    public void PerUserEntriesAreDetected(string? key, bool perUser)
    {
        var app = new InstalledApp { Id = "x", Name = "X", UninstallKeyPath = key, UninstallString = @"C:\x\uninst.exe" };
        Assert.Equal(perUser, NativeUninstaller.IsPerUser(app));
    }

    [Fact]
    public void UninstallerInDownloadsIsFlagged()
    {
        var dir = Path.Combine(KnownDirs.Temp, "DU_sus_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var exe = Path.Combine(dir, "uninstall.exe");
        File.WriteAllText(exe, "");
        try
        {
            var app = new InstalledApp { Id = "x", Name = "X", UninstallString = $"\"{exe}\" /S", UninstallKeyPath = @"HKCU\Software\X" };
            var w = NativeUninstaller.SuspiciousUninstallerWarning(app);
            Assert.NotNull(w);
            Assert.Contains("SEM privilégio", w);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void OtherUsersProfilesAreBlocked()
    {
        var def = Path.Combine(KnownDirs.UsersRoot, "Default");
        if (!Directory.Exists(def)) return; // perfil padrão sempre existe no Windows; aqui só por garantia
        var (blocked, _) = ProtectionList.CheckPath(Path.Combine(def, @"AppData\Roaming\AlgumPrograma"));
        Assert.True(blocked);
        // O perfil de quem está usando continua liberado (é onde as sobras ficam).
        var (mine, _) = ProtectionList.CheckPath(Path.Combine(KnownDirs.Roaming, "AlgumPrograma"));
        Assert.False(mine);
    }

    [Fact]
    public void LudusaviHashCheck()
    {
        var f = Path.GetTempFileName();
        try
        {
            File.WriteAllText(f, "abc");
            Assert.True(LudusaviSource.VerifySha256(f, "BA7816BF8F01CFEA414140DE5DAE2223B00361A396177A9CB410FF61F20015AD"));
            Assert.False(LudusaviSource.VerifySha256(f, LudusaviSource.ManifestSha256));
        }
        finally { File.Delete(f); }
    }

    [Fact]
    public void LudusaviIsPinnedToACommit()
    {
        Assert.DoesNotContain("/master/", LudusaviSource.ManifestUrl);
        Assert.Contains(LudusaviSource.ManifestCommit, LudusaviSource.ManifestUrl);
    }

    [Fact]
    public void OemOutputKeepsAccents()
    {
        // Só as letras que o codepage DESTE Windows consegue representar: o 437 (Windows em inglês, como o do CI) não tem "ã" nem "õ".
        var enc = ProcUtil.OemEncoding;
        var text = new string("çéáâêíóúãõ".Where(c => enc.GetString(enc.GetBytes(c.ToString())) == c.ToString()).ToArray());
        Assert.StartsWith("çéá", text);   // existem no 437, no 850 e no 1252
        var (code, output) = ProcUtil.Run("cmd.exe", "/c echo " + text);
        Assert.Equal(0, code);
        Assert.Contains(text, output);
    }

    [Fact]
    public void OnlineIsOffByDefault() => Assert.False(new AppSettings().OnlineEnabled);
}

public class HeadlessParseTests
{
    [Fact]
    public void ParsesOptions()
    {
        var o = HeadlessRemoval.Parse(new[] { "--remove", "Meu Programa", "--apply", "--no-native" })!;
        Assert.Equal("Meu Programa", o.Name);
        Assert.True(o.Apply);
        Assert.False(o.RunNative);
        Assert.True(o.SilentNative);
        Assert.False(o.IncludeCaution);
    }

    [Fact]
    public void DefaultsToSimulation()
    {
        var o = HeadlessRemoval.Parse(new[] { "/remove", "X" })!;
        Assert.False(o.Apply);
    }

    [Fact]
    public void MissingNameIsNull() => Assert.Null(HeadlessRemoval.Parse(new[] { "--remove" }));
}

/// <summary>Testes que trocam o "usuário da sessão" (estado global): rodam sozinhos, sem paralelismo.</summary>
[CollectionDefinition("SerialUserContext", DisableParallelization = true)]
public class SerialUserContextCollection { }

[Collection("SerialUserContext")]
public class UserContextTests
{
    private const string Sid = "S-1-5-21-0-0-0-1001";

    [Fact]
    public void OtherUserRemapsHkcuAndEnvironment()
    {
        UserContext.OverrideForTests(new UserContext.Info(Sid, @"PC\bob", @"C:\Users\bob", IsOtherUser: true));
        try
        {
            var s = RegUtil.Split(@"HKCU\Software\Foo")!.Value;
            Assert.Equal(RegistryHive.Users, s.hive);
            Assert.Equal(Sid + @"\Software\Foo", s.sub);
            Assert.Equal(@"HKU\" + Sid + @"\Software\Foo", RegUtil.ToNative(@"HKCU\Software\Foo"));
            Assert.Equal(@"HKLM\SOFTWARE\Foo", RegUtil.ToNative(@"HKLM\SOFTWARE\Foo"));
            Assert.Equal(@"C:\Users\bob\AppData\Roaming\Jogo", UserContext.ExpandForUser(@"%APPDATA%\Jogo"));
            Assert.Equal(@"C:\Users\bob\AppData\Local\Jogo", UserContext.ExpandForUser(@"%LOCALAPPDATA%\Jogo"));
            Assert.Equal(@"C:\Users\bob", KnownDirs.UserProfile);
        }
        finally { UserContext.OverrideForTests(null); }
    }

    [Fact]
    public void SameUserChangesNothing()
    {
        UserContext.OverrideForTests(new UserContext.Info(Sid, @"PC\eu", Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), IsOtherUser: false));
        try
        {
            Assert.Equal(RegistryHive.CurrentUser, RegUtil.Split(@"HKCU\Software\Foo")!.Value.hive);
            Assert.Equal(Environment.ExpandEnvironmentVariables(@"%APPDATA%\x"), UserContext.ExpandForUser(@"%APPDATA%\x"));
        }
        finally { UserContext.OverrideForTests(null); }
    }
}

public class InstallWatcherQueryTests
{
    /// <summary>A consulta era recusada ainda na criação ("Parâmetro inválido"), então o aviso instantâneo nunca ligava.</summary>
    [Fact]
    public void StartQueryIsAcceptedByWmi()
    {
        var q = DeepUninstaller.Core.Monitor.InstallWatcher.StartQuery();
        Assert.Equal("WQL", q.QueryLanguage);
        Assert.StartsWith("SELECT", q.QueryString);
        using var w = new System.Management.ManagementEventWatcher(q);
        Assert.NotNull(w.Query);
    }
}
