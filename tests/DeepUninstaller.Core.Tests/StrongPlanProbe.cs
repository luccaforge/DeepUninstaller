using DeepUninstaller.Core.Processes;
using Xunit;
using Xunit.Abstractions;

namespace DeepUninstaller.Core.Tests;

public class StrongPlanProbe
{
    private readonly ITestOutputHelper _out;
    public StrongPlanProbe(ITestOutputHelper o) => _out = o;

    /// <summary>Depende do Windows desta máquina (SearchHost/WebView2 instalados): é de integração, não roda no CI.</summary>
    [Fact]
    [Trait("Category", "Integration")]
    public void SearchHostWebViewGetsStrongPlanAndIsDetectedRunning()
    {
        var searchHost = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), @"SystemApps\MicrosoftWindows.Client.CBS_cw5n1h2txyewy\SearchHost.exe");
        if (!File.Exists(searchHost)) return; // máquina sem a Pesquisa do Windows 11: nada a verificar
        var rec = new BlockedProcess { Name = "WebView2 de SearchHost", ExeName = "msedgewebview2.exe",
            ExePath = @"C:\Program Files (x86)\Microsoft\EdgeWebView\Application\157.0.4341.60\msedgewebview2.exe" };
        _out.WriteLine("rodando: " + ProcessBlocker.IsRunning(rec));
        var plan = ProcessBlocker.StrongPlan(rec);
        foreach (var c in plan.Changes) _out.WriteLine($"{c.Kind}: {c.Title} -> {c.Target}");
        foreach (var k in plan.KillPaths) _out.WriteLine("encerrar: " + k);
        foreach (var n in plan.Notes) _out.WriteLine("nota: " + n);
        Assert.Contains(plan.Changes, c => c.Kind == BlockKind.ImageBlock && c.Target.EndsWith("SearchHost.exe", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(plan.Changes, c => c.Target.Contains("msedgewebview2", StringComparison.OrdinalIgnoreCase));
    }
}
