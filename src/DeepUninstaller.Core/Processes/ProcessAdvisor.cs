using System.Text.RegularExpressions;
using DeepUninstaller.Core.Util;

namespace DeepUninstaller.Core.Processes;

/// <summary>
/// Transforma a lista crua de processos em grupos (um por programa) e diz, para cada um, se vale a pena manter ou fechar, e POR QUÊ.
/// Mesmo princípio do UsageAnalyzer: sinais com peso; negativo = manter, positivo = pode fechar.
/// </summary>
public static class ProcessAdvisor
{
    private const long ReclaimMin = 100L * 1024 * 1024;   // a partir daqui, dispensável vira "desperdício de RAM"

    private static readonly HashSet<string> Interpreters = new(StringComparer.OrdinalIgnoreCase)
        { "node", "python", "pythonw", "java", "javaw", "dotnet", "powershell", "pwsh", "cmd", "wscript", "cscript" };

    private static readonly HashSet<string> KernelNames = new(StringComparer.OrdinalIgnoreCase)
        { "system", "registry", "memory compression", "secure system" };

    /// <summary>Serviços cuja morte derruba o Windows ou a sessão.</summary>
    private static readonly HashSet<string> CriticalServices = new(StringComparer.OrdinalIgnoreCase)
    {
        "rpcss", "dcomlaunch", "lsm", "plugplay", "power", "profsvc", "usermanager", "brokerinfrastructure", "systemeventsbroker",
        "coremessagingregistrar", "samss", "cryptsvc", "schedule", "eventlog", "bfe", "mpssvc", "tokenbroker", "gpsvc", "sens", "nsi",
        "rpceptmapper", "wudfpf",
    };

    /// <summary>
    /// Componentes do Windows que o próprio Windows reabre sozinho em instantes (painel de Widgets, Vínculo com o celular, Game Bar).
    /// Encerrar não libera RAM por mais que alguns segundos, então nunca são sugeridos como desperdício.
    /// </summary>
    private static readonly HashSet<string> SelfRestoringWindowsApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "widgets", "widgetservice", "widgetboard", "webexperiencehost", "phoneexperiencehost", "yourphone",
        "gamebar", "gamebarftserver", "gamebarpresencewriter", "xboxpcappft",
    };

    /// <summary>Apps do Windows cujo WebView2 (motor web) o Windows também reabre sozinho.</summary>
    private static readonly HashSet<string> WindowsWebViewHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "searchhost", "searchapp", "startmenuexperiencehost", "shellexperiencehost", "textinputhost",
    };

    private static readonly Regex UpdaterName = new(@"(updater|\bupdate\b|crash(handler|report|pad)|errorreport|telemetry)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex WebViewHost = new(@"--webview-exe-name=([^\s""]+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static List<ProcGroup> Analyze(ProcessSnapshot snap, int selfPid)
    {
        var winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var groups = new Dictionary<string, ProcGroup>();
        var groupOf = new Dictionary<int, ProcGroup>();
        var procOf = new Dictionary<int, ProcInfo>();

        // 1) Agrupar processos do mesmo programa
        foreach (var p in snap.Procs)
        {
            var key = GroupKey(p);
            if (!groups.TryGetValue(key, out var g)) groups[key] = g = new ProcGroup { Key = key };
            g.Procs.Add(p);
            groupOf[p.Pid] = g;
            procOf[p.Pid] = p;
        }

        // 2) Preencher dados de cada grupo
        foreach (var g in groups.Values) Fill(g, selfPid);

        // 3) Relações: quem abriu quem, e quem depende de qual serviço
        var svcHost = new Dictionary<string, ProcGroup>(StringComparer.OrdinalIgnoreCase);
        foreach (var g in groups.Values) foreach (var s in g.Services) svcHost[s.Name] = g;
        foreach (var g in groups.Values)
        {
            var pids = g.Procs.Select(p => p.Pid).ToHashSet();
            var root = g.Procs.Where(p => !pids.Contains(p.ParentPid)).OrderBy(p => p.StartTime ?? DateTime.MaxValue).FirstOrDefault();
            if (root != null && RealParent(root, procOf) && groupOf.TryGetValue(root.ParentPid, out var parent) && parent != g)
            {
                g.Parent = parent;
                parent.Children.Add(g);
            }
            foreach (var s in g.Services)
                foreach (var dep in s.DependsOn)
                    if (svcHost.TryGetValue(dep, out var host) && host != g) { g.Needs.Add(host); host.NeededBy.Add(g); }
        }

        // Quem abriu o DeepUninstaller (e quem abriu quem abriu...) nunca é sugerido: fechar derrubaria o próprio programa.
        var ancestors = new HashSet<ProcGroup>();
        if (groupOf.TryGetValue(selfPid, out var selfGroup))
            for (var cur = selfGroup.Parent; cur != null && ancestors.Count < 12 && ancestors.Add(cur); cur = cur.Parent) { }

        // 4) Julgar
        var kbOf = new Dictionary<ProcGroup, KnownProc?>();
        foreach (var g in groups.Values)
        {
            var script = ScriptKnown(g);
            var kb = script ?? KnownProcesses.Find(g.ExeName);
            kbOf[g] = kb;
            g.Name = BuildName(g, kb, script != null);
            Evaluate(g, kb, winDir, ancestors.Contains(g));
            Decide(g);
        }

        // 5) "Quem depende dele está em uso": propaga o veredito de baixo para cima (até 3 níveis)
        var propagated = new HashSet<ProcGroup>();
        for (int round = 0; round < 3; round++)
        {
            bool changed = false;
            foreach (var g in groups.Values)
            {
                if (g.Verdict is ProcVerdict.Critical or ProcVerdict.Suspicious || propagated.Contains(g)) continue;
                var users = g.Children.Concat(g.NeededBy).Where(x => x.Verdict == ProcVerdict.Keep && !x.IsSelf).Distinct().ToList();
                if (users.Count == 0) continue;
                g.Signals.Add(new ProcSignal(L.F($"Sustenta o que você está usando: {Names(users, 3)}"), -30));
                propagated.Add(g);
                g.Pinned = true;
                Decide(g);
                changed = true;
            }
            if (!changed) break;
        }

        // 6) Textos finais
        foreach (var g in groups.Values) WriteTexts(g, kbOf[g]);

        return groups.Values.OrderByDescending(g => g.Memory).ToList();
    }

    /// <summary>
    /// O ParentPid ainda aponta para quem abriu o processo? O Windows reaproveita PIDs: se o pai original fechou, o mesmo
    /// número pode ser de um programa que abriu DEPOIS. Sem esta conferência, "fechar também o que ele abriu" derrubaria
    /// um processo sem relação nenhuma, e o veredito "Manter" se propagaria para o programa errado.
    /// </summary>
    internal static bool RealParent(ProcInfo child, IReadOnlyDictionary<int, ProcInfo> procOf)
    {
        if (child.ParentPid <= 0 || child.ParentPid == child.Pid) return false;
        if (!procOf.TryGetValue(child.ParentPid, out var parent)) return false;
        if (parent.StartTime != null && child.StartTime != null && parent.StartTime > child.StartTime.Value.AddSeconds(1)) return false;
        return true;
    }

    // ---------------- Agrupamento ----------------

    private static string GroupKey(ProcInfo p)
    {
        var n = Norm(p.Name);
        var exe = (p.ExePath ?? p.Name).ToLowerInvariant();
        // Cada svchost hospeda serviços diferentes; cada interpretador roda um programa diferente.
        if (n == "svchost" || Interpreters.Contains(n)) return exe + "|" + p.Pid;
        // O WebView2 é um só executável usado por vários apps: separa por app de origem.
        if (n == "msedgewebview2" && p.CommandLine != null && WebViewHost.Match(p.CommandLine) is { Success: true } m) return exe + "|" + m.Groups[1].Value.ToLowerInvariant();
        return exe;
    }

    private static void Fill(ProcGroup g, int selfPid)
    {
        var main = g.Procs.OrderByDescending(p => p.Memory).First();
        g.ExeName = main.Name;
        g.ExePath = main.ExePath;
        g.Company = g.Procs.Select(p => p.Company).FirstOrDefault(c => c != null);
        g.Description = g.Procs.Select(p => p.Description).FirstOrDefault(c => c != null);
        g.Memory = g.Procs.Sum(p => p.Memory);
        g.Cpu = g.Procs.Sum(p => p.CpuPercent);
        g.HasWindow = g.Procs.Any(p => p.HasWindow);
        g.IsForeground = g.Procs.Any(p => p.IsForeground);
        g.IsMinimized = g.HasWindow && g.Procs.Where(p => p.HasWindow).All(p => p.IsMinimized);
        g.WindowTitle = (g.Procs.FirstOrDefault(p => p.IsForeground) ?? g.Procs.FirstOrDefault(p => p.HasWindow && !p.IsMinimized) ?? g.Procs.FirstOrDefault(p => p.HasWindow))?.WindowTitle;
        g.Services = g.Procs.SelectMany(p => p.Services).DistinctBy(s => s.Name).ToList();
        g.StartupEntry = g.Procs.Select(p => p.StartupEntry).FirstOrDefault(s => s != null);
        g.Started = g.Procs.Where(p => p.StartTime != null).Select(p => p.StartTime).Min();
        g.IsSelf = g.Procs.Any(p => p.Pid == selfPid);
    }

    private static string BuildName(ProcGroup g, KnownProc? kb, bool fromScript)
    {
        var n = Norm(g.ExeName);
        if (g.IsSelf) return "DeepUninstaller";
        if (n == "svchost")
        {
            var names = g.Services.Select(s => s.DisplayName).Where(s => s.Length > 0).Distinct().ToList();
            return names.Count switch { 0 => L.T("Hospedeiro de serviços do Windows"), 1 => L.T("Serviço: ") + names[0], _ => L.F($"Serviços: {names[0]} (+{names.Count - 1})") };
        }
        if (n == "msedgewebview2")
        {
            var host = g.Procs.Select(p => p.CommandLine).Where(c => c != null).Select(c => WebViewHost.Match(c!)).FirstOrDefault(m => m.Success);
            if (host != null) return L.T("WebView2 de ") + Strip(host.Groups[1].Value);
        }
        if (fromScript && kb != null) return kb.Friendly;
        if (Interpreters.Contains(n))
        {
            var script = ScriptHint(g.Procs[0].CommandLine);
            var baseName = kb?.Friendly ?? Strip(g.ExeName);
            return script != null ? $"{baseName} ({script})" : baseName;
        }
        if (kb != null) return kb.Friendly;
        if (!string.IsNullOrWhiteSpace(g.Description) && g.Description!.Length <= 50) return g.Description;
        return Strip(g.ExeName);
    }

    /// <summary>Primeiro argumento que não é opção (ex.: o script do "node server.js" ou o jar do "java -jar x.jar").</summary>
    private static string? ScriptHint(string? cmd)
    {
        if (string.IsNullOrWhiteSpace(cmd)) return null;
        var parts = Regex.Matches(cmd, @"""[^""]*""|\S+").Select(m => m.Value.Trim('"')).Skip(1).ToList();
        var arg = parts.FirstOrDefault(a => !a.StartsWith('-') && !a.StartsWith('/') && (a.Contains('.') || a.Contains('\\')));
        return arg == null ? null : Path.GetFileName(arg);
    }

    /// <summary>Programas conhecidos que rodam DENTRO de um interpretador (ex.: o servidor de compilação do .NET roda como "dotnet.exe VBCSCompiler.dll").</summary>
    private static KnownProc? ScriptKnown(ProcGroup g)
    {
        if (!Interpreters.Contains(Norm(g.ExeName))) return null;
        var cmd = g.Procs[0].CommandLine;
        if (cmd == null) return null;
        if (cmd.Contains("VBCSCompiler", StringComparison.OrdinalIgnoreCase))
            return new KnownProc(L.T("Servidor de compilação do .NET (Roslyn)"), ProcRole.Dev, 30,
                L.T("Mantém o compilador C# na RAM para builds mais rápidos. Fecha sozinho quando fica ocioso."), L.T("O próximo build leva alguns segundos a mais para reabrir o servidor."));
        if (cmd.Contains("MSBuild", StringComparison.OrdinalIgnoreCase) && (cmd.Contains("nodeReuse", StringComparison.OrdinalIgnoreCase) || cmd.Contains("nodemode", StringComparison.OrdinalIgnoreCase)))
            return new KnownProc(L.T("Nó do MSBuild"), ProcRole.Dev, 30,
                L.T("Processo de build deixado vivo para acelerar o próximo build."), L.T("O próximo build reabre o nó."));
        return null;
    }

    // ---------------- Julgamento ----------------

    private static void Evaluate(ProcGroup g, KnownProc? kb, string winDir, bool openedSelf)
    {
        var s = g.Signals;
        void Add(string text, int w) => s.Add(new ProcSignal(text, w));

        var n = Norm(g.ExeName);
        bool kernel = KernelNames.Contains(n);
        bool inWin = kernel || (g.ExePath != null && g.ExePath.StartsWith(winDir, StringComparison.OrdinalIgnoreCase));
        bool ms = g.Company?.Contains("Microsoft", StringComparison.OrdinalIgnoreCase) == true;
        foreach (var svc in g.Services) svc.IsMicrosoft = ms && inWin;

        g.Role = kb?.Role;
        g.WindowsComponent = ms && inWin;

        if (g.IsSelf) { Add(L.T("É o próprio DeepUninstaller."), -100); g.Verdict = ProcVerdict.Critical; return; }

        // Núcleo do Windows: bloqueado. Mesmo nome vindo de fora da pasta do sistema: suspeito.
        if (kb?.Role == ProcRole.Core || n == "svchost")
        {
            if (!inWin && g.ExePath != null)
            {
                Add(L.F($"Usa o nome '{g.ExeName}', que é de um processo do Windows, mas roda de '{g.ExePath}', fora da pasta do sistema. Pode ser um programa se passando por ele."), -100);
                g.Verdict = ProcVerdict.Suspicious;
                return;
            }
            var crit = g.Services.FirstOrDefault(x => CriticalServices.Contains(x.Name));
            if (kb?.Role == ProcRole.Core)
            {
                Add(L.F($"{kb.What} Bloqueado: o Windows depende dele."), -100);
                g.Verdict = ProcVerdict.Critical;
                return;
            }
            if (crit != null)
            {
                Add(L.F($"Hospeda o serviço essencial '{crit.DisplayName}'. Encerrar derruba o Windows ou a sua sessão."), -100);
                g.Verdict = ProcVerdict.Critical;
                return;
            }
        }

        // O Windows reabre sozinho: fechar não devolve RAM (volta em segundos), então nunca vira "desperdício".
        if (ms && IsSelfRestoring(g, n))
        {
            g.SystemManaged = true;
            Add(L.T("É do próprio Windows, que o reabre sozinho em instantes: encerrar não adianta, a RAM volta a ser usada logo."), -25);
        }

        if (openedSelf) g.Pinned = true;
        if (openedSelf) Add(L.T("Foi ele quem abriu o DeepUninstaller (direta ou indiretamente). Fechar derrubaria este programa."), -60);

        // Janela: o sinal mais forte de que você está usando
        if (g.IsForeground) Add(L.T("É a janela que você está usando agora."), -80);
        else if (g.HasWindow && !g.IsMinimized) Add(L.F($"Tem janela aberta: '{Trunc(g.WindowTitle)}'."), -40);
        else if (g.HasWindow) Add(L.F($"Está minimizado ('{Trunc(g.WindowTitle)}'). Se você não está usando, dá para fechar."), -10);

        // CPU
        if (g.Cpu >= 15) Add(L.F($"Está trabalhando agora ({g.Cpu:0}% da CPU)."), -35);
        else if (g.Cpu >= 3) Add(L.F($"Usando CPU no momento ({g.Cpu:0.#}%)."), -15);
        else if (!g.HasWindow && g.Cpu < 0.5) Add(L.T("Parado: praticamente 0% de CPU."), 10);

        // Conhecimento prévio
        if (kb != null)
        {
            var text = $"{KnownProcesses.RoleLabel(kb.Role)}: {kb.What}";
            Add(text, kb.Bias);
            if (kb.Bias >= 15) g.HasEvidence = true;
        }
        else if (UpdaterName.IsMatch(Strip(g.ExeName)))
        {
            Add(L.T("O nome indica atualizador, telemetria ou relatório de erros: costuma ser dispensável."), 45);
            g.HasEvidence = true;
        }

        // Serviços
        if (g.Services.Count > 0)
        {
            var first = g.Services[0];
            string names = Names(g.Services.Select(x => x.DisplayName).ToList(), 2);
            if (ms && inWin)
            {
                if (g.Services.Any(x => x.StartMode == "Auto")) Add(L.F($"Serviço do Windows em início automático: {names}."), -20);
                else Add(L.F($"Serviço do Windows sob demanda: {names}."), -5);
            }
            else if (g.Services.Count > 0)
            {
                // Não é evidência de que seja dispensável: pode ser antivírus, VPN, driver... que eu não conheço.
                if (first.StartMode == "Auto") Add(L.F($"Serviço de terceiros ligado desde a inicialização: {names}. Só pelo nome não dá para saber o que faz."), 5);
                else Add(L.F($"Serviço de terceiros sob demanda: {names}."), 10);
            }
        }

        // Inicialização e uso de memória sem janela
        bool thirdPartyNoWindow = !g.HasWindow && g.Services.Count == 0 && !(ms && inWin);
        if (g.StartupEntry != null && thirdPartyNoWindow)
        {
            Add(L.F($"Inicia sozinho com o Windows e fica escondido ({g.StartupEntry})."), 15);
            g.HasEvidence = true;
        }
        if (thirdPartyNoWindow && kb == null && g.Memory >= 80L * 1024 * 1024)
            Add(L.F($"Sem janela e ocupando {Format.Bytes(g.Memory)} em segundo plano."), 5);
        if (!g.HasWindow && g.Memory >= 500L * 1024 * 1024) Add(L.F($"Pesado: {Format.Bytes(g.Memory)} de RAM sem nenhuma janela aberta."), 10);

        // Quase nunca trabalhou desde que abriu
        var age = g.Started == null ? TimeSpan.Zero : DateTime.Now - g.Started.Value;
        double cpuSeconds = g.Procs.Sum(p => p.CpuSeconds);
        if (!g.HasWindow && age > TimeSpan.FromMinutes(30) && cpuSeconds < 3 && g.Services.Count == 0 && !(ms && inWin))
            Add(L.F($"Rodando há {Ago(age)} e usou só {cpuSeconds:0.#} s de CPU nesse tempo."), 10);

        // Componente da Microsoft dentro do Windows, sem outra pista
        if (kb == null && ms && inWin && g.Services.Count == 0) Add(L.T("Componente do Windows."), -15);
        else if (kb == null && g.ExePath == null) Add(L.T("O Windows não revela de onde esse processo vem (processo protegido)."), -20);

        // Sem evidência concreta, "parado e ocupando RAM" não basta: pode ser um servidor de desenvolvimento, VPN, banco de dados...
        if (!g.HasEvidence && s.Sum(x => x.Weight) >= 15)
            Add(L.T("Não reconheço este programa e nada prova que seja dispensável. Confira o caminho antes de fechar."), 0);
    }

    private static bool IsSelfRestoring(ProcGroup g, string n)
    {
        if (SelfRestoringWindowsApps.Contains(n)) return true;
        if (n != "msedgewebview2") return false;
        foreach (var p in g.Procs)
            if (p.CommandLine != null && WebViewHost.Match(p.CommandLine) is { Success: true } m)
            {
                var host = Norm(m.Groups[1].Value);
                return SelfRestoringWindowsApps.Contains(host) || WindowsWebViewHosts.Contains(host);
            }
        return false;
    }

    private static void Decide(ProcGroup g)
    {
        if (g.Verdict is ProcVerdict.Critical or ProcVerdict.Suspicious) return;
        int sum = g.Signals.Sum(x => x.Weight);
        g.Score = sum;
        g.Verdict = g.Pinned || sum <= -30 ? ProcVerdict.Keep
                  : g.SystemManaged || sum < 15 || !g.HasEvidence ? ProcVerdict.Useful
                  : g.Memory >= ReclaimMin ? ProcVerdict.Reclaim
                  : ProcVerdict.Optional;
    }

    // ---------------- Textos: o que é, por que está aqui, o que acontece se fechar ----------------

    private static void WriteTexts(ProcGroup g, KnownProc? kb)
    {
        var n = Norm(g.ExeName);
        g.Category = kb != null ? KnownProcesses.RoleLabel(kb.Role)
                   : g.Services.Count > 0 ? L.T("Serviço")
                   : g.Company?.Contains("Microsoft", StringComparison.OrdinalIgnoreCase) == true ? L.T("Componente da Microsoft")
                   : g.ExePath == null ? L.T("Processo protegido") : L.T("Programa");

        g.WhatItIs = kb?.What
            ?? (n == "svchost" ? L.T("Executa serviços do Windows.") : null)
            ?? (!string.IsNullOrWhiteSpace(g.Description) ? g.Description + (g.Company != null ? $" — {g.Company}" : "") : null)
            ?? (g.Company != null ? L.F($"Programa de {g.Company}.") : L.T("Sem descrição no arquivo do programa."));

        // Por que está aqui
        var why = g.WhyHere;
        foreach (var svc in g.Services.Take(3))
            why.Add(L.F($"Hospeda o serviço '{svc.DisplayName}' ({svc.Name}), início {svc.StartModeLabel}."));
        if (g.Services.Count > 3) why.Add(L.F($"…e mais {g.Services.Count - 3} serviço(s)."));
        if (g.Parent != null) why.Add(L.F($"Foi aberto por {g.Parent.Name}."));
        else if (g.Services.Count == 0 && g.Procs.Any(p => p.ParentPid > 4 && !g.Procs.Any(q => q.Pid == p.ParentPid))) why.Add(L.T("Quem o abriu já foi encerrado; ele continuou rodando sozinho."));
        if (g.StartupEntry != null) why.Add(L.F($"Inicia sozinho com o Windows ({g.StartupEntry})."));
        if (g.HasWindow) why.Add(L.F($"Você tem uma janela dele aberta: '{Trunc(g.WindowTitle)}'."));
        else if (g.Services.Count == 0) why.Add(L.T("Roda escondido, sem nenhuma janela."));
        if (g.Started != null) why.Add(L.F($"Rodando há {Ago(DateTime.Now - g.Started.Value)}."));
        if (g.Count > 1) why.Add(L.F($"{g.Count} processos (abas, extensões, ajudantes) formam esse programa."));

        // Dependências
        if (g.Children.Count > 0) g.Dependents.Add(L.T("Abriu: ") + Names(g.Children.ToList(), 4));
        if (g.NeededBy.Count > 0) g.Dependents.Add(L.T("Serviços que dependem dele: ") + Names(g.NeededBy.ToList(), 4));
        if (g.Needs.Count > 0) g.DependsOn.Add(L.T("Depende de: ") + Names(g.Needs.ToList(), 4));
        if (g.Parent != null) g.DependsOn.Add(L.T("Aberto por: ") + g.Parent.Name);

        // Se encerrar
        var c = new List<string>();
        if (g.Verdict == ProcVerdict.Critical) c.Add(L.T("Bloqueado: encerrar derruba o Windows ou a sua sessão."));
        else
        {
            if (kb?.Consequence != null) c.Add(kb.Consequence);
            if (g.HasWindow) c.Add(L.F($"A janela '{Trunc(g.WindowTitle)}' fecha; o que não foi salvo nela se perde."));
            if (g.Children.Count > 0) c.Add(L.F($"O que ele abriu pode fechar ou travar: {Names(g.Children.ToList(), 3)}."));
            if (g.NeededBy.Count > 0) c.Add(L.F($"Param junto: {Names(g.NeededBy.ToList(), 3)}."));
            // Parado pelo Gerenciador de Serviços, o serviço NÃO reinicia na hora (a recuperação só age quando ele trava);
            // o de início automático volta na próxima inicialização do Windows.
            if (g.Services.Any(x => x.StartMode == "Auto")) c.Add(L.T("O serviço é parado e volta a rodar na próxima vez que o Windows iniciar."));
            else if (g.Services.Count > 0) c.Add(L.T("O serviço é parado; o Windows o abre de novo quando algum programa precisar dele."));
            if (g.StartupEntry != null) c.Add(L.T("Volta no próximo login."));
            if (g.SystemManaged) c.Add(L.T("O Windows o reabre sozinho em instantes."));
            if (c.Count == 0) c.Add(L.T("Nenhum efeito visível esperado."));
        }
        g.Consequence = string.Join(" ", c);
    }

    // ---------------- Utilidades ----------------

    private static string Norm(string exe) => (exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? exe[..^4] : exe).ToLowerInvariant();
    private static string Strip(string exe) => exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? exe[..^4] : exe;
    private static string Trunc(string? s) => string.IsNullOrEmpty(s) ? L.T("sem título") : s.Length > 60 ? s[..57] + "…" : s;

    private static string Names(IReadOnlyList<ProcGroup> list, int max) => Names(list.Select(x => x.Name).Distinct().ToList(), max);

    private static string Names(IReadOnlyList<string> names, int max) =>
        names.Count <= max ? string.Join(", ", names) : string.Join(", ", names.Take(max)) + L.F($" e mais {names.Count - max}");

    public static string Ago(TimeSpan t) =>
        t.TotalMinutes < 1 ? L.T("menos de 1 min")
        : t.TotalMinutes < 60 ? $"{(int)t.TotalMinutes} min"
        : t.TotalHours < 48 ? $"{(int)t.TotalHours} h {t.Minutes} min"
        : L.F($"{(int)t.TotalDays} dias");
}
