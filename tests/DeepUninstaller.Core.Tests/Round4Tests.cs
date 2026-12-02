using DeepUninstaller.Core.Online;
using DeepUninstaller.Core.Processes;

namespace DeepUninstaller.Core.Tests;

public class WindowsRespawnTests
{
    private const long MB = 1024 * 1024;
    private const string Edge = @"C:\Program Files (x86)\Microsoft\EdgeWebView\Application\1\msedgewebview2.exe";

    private static ProcInfo P(int pid, string name, string path, int parent = 0, long mb = 200, string company = "Microsoft Corporation", string? cmd = null) => new()
    {
        Pid = pid, ParentPid = parent, Name = name, ExePath = path, PrivateWs = mb * MB, WorkingSet = mb * MB, Company = company,
        StartTime = DateTime.Now.AddHours(-3), CpuSeconds = 1, CommandLine = cmd,
    };

    private static List<ProcGroup> Run(params ProcInfo[] ps) => ProcessAdvisor.Analyze(new ProcessSnapshot { Procs = ps.ToList() }, -1);

    [Theory]
    [InlineData("Widgets.exe")]
    [InlineData("WidgetBoard.exe")]
    [InlineData("SearchHost.exe")]
    public void WebViewOfAWindowsAppIsNeverWastedRam(string host)
    {
        var g = Run(P(10, "msedgewebview2.exe", Edge, cmd: $"msedgewebview2.exe --type=renderer --webview-exe-name={host}")).Single();
        Assert.True(g.SystemManaged);
        Assert.Equal(ProcVerdict.Useful, g.Verdict);
        Assert.False(g.IsSuggested);
    }

    [Fact]
    public void WebViewOfThirdPartyAppCanStillBeSuggested()
    {
        var g = Run(P(11, "msedgewebview2.exe", Edge, cmd: "msedgewebview2.exe --webview-exe-name=Teams.exe")).Single();
        Assert.False(g.SystemManaged);
    }

    [Fact]
    public void WidgetsItselfIsNeutral()
    {
        var g = Run(P(12, "Widgets.exe", @"C:\Program Files\WindowsApps\MicrosoftWindows.Client.WebExperience\Widgets.exe")).Single();
        Assert.True(g.SystemManaged);
        Assert.False(g.IsSuggested);
    }

    [Fact]
    public void SummaryMergesWebViewIntoItsHostAndSameVerdictOnly()
    {
        var groups = Run(
            P(20, "Widgets.exe", @"C:\Program Files\WindowsApps\x\Widgets.exe"),
            P(21, "msedgewebview2.exe", Edge, cmd: "msedgewebview2.exe --webview-exe-name=Widgets.exe"));
        Assert.Equal(2, groups.Count);
        var merged = ProcessSummarizer.Summarize(groups);
        var one = Assert.Single(merged);
        Assert.True(one.IsMerged);
        Assert.Equal(2, one.Leaves.Count());
        Assert.Equal(groups.Sum(g => g.Memory), one.Memory);
        Assert.Equal(2, one.Procs.Count);
    }

    [Fact]
    public void SummaryNeverMixesVerdictsOrTouchesSelf()
    {
        var groups = Run(
            P(30, "csrss.exe", @"C:\Windows\System32\csrss.exe"),
            P(31, "smss.exe", @"C:\Windows\System32\smss.exe"),
            P(32, "svchost.exe", @"C:\Windows\System32\svchost.exe"));
        var merged = ProcessSummarizer.Summarize(groups);
        Assert.All(merged, g => Assert.All(g.Leaves, l => Assert.Equal(g.Verdict, l.Verdict)));
        Assert.Contains(merged, g => g.IsMerged && g.Name == "Núcleo do Windows" && !g.CanClose);
        Assert.Equal(groups.SelectMany(g => g.Procs).Count(), merged.SelectMany(g => g.Procs).Count());
    }
}

public class UpdateCheckerTests
{
    private static string Release(string tag, string asset = "DeepUninstaller-Setup.exe", string? url = null, bool pre = false, string? digest = null) => $$"""
        {"tag_name":"{{tag}}","draft":false,"prerelease":{{(pre ? "true" : "false")}},"body":"Novidades","html_url":"https://github.com/luccaforge/DeepUninstaller/releases/tag/{{tag}}",
         "assets":[{"name":"{{asset}}","browser_download_url":"{{url ?? $"https://github.com/luccaforge/DeepUninstaller/releases/download/{tag}/{asset}"}}"{{(digest != null ? $",\"digest\":\"{digest}\"" : "")}}}]}
        """;

    [Fact]
    public void ParsesTagAssetAndDigest()
    {
        var i = UpdateChecker.Parse(Release("v1.2.0", digest: "sha256:ABCDEF"))!;
        Assert.Equal(new Version(1, 2, 0), i.Version);
        Assert.Equal("abcdef", i.Sha256);
        Assert.Equal("Novidades", i.Notes);
    }

    [Theory]
    [InlineData("v1.2")]
    [InlineData("1.2.0")]
    [InlineData("V1.2.0-beta")]
    public void AcceptsCommonTagShapes(string tag) => Assert.True(UpdateChecker.TryParseVersion(tag, out var v) && v.Major == 1 && v.Minor == 2);

    [Fact]
    public void RejectsPrereleaseMissingAssetAndForeignHosts()
    {
        Assert.Null(UpdateChecker.Parse(Release("v9.0.0", pre: true)));
        Assert.Null(UpdateChecker.Parse(Release("v9.0.0", asset: "outro.zip")));
        Assert.Null(UpdateChecker.Parse(Release("v9.0.0", url: "https://evil.example/DeepUninstaller-Setup.exe")));
        Assert.Null(UpdateChecker.Parse(Release("v9.0.0", url: "http://github.com/luccaforge/DeepUninstaller/releases/download/v9/x.exe")));
        Assert.Null(UpdateChecker.Parse(Release("v9.0.0", url: "https://github.com/outro/repo/releases/download/v9/DeepUninstaller-Setup.exe")));
        Assert.Null(UpdateChecker.Parse("não é json"));
    }

    private sealed class Fake(string? json) : IOnlineClient
    {
        public Task<OnlineResponse<string>> GetStringAsync(string url, CancellationToken ct) =>
            Task.FromResult(json == null ? OnlineResponse<string>.Offline : new OnlineResponse<string>(true, 200, json));
        public Task<OnlineResponse<byte[]>> GetBytesAsync(string url, int maxBytes, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> DownloadFileAsync(string url, string destination, IProgress<string>? progress, CancellationToken ct) => throw new NotSupportedException();
    }

    [Fact]
    public async Task OnlyNewerVersionsAreOffered()
    {
        Assert.Null(await UpdateChecker.CheckAsync(new Fake(Release("v1.1.1")), new Version(1, 1, 1), default));
        Assert.Null(await UpdateChecker.CheckAsync(new Fake(Release("v1.0.0")), new Version(1, 1, 1), default));
        Assert.Null(await UpdateChecker.CheckAsync(new Fake(null), new Version(1, 1, 1), default));
        Assert.NotNull(await UpdateChecker.CheckAsync(new Fake(Release("v1.2.0")), new Version(1, 1, 1), default));
    }
}
