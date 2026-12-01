using DeepUninstaller.Core.Processes;
using Xunit;
using Xunit.Abstractions;

namespace DeepUninstaller.Core.Tests;

public class ProcessBlockerTests
{
    private readonly ITestOutputHelper _out;
    public ProcessBlockerTests(ITestOutputHelper o) => _out = o;

    [Fact]
    public void PlanningIsReadOnlyAndNeverTargetsCriticalProcesses()
    {
        var snap = new ProcessCollector().Collect();
        var groups = ProcessAdvisor.Analyze(snap, Environment.ProcessId);
        foreach (var g in groups)
        {
            var plan = ProcessBlocker.Plan(g);
            if (!g.CanClose) Assert.Empty(plan.Changes);
            if (g.Verdict is ProcVerdict.Optional or ProcVerdict.Reclaim)
            {
                _out.WriteLine($"== {g.Name} [{g.ExeName}] pai={g.WhyHere.FirstOrDefault()}");
                foreach (var c in plan.Changes) _out.WriteLine($"   {c.Kind}: {c.Title}");
                foreach (var n in plan.Notes) _out.WriteLine($"   nota: {n}");
            }
        }
    }

    [Fact]
    public void ShortcutTargetIsReadWithoutCom()
    {
        var f = Path.Combine(Path.GetTempPath(), "du_" + Guid.NewGuid().ToString("N")[..6] + ".lnk");
        File.WriteAllBytes(f, System.Text.Encoding.Unicode.GetBytes("\0\0lixo " + @"C:\Program Files\App\app.exe" + "\0mais"));
        try { Assert.Equal(@"C:\Program Files\App\app.exe", ProcessBlocker.ShortcutTarget(f)); }
        finally { File.Delete(f); }
    }
}

public class PackageFamilyTests
{
    [Fact]
    public void ExtractsStoreFamilyName()
    {
        Assert.Equal("Microsoft.XboxGamingOverlay_8wekyb3d8bbwe",
            DeepUninstaller.Core.Processes.ProcessBlocker.PackageFamily(@"C:\Program Files\WindowsApps\Microsoft.XboxGamingOverlay_7.325.11061.0_x64__8wekyb3d8bbwe\GameBar.exe"));
        Assert.Null(DeepUninstaller.Core.Processes.ProcessBlocker.PackageFamily(@"C:\Program Files\Steam\steam.exe"));
    }
}

public class BlockRoundTripTests
{
    [Fact]
    public void ApplyThenRestoreLeavesRegistryAsItWas()
    {
        const string key = @"HKCU\Software\DeepUninstallerTest_" + "Block";
        using (var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\DeepUninstallerTest_Block"))
            k.SetValue("Existente", 7, Microsoft.Win32.RegistryValueKind.DWord);
        try
        {
            var g = new DeepUninstaller.Core.Processes.ProcGroup { Name = "Teste", ExeName = "teste.exe", Verdict = DeepUninstaller.Core.Processes.ProcVerdict.Optional };
            var plan = new DeepUninstaller.Core.Processes.BlockPlan { Group = g };
            plan.Changes.Add(new() { Kind = DeepUninstaller.Core.Processes.BlockKind.RegistryValue, Target = key, ValueName = "Existente", ValueKind = "DWord", NewData = "0", Title = "a" });
            plan.Changes.Add(new() { Kind = DeepUninstaller.Core.Processes.BlockKind.RegistryValue, Target = key, ValueName = "Novo", ValueKind = "Binary", NewData = "030000000000000000000000", Title = "b" });

            var rec = DeepUninstaller.Core.Processes.ProcessBlocker.Apply(plan);
            Assert.All(rec.Changes, c => Assert.True(c.Applied, c.Error));
            Assert.Contains(DeepUninstaller.Core.Processes.ProcessBlocker.Load(), r => r.Id == rec.Id);
            using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\DeepUninstallerTest_Block"))
            {
                Assert.Equal(0, k!.GetValue("Existente"));
                Assert.IsType<byte[]>(k.GetValue("Novo"));
            }
            Assert.All(rec.Changes, c => Assert.True(DeepUninstaller.Core.Processes.ProcessBlocker.IsApplied(c)));

            Assert.Empty(DeepUninstaller.Core.Processes.ProcessBlocker.Restore(rec));
            using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\DeepUninstallerTest_Block"))
            {
                Assert.Equal(7, k!.GetValue("Existente"));
                Assert.Null(k.GetValue("Novo"));
            }
            Assert.DoesNotContain(DeepUninstaller.Core.Processes.ProcessBlocker.Load(), r => r.Id == rec.Id);
        }
        finally { Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(@"Software\DeepUninstallerTest_Block", false); }
    }
}
