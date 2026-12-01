using System.Diagnostics;
using DeepUninstaller.Core.Processes;

namespace DeepUninstaller.Core.Tests;

public class ProcessAdvisorTests
{
    private static readonly string Win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
    private const long MB = 1024 * 1024;

    private static ProcInfo P(int pid, string name, string? path = null, int parent = 0, long mb = 50, string? company = null,
        bool window = false, bool fg = false, double cpu = 0, string? title = null, string? startup = null, string? cmd = null) =>
        new()
        {
            Pid = pid, ParentPid = parent, Name = name, ExePath = path, PrivateWs = mb * MB, WorkingSet = mb * MB, Company = company,
            HasWindow = window || fg, IsForeground = fg, WindowTitle = title ?? (window || fg ? "Janela" : null), CpuPercent = cpu,
            StartTime = DateTime.Now.AddHours(-3), CpuSeconds = 1, StartupEntry = startup, CommandLine = cmd,
        };

    private static List<ProcGroup> Run(int self, params ProcInfo[] ps) =>
        ProcessAdvisor.Analyze(new ProcessSnapshot { Procs = ps.ToList() }, self);

    private static ProcGroup Get(List<ProcGroup> gs, string exe) => gs.Single(g => g.ExeName.Equals(exe, StringComparison.OrdinalIgnoreCase));

    [Fact]
    public void WindowsCoreProcessIsCriticalAndNotClosable()
    {
        var g = Get(Run(-1, P(500, "csrss.exe", Win + @"\System32\csrss.exe", company: "Microsoft Corporation")), "csrss.exe");
        Assert.Equal(ProcVerdict.Critical, g.Verdict);
        Assert.False(g.CanClose);
    }

    [Fact]
    public void WindowsNameRunningFromOutsideSystemFolderIsSuspicious()
    {
        var g = Get(Run(-1, P(501, "svchost.exe", @"C:\Users\x\AppData\Local\Temp\svchost.exe")), "svchost.exe");
        Assert.Equal(ProcVerdict.Suspicious, g.Verdict);
        Assert.Contains("fora da pasta do sistema", g.Reason);
        Assert.True(g.CanClose);   // suspeito pode ser encerrado: é justamente o que o usuário vai querer fazer
    }

    [Fact]
    public void SvchostHostingEssentialServiceIsCritical()
    {
        var p = P(502, "svchost.exe", Win + @"\System32\svchost.exe", company: "Microsoft Corporation");
        p.Services.Add(new ServiceInfo { Name = "RpcSs", DisplayName = "Chamada de Procedimento Remoto (RPC)", StartMode = "Auto", State = "Running", Pid = 502 });
        Assert.Equal(ProcVerdict.Critical, Get(Run(-1, p), "svchost.exe").Verdict);
    }

    [Fact]
    public void UnknownBackgroundProgramIsNeverSuggestedWithoutEvidence()
    {
        // Heavy, windowless, idle, long-running — but unrecognised: could be a dev server, VPN, database...
        var g = Get(Run(-1, P(503, "mystery.exe", @"C:\Tools\mystery.exe", mb: 900, company: "Acme")), "mystery.exe");
        Assert.True(g.Verdict is ProcVerdict.Useful, $"era {g.Verdict}");
        Assert.False(g.IsSuggested);
    }

    [Fact]
    public void KnownUpdaterIsOptional()
    {
        var g = Get(Run(-1, P(504, "GoogleUpdate.exe", @"C:\Program Files (x86)\Google\Update\GoogleUpdate.exe", mb: 3, company: "Google LLC")), "GoogleUpdate.exe");
        Assert.Equal(ProcVerdict.Optional, g.Verdict);
        Assert.True(g.Score >= 50);
    }

    [Fact]
    public void UpdaterByNameIsRecognisedEvenIfUnknown()
    {
        var g = Get(Run(-1, P(505, "FooUpdater.exe", @"C:\Foo\FooUpdater.exe", mb: 4)), "FooUpdater.exe");
        Assert.Equal(ProcVerdict.Optional, g.Verdict);
    }

    [Fact]
    public void ForegroundWindowIsKeep()
    {
        var g = Get(Run(-1, P(506, "app.exe", @"C:\Apps\app.exe", mb: 800, fg: true, title: "Documento 1")), "app.exe");
        Assert.Equal(ProcVerdict.Keep, g.Verdict);
        Assert.Contains("usando agora", g.Reason);
    }

    [Fact]
    public void MinimizedAppWithBackgroundRoleCanBeClosed()
    {
        var p = P(507, "Discord.exe", @"C:\Users\x\AppData\Local\Discord\Discord.exe", mb: 400, window: true);
        p.IsMinimized = true;
        var g = Get(Run(-1, p), "Discord.exe");
        Assert.True(g.Verdict is ProcVerdict.Optional or ProcVerdict.Reclaim, $"era {g.Verdict}");
    }

    [Fact]
    public void ProcessesOfSameProgramAreGroupedAndMemorySummed()
    {
        var gs = Run(-1,
            P(600, "chrome.exe", @"C:\Chrome\chrome.exe", mb: 300, window: true),
            P(601, "chrome.exe", @"C:\Chrome\chrome.exe", parent: 600, mb: 200),
            P(602, "chrome.exe", @"C:\Chrome\chrome.exe", parent: 600, mb: 100));
        var g = Get(gs, "chrome.exe");
        Assert.Equal(3, g.Count);
        Assert.Equal(600 * MB, g.Memory);
        Assert.Single(gs);
    }

    [Fact]
    public void ParentOfInUseProgramIsKept()
    {
        // Launcher sem janela, mas o jogo que ele abriu está em primeiro plano.
        var gs = Run(-1,
            P(700, "steam.exe", @"C:\Steam\steam.exe", mb: 50),
            P(701, "game.exe", @"C:\Games\game.exe", parent: 700, mb: 2000, fg: true));
        var steam = Get(gs, "steam.exe");
        Assert.Equal(ProcVerdict.Keep, steam.Verdict);
        Assert.Contains("game", steam.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(steam.Dependents, d => d.Contains("Abriu"));
    }

    [Fact]
    public void WhoOpenedDeepUninstallerIsNeverSuggested()
    {
        var gs = Run(800,
            P(801, "launcher.exe", @"C:\X\launcher.exe", mb: 500, company: "X"),
            P(800, "DeepUninstaller.exe", @"C:\DU\DeepUninstaller.exe", parent: 801, window: true));
        Assert.Equal(ProcVerdict.Keep, Get(gs, "launcher.exe").Verdict);
        Assert.Equal(ProcVerdict.Critical, Get(gs, "DeepUninstaller.exe").Verdict);
    }

    [Fact]
    public void NodeScriptsAreNamedByTheirScriptAndNotMerged()
    {
        var gs = Run(-1,
            P(900, "node.exe", @"C:\node\node.exe", cmd: "\"C:\\node\\node.exe\" server.js --port 3000"),
            P(901, "node.exe", @"C:\node\node.exe", cmd: "\"C:\\node\\node.exe\" build.js"));
        Assert.Equal(2, gs.Count);
        Assert.Contains(gs, g => g.Name.Contains("server.js"));
        Assert.Contains(gs, g => g.Name.Contains("build.js"));
    }

    [Fact]
    public void EveryGroupExplainsItself()
    {
        var gs = Run(-1,
            P(1000, "unknown.exe", @"C:\U\unknown.exe", mb: 10),
            P(1001, "GoogleUpdate.exe", @"C:\G\GoogleUpdate.exe", mb: 3),
            P(1002, "explorer.exe", Win + @"\explorer.exe", company: "Microsoft Corporation", window: true));
        foreach (var g in gs)
        {
            Assert.False(string.IsNullOrWhiteSpace(g.Reason), g.Name + ": sem motivo");
            Assert.False(string.IsNullOrWhiteSpace(g.WhatItIs), g.Name + ": sem descrição");
            Assert.False(string.IsNullOrWhiteSpace(g.Consequence), g.Name + ": sem consequência");
            Assert.NotEmpty(g.WhyHere);
        }
    }

    [Fact]
    public void CloserRefusesCriticalGroups()
    {
        var g = Get(Run(-1, P(Environment.ProcessId, "csrss.exe", Win + @"\System32\csrss.exe")), "csrss.exe");
        var r = ProcessCloser.Close(new[] { g }, includeChildren: true);
        Assert.Equal(0, r.ClosedProcesses);
        Assert.Single(r.Blocked);
        Assert.False(Process.GetCurrentProcess().HasExited);
    }

    [Fact]
    public void CloserKillsAWindowlessProcessAndSkipsAReusedPid()
    {
        using var victim = Process.Start(new ProcessStartInfo("ping", "-n 60 127.0.0.1") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!;
        try
        {
            var info = P(victim.Id, "ping.exe", @"C:\Windows\System32\ping.exe", mb: 3);
            info.StartTime = victim.StartTime;
            var group = Get(Run(-1, info), "ping.exe");
            group.Verdict = ProcVerdict.Optional;
            var r = ProcessCloser.Close(new[] { group }, includeChildren: false);
            Assert.True(victim.WaitForExit(3000));
            Assert.Equal(1, r.ClosedProcesses);
            Assert.Empty(r.Failed);
        }
        finally { if (!victim.HasExited) victim.Kill(); }

        // Mesmo pid, mas o processo que existe hoje começou em outro momento: não pode ser tocado.
        using var innocent = Process.Start(new ProcessStartInfo("ping", "-n 60 127.0.0.1") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!;
        try
        {
            var stale = P(innocent.Id, "ping.exe", @"C:\Windows\System32\ping.exe", mb: 3);
            stale.StartTime = innocent.StartTime.AddMinutes(-30);
            var group = Get(Run(-1, stale), "ping.exe");
            group.Verdict = ProcVerdict.Optional;
            ProcessCloser.Close(new[] { group }, includeChildren: false);
            Assert.False(innocent.HasExited);
        }
        finally { if (!innocent.HasExited) innocent.Kill(); }
    }
}
