using DeepUninstaller.Core.Processes;
using Xunit;

namespace DeepUninstaller.Core.Tests;

/// <summary>Correções da 1.1.1 na parte de processos.</summary>
public class ProcessFixesTests
{
    [Theory]
    [InlineData(@"""C:\Tools\app.exe"" --tray", "--tray")]
    [InlineData(@"C:\Tools\app.exe -minimized", "-minimized")]
    [InlineData(@"""C:\Tools\app.exe""", "")]
    public void ArgsOfTakesWhatComesAfterTheExe(string cmd, string expected) => Assert.Equal(expected, ProcessBlocker.ArgsOf(cmd));

    [Fact]
    public void SharedExeOnlyMatchesTheSameScript()
    {
        var cmds = new[] { @"""C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe"" -File ""C:\Scripts\backup.ps1"" -Quiet" };
        Assert.True(ProcessBlocker.ArgsMatch(@"-File C:\Scripts\backup.ps1", cmds));
        Assert.False(ProcessBlocker.ArgsMatch(@"-File C:\Scripts\outro.ps1", cmds));
        // Sem argumentos não dá para saber se é o mesmo programa: nunca casa.
        Assert.False(ProcessBlocker.ArgsMatch("", cmds));
        Assert.False(ProcessBlocker.ArgsMatch(null, cmds));
    }

    [Fact]
    public void SharedExecutablesAreRecognized()
    {
        Assert.True(ProcessBlocker.IsSharedExe("svchost.exe"));
        Assert.True(ProcessBlocker.IsSharedExe("PowerShell.exe"));
        Assert.True(ProcessBlocker.IsSharedExe("explorer.exe"));
        Assert.False(ProcessBlocker.IsSharedExe("steam.exe"));
    }

    [Fact]
    public void IfeoFilterKeyIsStablePerPathAndDiffersBetweenPaths()
    {
        var a = ProcessBlocker.IfeoFilterKey(@"C:\A\app.exe");
        Assert.Equal(a, ProcessBlocker.IfeoFilterKey(@"c:\a\APP.exe"));
        Assert.NotEqual(a, ProcessBlocker.IfeoFilterKey(@"C:\B\app.exe"));
        Assert.StartsWith("DeepUninstaller_", a);
    }

    [Fact]
    public void ReusedParentPidIsNotTreatedAsParent()
    {
        var t0 = new DateTime(2026, 1, 1, 10, 0, 0);
        var parentOld = new ProcInfo { Pid = 100, StartTime = t0 };
        var parentNew = new ProcInfo { Pid = 100, StartTime = t0.AddHours(2) };   // PID reaproveitado depois
        var child = new ProcInfo { Pid = 200, ParentPid = 100, StartTime = t0.AddHours(1) };

        Assert.True(ProcessAdvisor.RealParent(child, new Dictionary<int, ProcInfo> { [100] = parentOld }));
        Assert.False(ProcessAdvisor.RealParent(child, new Dictionary<int, ProcInfo> { [100] = parentNew }));
        Assert.False(ProcessAdvisor.RealParent(child, new Dictionary<int, ProcInfo>()));
        Assert.False(ProcessAdvisor.RealParent(new ProcInfo { Pid = 5, ParentPid = 5 }, new Dictionary<int, ProcInfo> { [5] = parentOld }));
    }

    [Fact]
    public void CpuPercentNeverExceedsWholeMachine()
    {
        var c = new ProcessCollector();
        c.Collect();
        var snap = c.Collect();
        Assert.All(snap.Procs, p => Assert.InRange(p.CpuPercent, 0, 100));
    }

    [Fact]
    public void AutoServiceConsequenceDoesNotClaimInstantRestart()
    {
        var groups = ProcessAdvisor.Analyze(new ProcessCollector().Collect(), Environment.ProcessId);
        Assert.DoesNotContain(groups, g => g.Consequence.Contains("reiniciar o serviço sozinho"));
    }
}
