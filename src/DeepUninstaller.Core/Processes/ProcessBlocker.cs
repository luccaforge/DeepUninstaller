using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Xml.Linq;
using DeepUninstaller.Core.Util;
using Microsoft.Win32;

namespace DeepUninstaller.Core.Processes;

/// <summary>Tipo de mudança nativa usada para impedir um processo de reabrir.</summary>
public enum BlockKind
{
    /// <summary>Valor do registro (StartupApproved = o mesmo "Desabilitar" da aba Inicializar do Gerenciador de Tarefas, ou um ajuste do Windows).</summary>
    RegistryValue,
    /// <summary>Tipo de inicialização de um serviço (passa para Desativado).</summary>
    Service,
    /// <summary>Tarefa agendada (desativada).</summary>
    ScheduledTask,
    /// <summary>Bloqueio total do executável (Image File Execution Options, só para aquele caminho).</summary>
    ImageBlock,
}

/// <summary>Uma mudança feita no sistema, com o que havia antes para poder desfazer.</summary>
public sealed class BlockChange
{
    /// <summary>Lido pelos leitores de tela.</summary>
    public override string ToString() => $"{Title}, {StatusLabel}";

    public BlockKind Kind { get; set; }
    /// <summary>O que foi feito, em português, para mostrar na tela.</summary>
    public string Title { get; set; } = "";
    /// <summary>Chave do registro, nome do serviço, caminho da tarefa ou caminho do executável.</summary>
    public string Target { get; set; } = "";
    public string? ValueName { get; set; }
    /// <summary>"DWord" ou "Binary" (hex).</summary>
    public string? ValueKind { get; set; }
    public string? NewData { get; set; }
    public bool PrevExists { get; set; }
    public string? PrevKind { get; set; }
    public string? PrevData { get; set; }
    /// <summary>Serviço: modo anterior ("auto", "delayed-auto", "demand").</summary>
    public string? PrevStart { get; set; }
    /// <summary>Bloqueio total: o UseFilter já existia antes?</summary>
    public bool PrevUseFilter { get; set; }

    public bool Applied { get; set; }
    /// <summary>Gravado ANTES de mexer no Windows (journal). Se continuar ligado, o programa caiu no meio desta mudança.</summary>
    public bool Pending { get; set; }
    public string? Error { get; set; }

    [JsonIgnore] public bool StillApplied { get; set; } = true;
    [JsonIgnore] public string KindLabel => Kind switch
    {
        BlockKind.RegistryValue => L.T("Registro"),
        BlockKind.Service => L.T("Serviço"),
        BlockKind.ScheduledTask => L.T("Tarefa agendada"),
        _ => L.T("Bloqueio total"),
    };
    [JsonIgnore] public string StatusLabel => Error != null ? L.T("falhou") : Pending ? L.T("interrompido") : !Applied ? L.T("não aplicado") : StillApplied ? L.T("ativo") : L.T("desfeito pelo programa");
}

/// <summary>Um processo na quarentena de processos: tudo o que foi mudado para ele não reabrir.</summary>
public sealed class BlockedProcess
{
    /// <summary>Lido pelos leitores de tela.</summary>
    public override string ToString() => $"{Name}, {StateLabel}";

    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public string ExeName { get; set; } = "";
    public string? ExePath { get; set; }
    public long MemoryAtBlock { get; set; }
    public DateTime BlockedUtc { get; set; } = DateTime.UtcNow;
    public List<BlockChange> Changes { get; set; } = new();
    /// <summary>Executável a vigiar para saber se o bloqueio funcionou.</summary>
    public string? WatchExe { get; set; }
    /// <summary>Para executáveis compartilhados (WebView2): só conta se foi aberto por este programa (ex.: SearchHost.exe).</summary>
    public string? WatchParent { get; set; }
    /// <summary>Já recebeu o bloqueio forte.</summary>
    public bool Strong { get; set; }

    [JsonIgnore] public bool Running { get; set; }
    [JsonIgnore] public string CreatedLabel => BlockedUtc.ToLocalTime().ToString(L.DateTime);
    [JsonIgnore] public string MemoryLabel => MemoryAtBlock > 0 ? Format.Bytes(MemoryAtBlock) : "";
    [JsonIgnore] public bool Undone => Changes.Any(c => c.Applied && !c.StillApplied);
    [JsonIgnore] public string StateLabel =>
        Running ? L.T("ainda está rodando — o bloqueio não segurou") :
        Undone ? L.T("o programa desfez parte do bloqueio") :
        L.F($"{Changes.Count(c => c.Applied)} mudança(s) ativa(s){(Strong ? L.T(" • bloqueio forte") : "")}");
}

/// <summary>O que será feito para um processo não reabrir (ainda não aplicado).</summary>
public sealed class BlockPlan
{
    /// <summary>Grupo ao vivo (bloqueio normal). Nulo quando o plano reforça um bloqueio já existente.</summary>
    public ProcGroup? Group { get; init; }
    /// <summary>Bloqueio já existente que este plano reforça (bloqueio forte).</summary>
    public BlockedProcess? Extends { get; init; }
    public bool Strong { get; init; }
    public string Name => Group?.Name ?? Extends?.Name ?? "";
    public List<BlockChange> Changes { get; } = new();
    /// <summary>Explicações de onde vem a reabertura (para mostrar antes de aplicar).</summary>
    public List<string> Notes { get; } = new();
    /// <summary>Executáveis a encerrar depois de aplicar (ex.: o SearchHost, que reabre o WebView2).</summary>
    public List<string> KillPaths { get; } = new();
    public string? WatchExe { get; set; }
    public string? WatchParent { get; set; }
    public bool UsesImageBlock => Changes.Any(c => c.Kind == BlockKind.ImageBlock);
}

/// <summary>
/// Descobre o que faz um processo reabrir (inicialização, serviço, tarefa agendada, quem o abre) e desativa isso
/// do jeito nativo do Windows. Tudo fica registrado e pode ser desfeito; as mudanças continuam valendo com o
/// DeepUninstaller fechado, porque são configurações do próprio Windows.
/// </summary>
public static class ProcessBlocker
{
    private const string ApprovedRoot = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved";
    private const string IfeoRoot = @"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options";
    private const string IfeoFilterName = "DeepUninstaller";

    private static string StoreFile => Path.Combine(KnownDirs.DataRoot, "process-quarantine.json");
    private static readonly object FileGate = new();

    // Executáveis compartilhados por muitos programas: bloquear de vez quebraria tudo que usa o mesmo motor.
    private static readonly HashSet<string> NeverImageBlock = new(StringComparer.OrdinalIgnoreCase)
    {
        "msedgewebview2.exe", "msedge.exe", "conhost.exe", "rundll32.exe", "dllhost.exe", "svchost.exe", "java.exe", "javaw.exe",
        "python.exe", "pythonw.exe", "node.exe", "powershell.exe", "pwsh.exe", "cmd.exe", "wscript.exe", "cscript.exe",
        "cefsharp.browsersubprocess.exe", "explorer.exe", "deepuninstaller.exe",
    };

    /// <summary>Ajustes nativos conhecidos para processos que o Windows (ou um app da Microsoft) reabre por conta própria.</summary>
    private static readonly Dictionary<string, (string key, string value, int data, string title)[]> KnownTweaks = new(StringComparer.OrdinalIgnoreCase)
    {
        ["searchhost.exe"] = new[]
        {
            (@"HKCU\Software\Microsoft\Windows\CurrentVersion\Search", "BingSearchEnabled", 0, L.T("Pesquisa do Windows: desligar resultados da web (Bing)")),
            (@"HKCU\Software\Policies\Microsoft\Windows\Explorer", "DisableSearchBoxSuggestions", 1, L.T("Pesquisa do Windows: desligar sugestões da web")),
            (@"HKCU\Software\Microsoft\Windows\CurrentVersion\SearchSettings", "IsDynamicSearchBoxEnabled", 0, L.T("Pesquisa do Windows: desligar destaques da pesquisa")),
        },
        ["widgets.exe"] = new[]
        {
            (@"HKLM\SOFTWARE\Policies\Microsoft\Dsh", "AllowNewsAndInterests", 0, L.T("Desligar o painel de Widgets")),
        },
        ["widgetservice.exe"] = new[]
        {
            (@"HKLM\SOFTWARE\Policies\Microsoft\Dsh", "AllowNewsAndInterests", 0, L.T("Desligar o painel de Widgets")),
        },
        ["msedge.exe"] = new[]
        {
            (@"HKLM\SOFTWARE\Policies\Microsoft\Edge", "BackgroundModeEnabled", 0, L.T("Edge: não continuar rodando depois de fechado")),
            (@"HKLM\SOFTWARE\Policies\Microsoft\Edge", "StartupBoostEnabled", 0, L.T("Edge: desligar a inicialização acelerada")),
        },
        ["gamebar.exe"] = new[]
        {
            (@"HKCU\System\GameConfigStore", "GameDVR_Enabled", 0, L.T("Xbox Game Bar: desligar a gravação em segundo plano")),
            (@"HKCU\Software\Microsoft\Windows\CurrentVersion\GameDVR", "AppCaptureEnabled", 0, L.T("Xbox Game Bar: desligar a captura de jogos")),
        },
        ["gamebarftserver.exe"] = new[]
        {
            (@"HKCU\System\GameConfigStore", "GameDVR_Enabled", 0, L.T("Xbox Game Bar: desligar a gravação em segundo plano")),
            (@"HKCU\Software\Microsoft\Windows\CurrentVersion\GameDVR", "AppCaptureEnabled", 0, L.T("Xbox Game Bar: desligar a captura de jogos")),
        },
        ["gamebarpresencewriter.exe"] = new[]
        {
            (@"HKCU\System\GameConfigStore", "GameDVR_Enabled", 0, L.T("Xbox Game Bar: desligar a gravação em segundo plano")),
            (@"HKCU\Software\Microsoft\Windows\CurrentVersion\GameDVR", "AppCaptureEnabled", 0, L.T("Xbox Game Bar: desligar a captura de jogos")),
        },
    };

    /// <summary>
    /// Bloqueio forte para componentes do Windows que se reabrem sozinhos e não obedecem aos ajustes comuns.
    /// Chave = executável que precisa deixar de existir (o próprio processo ou quem o abre).
    /// </summary>
    private static readonly Dictionary<string, ((string key, string value, int data, string title)[] tweaks, string warning)> KnownStrong = new(StringComparer.OrdinalIgnoreCase)
    {
        ["searchhost.exe"] = (new[]
        {
            (@"HKLM\SOFTWARE\Policies\Microsoft\Windows\Windows Search", "DisableSearch", 1, L.T("Política do Windows: desativar a Pesquisa (menu Iniciar e barra de tarefas)")),
            (@"HKCU\Software\Microsoft\Windows\CurrentVersion\Search", "SearchboxTaskbarMode", 0, L.T("Esconder a busca da barra de tarefas")),
        }, L.T("A busca do menu Iniciar e da barra de tarefas deixa de funcionar até você restaurar. O menu Iniciar continua abrindo e mostrando seus apps; o Explorador de Arquivos continua buscando normalmente.")),
    };

    // ================= Bloqueio forte =================

    /// <summary>
    /// Plano para quando o bloqueio normal não segurou: bloqueia de vez quem reabre o processo (ou o próprio executável).
    /// Devolve um plano vazio (com notas) quando não existe opção segura.
    /// </summary>
    public static BlockPlan StrongPlan(BlockedProcess rec)
    {
        var plan = new BlockPlan { Extends = rec, Strong = true, WatchExe = rec.WatchExe ?? rec.ExePath, WatchParent = rec.WatchParent ?? InferParent(rec) };
        var existing = new HashSet<string>(rec.Changes.Where(c => c.Applied).Select(Sig), StringComparer.OrdinalIgnoreCase);
        void Add(BlockChange c) { if (existing.Add(Sig(c))) plan.Changes.Add(c); }

        foreach (var exe in new[] { rec.ExeName, plan.WatchParent }.Where(e => !string.IsNullOrEmpty(e)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!KnownStrong.TryGetValue(exe!, out var strong)) continue;
            foreach (var (key, value, data, title) in strong.tweaks)
                Add(new BlockChange { Kind = BlockKind.RegistryValue, Target = key, ValueName = value, ValueKind = "DWord", NewData = data.ToString(), Title = title });
            var path = RunningPaths(exe!).FirstOrDefault() ?? WellKnownPath(exe!);
            if (path != null)
            {
                Add(new BlockChange { Kind = BlockKind.ImageBlock, Target = path, Title = L.F($"Bloqueio total: impedir que {Path.GetFileName(path)} abra (só deste caminho)") });
                plan.KillPaths.Add(path);
            }
            plan.Notes.Add(strong.warning);
        }

        if (plan.Changes.Count == 0 && rec.ExePath != null && CanImageBlockPath(rec.ExePath))
        {
            Add(new BlockChange { Kind = BlockKind.ImageBlock, Target = rec.ExePath, Title = L.F($"Bloqueio total: impedir que {Path.GetFileName(rec.ExePath)} abra (só deste caminho)") });
            plan.KillPaths.Add(rec.ExePath);
            plan.Notes.Add(L.T("O programa não abre mais, nem se você abrir à mão, até restaurar em “Processos bloqueados”."));
        }
        if (rec.ExePath != null && !plan.KillPaths.Contains(rec.ExePath, StringComparer.OrdinalIgnoreCase) && plan.WatchParent == null) plan.KillPaths.Add(rec.ExePath);
        if (plan.Changes.Count == 0)
            plan.Notes.Add(L.F($"Não há bloqueio mais forte seguro para {rec.Name}: o executável é do Windows ou é usado por vários programas, e não conheço quem o reabre."));
        return plan;
    }

    /// <summary>Nome da subchave de filtro do IFEO para um caminho (estável: o mesmo caminho dá sempre o mesmo nome).</summary>
    internal static string IfeoFilterKey(string path)
    {
        var hash = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(path.ToLowerInvariant()));
        return IfeoFilterName + "_" + Convert.ToHexString(hash, 0, 4);
    }

    private static bool HasIfeoFilters(RegistryKey exeKey)
    {
        foreach (var name in exeKey.GetSubKeyNames())
        {
            try { using var sk = exeKey.OpenSubKey(name); if (sk?.GetValue("FilterFullPath") != null) return true; }
            catch (Exception swallowed) { Log.Swallowed(swallowed); }
        }
        return false;
    }

    private static string Sig(BlockChange c) => $"{c.Kind}|{c.Target}|{c.ValueName}";

    /// <summary>Bloqueios antigos não guardavam quem abre o processo; o nome do grupo ("WebView2 de SearchHost") diz.</summary>
    private static string? InferParent(BlockedProcess rec)
    {
        if (!NeverImageBlock.Contains(rec.ExeName)) return null;
        var m = System.Text.RegularExpressions.Regex.Match(rec.Name, @"\bde\s+(\S+)$");
        return m.Success ? m.Groups[1].Value + ".exe" : null;
    }

    private static string? WellKnownPath(string exe) => exe.Equals("searchhost.exe", StringComparison.OrdinalIgnoreCase)
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), @"SystemApps\MicrosoftWindows.Client.CBS_cw5n1h2txyewy\SearchHost.exe") is var p && File.Exists(p) ? p : null
        : null;

    private static bool CanImageBlockPath(string path)
    {
        if (!File.Exists(path) || NeverImageBlock.Contains(Path.GetFileName(path))) return false;
        var win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (path.StartsWith(win, StringComparison.OrdinalIgnoreCase)) return false;
        try { return !(System.Diagnostics.FileVersionInfo.GetVersionInfo(path).CompanyName?.Contains("Microsoft", StringComparison.OrdinalIgnoreCase) ?? false); }
        catch { return true; }
    }

    // ================= Conferir se segurou =================

    private sealed record LiveProc(int Pid, int ParentPid, string Name, string? Path, string? Cmd, DateTime? CreatedUtc);

    private static List<LiveProc> LiveProcesses()
    {
        var list = new List<LiveProc>();
        try
        {
            using var searcher = new System.Management.ManagementObjectSearcher("SELECT ProcessId, ParentProcessId, Name, ExecutablePath, CommandLine, CreationDate FROM Win32_Process");
            foreach (System.Management.ManagementBaseObject o in searcher.Get())
            {
                try
                {
                    DateTime? created = null;
                    if (o["CreationDate"] is string cd && cd.Length > 0)
                        try { created = System.Management.ManagementDateTimeConverter.ToDateTime(cd).ToUniversalTime(); } catch (Exception swallowed) { Log.Swallowed(swallowed); }
                    list.Add(new LiveProc((int)(uint)o["ProcessId"], (int)(uint)o["ParentProcessId"], o["Name"] as string ?? "", o["ExecutablePath"] as string, o["CommandLine"] as string, created));
                }
                catch (Exception swallowed) { Log.Swallowed(swallowed); }
                finally { o.Dispose(); }
            }
        }
        catch (Exception swallowed) { Log.Swallowed(swallowed); }
        return list;
    }

    private static IEnumerable<string> RunningPaths(string exeName) =>
        LiveProcesses().Where(p => p.Name.Equals(exeName, StringComparison.OrdinalIgnoreCase) && p.Path != null).Select(p => p.Path!).Distinct(StringComparer.OrdinalIgnoreCase);

    /// <summary>O processo bloqueado está rodando agora?</summary>
    public static bool IsRunning(BlockedProcess rec) => IsRunning(rec, LiveProcesses(), null);

    /// <summary>
    /// O processo bloqueado foi ABERTO DE NOVO depois de <paramref name="sinceUtc"/>? Um processo antigo que ainda não
    /// fechou (ex.: a janela está perguntando se quer salvar) não conta como "reabriu".
    /// </summary>
    public static bool ReopenedSince(BlockedProcess rec, DateTime sinceUtc) => IsRunning(rec, LiveProcesses(), sinceUtc);

    private static bool IsRunning(BlockedProcess rec, List<LiveProc> live, DateTime? sinceUtc)
    {
        var exe = rec.WatchExe ?? rec.ExePath;
        var parent = rec.WatchParent ?? InferParent(rec);
        var byPid = live.GroupBy(p => p.Pid).ToDictionary(x => x.Key, x => x.First());
        foreach (var p in live)
        {
            if (sinceUtc != null && p.CreatedUtc != null && p.CreatedUtc < sinceUtc.Value) continue;
            bool same = exe != null && p.Path != null ? SamePath(p.Path, exe) : p.Name.Equals(rec.ExeName, StringComparison.OrdinalIgnoreCase);
            if (!same) continue;
            if (parent == null) return true;
            if (p.Cmd?.Contains("--webview-exe-name=" + parent, StringComparison.OrdinalIgnoreCase) == true) return true;
            if (byPid.TryGetValue(p.ParentPid, out var pp) && pp.Name.Equals(parent, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    /// <summary>Encerra todos os processos destes executáveis (usado depois do bloqueio forte).</summary>
    public static void KillPaths(IEnumerable<string> paths)
    {
        var targets = paths.ToList();
        if (targets.Count == 0) return;
        foreach (var p in LiveProcesses().Where(p => p.Path != null && targets.Any(t => SamePath(p.Path, t))))
        {
            if (p.Pid == Environment.ProcessId) continue;
            try { using var proc = System.Diagnostics.Process.GetProcessById(p.Pid); proc.Kill(true); proc.WaitForExit(3000); } catch (Exception swallowed) { Log.Swallowed(swallowed); }
        }
    }

    // ================= Planejar =================

    /// <summary>Descobre o que reabre o programa e monta a lista de mudanças. Não muda nada.</summary>
    public static BlockPlan Plan(ProcGroup g)
    {
        var plan = new BlockPlan
        {
            Group = g, WatchExe = g.ExePath,
            // Executável compartilhado (WebView2): só conta como "reabriu" se for de novo o mesmo dono.
            WatchParent = NeverImageBlock.Contains(g.ExeName) ? g.Parent?.ExeName : null,
        };
        if (!g.CanClose) { plan.Notes.Add(L.T("Este processo é essencial do Windows (ou é o próprio DeepUninstaller) e não pode ser bloqueado.")); return plan; }

        var seenTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(BlockChange c) { if (seenTargets.Add($"{c.Kind}|{c.Target}|{c.ValueName}")) plan.Changes.Add(c); }

        var startup = ReadStartupSources();
        var services = ReadServices();
        var tasks = ReadTasks();

        // 1) O próprio programa. Executável compartilhado (powershell, node, svchost...): o caminho sozinho não identifica
        //    o programa, então só valem inicializações/tarefas com os MESMOS argumentos, e só os serviços que ele hospeda.
        var shared = IsSharedExe(g.ExeName);
        var cmdLines = shared ? g.Procs.Select(p => p.CommandLine).Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c!).ToList() : null;
        AddMechanisms(g.ExePath, g.Services.Select(s => s.Name), startup, services, tasks, Add, plan.Notes, null, allowServices: true, cmdLines);
        AddStoreApp(g.ExePath, g.Name, Add);
        AddTweaks(g.ExeName, Add, plan.Notes);

        // 2) Quem o abre (o "pai"): muitas vezes é ele que reabre o processo assim que você o fecha.
        var depth = 0;
        for (var p = g.Parent; p != null && depth < 3; p = p.Parent, depth++)
        {
            AddTweaks(p.ExeName, Add, plan.Notes);
            if (p.IsSelf || p.Verdict is ProcVerdict.Critical or ProcVerdict.Suspicious) continue;
            // Explorer, cmd, powershell, componentes do Windows...: abrem de tudo. Desativar a inicialização ou as
            // tarefas deles atingiria programas que não têm nada a ver com este.
            if (IsSharedExe(p.ExeName) || IsWindowsPath(p.ExePath)) continue;
            var before = plan.Changes.Count;
            AddMechanisms(p.ExePath, p.Services.Select(s => s.Name), startup, services, tasks, Add, plan.Notes, p.Name,
                allowServices: !(p.Company?.Contains("Microsoft", StringComparison.OrdinalIgnoreCase) ?? false));
            if (plan.Changes.Count > before) plan.Notes.Add(L.F($"É aberto por {p.Name}; ele também deixa de iniciar sozinho."));
        }

        // 3) Nada encontrado: último recurso, bloquear o executável daquele caminho.
        if (plan.Changes.Count == 0 && CanImageBlock(g))
        {
            Add(new BlockChange
            {
                Kind = BlockKind.ImageBlock, Target = g.ExePath!,
                Title = L.F($"Bloqueio total: impedir que {Path.GetFileName(g.ExePath)} abra (só deste caminho)"),
            });
            plan.Notes.Add(L.T("Não achei inicialização, serviço nem tarefa que o reabra; ele é reaberto por dentro de outro programa. ") +
                           L.T("O bloqueio total impede o executável de abrir, até mesmo se você abrir à mão, até restaurar na quarentena."));
        }
        if (plan.Changes.Count == 0)
            plan.Notes.Add(L.T("Não encontrei nenhuma configuração do Windows que o reabra. Também não é seguro bloqueá-lo de vez: ") +
                           L.T("ele é do Windows ou da Microsoft, é um motor usado por vários programas, ou o caminho dele não pôde ser lido."));
        return plan;
    }

    internal static bool IsSharedExe(string exeName) => NeverImageBlock.Contains(exeName);

    private static bool IsWindowsPath(string? path) =>
        path != null && path.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.Windows) + "\\", StringComparison.OrdinalIgnoreCase);

    private static bool CanImageBlock(ProcGroup g)
    {
        if (g.ExePath == null || !File.Exists(g.ExePath)) return false;
        if (NeverImageBlock.Contains(Path.GetFileName(g.ExePath))) return false;
        if (g.Company?.Contains("Microsoft", StringComparison.OrdinalIgnoreCase) ?? false) return false;
        var win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        return !g.ExePath.StartsWith(win, StringComparison.OrdinalIgnoreCase);
    }

    private static void AddMechanisms(string? exe, IEnumerable<string> ownServices, List<StartupSource> startup, List<SvcSource> services,
        List<TaskSource> tasks, Action<BlockChange> add, List<string> notes, string? via, bool allowServices, List<string>? sharedCmdLines = null)
    {
        var suffix = via != null ? L.F($" (abre {via})") : "";
        bool Match(string? srcExe, string? srcArgs) =>
            exe != null && SamePath(srcExe, exe) && (sharedCmdLines == null || ArgsMatch(srcArgs, sharedCmdLines));
        if (exe != null)
        {
            foreach (var s in startup.Where(s => Match(s.Exe, s.Args) && !s.Disabled))
                add(new BlockChange
                {
                    Kind = BlockKind.RegistryValue, Target = s.ApprovedKey, ValueName = s.Name, ValueKind = "Binary",
                    NewData = DisabledStamp(), Title = L.F($"Não iniciar com o Windows: {s.Name} ({s.Where}){suffix}"),
                });
            foreach (var t in tasks.Where(t => Match(t.Exe, t.Args)))
                add(new BlockChange { Kind = BlockKind.ScheduledTask, Target = t.Path, Title = L.F($"Desativar a tarefa agendada {t.Path}{suffix}") });
        }
        if (!allowServices) return;
        var names = new HashSet<string>(ownServices, StringComparer.OrdinalIgnoreCase);
        // svchost hospeda centenas de serviços: procurar "todos os serviços deste executável" desativaria o Windows inteiro.
        if (exe != null && sharedCmdLines == null) foreach (var s in services.Where(s => SamePath(s.Exe, exe))) names.Add(s.Name);
        foreach (var name in names)
        {
            var s = services.FirstOrDefault(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (s == null || s.Start is not (2 or 3)) continue;   // já desativado, ou é driver/boot
            add(new BlockChange
            {
                Kind = BlockKind.Service, Target = s.Name,
                Title = L.F($"Serviço {s.Display}: passar de {(s.Start == 2 ? L.T("automático") : "manual")} para desativado{suffix}"),
            });
        }
    }

    /// <summary>Os argumentos da inicialização/tarefa aparecem na linha de comando do processo? (ex.: o mesmo script .ps1)</summary>
    internal static bool ArgsMatch(string? args, IEnumerable<string> cmdLines)
    {
        var a = NormCmd(args);
        return a.Length >= 3 && cmdLines.Any(c => NormCmd(c).Contains(a, StringComparison.Ordinal));
    }

    private static string NormCmd(string? s) => string.IsNullOrWhiteSpace(s) ? ""
        : System.Text.RegularExpressions.Regex.Replace(UserContext.ExpandForUser(s).Replace("\"", ""), @"\s+", " ").Trim().ToLowerInvariant();

    /// <summary>O que vem depois do executável numa linha de comando.</summary>
    internal static string? ArgsOf(string? command)
    {
        if (string.IsNullOrWhiteSpace(command)) return null;
        var s = command.Trim();
        if (s.StartsWith('"')) { var end = s.IndexOf('"', 1); return end > 0 ? s[(end + 1)..].Trim() : null; }
        var i = s.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        return i > 0 ? s[(i + 4)..].Trim() : null;
    }

    /// <summary>App da Loja (pasta WindowsApps): desliga "Permitir que o app rode em segundo plano", o mesmo das Configurações.</summary>
    private static void AddStoreApp(string? exe, string name, Action<BlockChange> add)
    {
        var family = PackageFamily(exe);
        if (family == null) return;
        var key = $@"HKCU\Software\Microsoft\Windows\CurrentVersion\BackgroundAccessApplications\{family}";
        add(new BlockChange { Kind = BlockKind.RegistryValue, Target = key, ValueName = "Disabled", ValueKind = "DWord", NewData = "1", Title = L.F($"{name}: não rodar em segundo plano (app da Loja)") });
        add(new BlockChange { Kind = BlockKind.RegistryValue, Target = key, ValueName = "DisabledByUser", ValueKind = "DWord", NewData = "1", Title = L.F($"{name}: marcar como desligado pelo usuário") });
    }

    /// <summary>"...\WindowsApps\Nome_1.2.3.0_x64__8wekyb3d8bbwe\app.exe" → "Nome_8wekyb3d8bbwe".</summary>
    internal static string? PackageFamily(string? exe)
    {
        if (exe == null) return null;
        var m = System.Text.RegularExpressions.Regex.Match(exe, @"\\WindowsApps\\([^\\_]+)_[^\\_]+_[^\\_]*_[^\\_]*_([a-z0-9]{13})\\", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return m.Success ? $"{m.Groups[1].Value}_{m.Groups[2].Value}" : null;
    }

    private static void AddTweaks(string exeName, Action<BlockChange> add, List<string> notes)
    {
        if (!KnownTweaks.TryGetValue(exeName, out var tweaks)) return;
        var note = L.T("Ajustes do Windows reduzem o uso em segundo plano, mas o Windows ainda pode abrir o processo quando você usar o recurso.");
        if (!notes.Contains(note)) notes.Add(note);
        foreach (var (key, value, data, title) in tweaks)
            add(new BlockChange { Kind = BlockKind.RegistryValue, Target = key, ValueName = value, ValueKind = "DWord", NewData = data.ToString(), Title = title });
    }

    // ================= Aplicar / desfazer =================

    /// <summary>Aplica o plano e grava na quarentena de processos. Devolve o registro (com erros por item, se houver).</summary>
    public static BlockedProcess Apply(BlockPlan plan)
    {
        var rec = plan.Extends ?? new BlockedProcess
        {
            Name = plan.Group!.Name, ExeName = plan.Group.ExeName, ExePath = plan.Group.ExePath, MemoryAtBlock = plan.Group.Memory,
        };
        rec.WatchExe ??= plan.WatchExe;
        rec.WatchParent ??= plan.WatchParent;
        if (plan.Strong) rec.Strong = true;
        // Journal: cada mudança é gravada, com o estado anterior, ANTES de ser feita. Se o PC desligar no meio, tudo o que
        // foi mudado continua na lista e pode ser desfeito.
        InProgress.TryAdd(rec.Id, true);
        try
        {
            foreach (var c in plan.Changes)
            {
                rec.Changes.Add(c);
                try
                {
                    Capture(c);
                    c.Pending = true;
                    Update(rec);
                    ApplyOne(c);
                    c.Applied = true; c.Error = null;
                }
                catch (Exception ex)
                {
                    c.Error = ex.Message;
                    // Falhou, mas chegou a mudar algo? Então continua restaurável.
                    c.Applied = c.Pending && c.Kind != BlockKind.Service && WasChanged(c);
                }
                c.Pending = false;
                Update(rec);
            }
        }
        finally { InProgress.TryRemove(rec.Id, out _); }
        // Serviços desativados também são parados agora (o Windows não reinicia um serviço parado de propósito).
        foreach (var c in plan.Changes.Where(c => c.Kind == BlockKind.Service && c.Applied)) ProcUtil.Run("sc.exe", $"stop \"{c.Target}\"", 15000);
        if (plan.Changes.Any(c => c.Applied)) KillPaths(plan.KillPaths);
        // Nada deu certo num bloqueio novo: não deixa um registro vazio na lista.
        if (plan.Extends == null && !rec.Changes.Any(c => c.Applied)) Forget(rec);
        return rec;
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> InProgress = new();

    /// <summary>A mudança pendente chegou a ser feita? (o novo valor está lá e não era o que já havia)</summary>
    private static bool WasChanged(BlockChange c) => c.Kind switch
    {
        BlockKind.Service => ReadDword(ServiceKey(c.Target), "Start") == 4 && c.PrevStart != "disabled",
        BlockKind.ScheduledTask => File.Exists(TaskFile(c.Target)) && IsApplied(c),
        BlockKind.RegistryValue => IsApplied(c) && !(c.PrevExists && c.PrevData == c.NewData),
        _ => IsApplied(c),
    };

    /// <summary>Confere bloqueios interrompidos no meio (queda de energia, travamento): o que foi mudado fica restaurável.</summary>
    internal static bool Reconcile(List<BlockedProcess> all)
    {
        bool any = false;
        foreach (var rec in all.Where(r => !InProgress.ContainsKey(r.Id)))
            foreach (var c in rec.Changes.Where(c => c.Pending))
            {
                c.Applied = WasChanged(c);
                c.Pending = false;
                if (!c.Applied) c.Error = L.T("Interrompido antes de aplicar");
                any = true;
                Log.Warn($"Bloqueio de {rec.Name} tinha sido interrompido: {c.Title} ({(c.Applied ? "aplicado" : "não aplicado")})");
            }
        return any;
    }

    /// <summary>
    /// Tira da lista SEM desfazer nada no Windows. Para bloqueios que não dá mais para restaurar (o programa foi removido, por exemplo).
    /// </summary>
    public static void Forget(BlockedProcess rec)
    {
        lock (FileGate)
        {
            var all = Load();
            if (all.RemoveAll(r => r.Id == rec.Id) > 0) Save(all);
        }
    }

    /// <summary>Aplica de novo o que o programa desfez (ex.: um atualizador religou o serviço).</summary>
    public static void Reapply(BlockedProcess rec)
    {
        foreach (var c in rec.Changes.Where(c => c.Applied && !IsApplied(c)))
        {
            try
            {
                ApplyOne(c);   // o "antes" original (Capture) continua valendo
                c.Error = null;
            }
            catch (Exception ex) { c.Error = ex.Message; }
        }
        Update(rec);
    }

    /// <summary>Desfaz tudo e tira da quarentena. Devolve os erros (vazio = tudo restaurado).</summary>
    public static List<string> Restore(BlockedProcess rec)
    {
        var errors = new List<string>();
        foreach (var c in Enumerable.Reverse(rec.Changes).Where(c => c.Applied || c.Pending).ToList())
        {
            c.Pending = false;
            try { RestoreOne(c); c.Applied = false; c.Error = null; Update(rec); }
            catch (Exception ex) { c.Error = ex.Message; errors.Add($"{c.Title}: {ex.Message}"); }
        }
        lock (FileGate)
        {
            var all = Load();
            all.RemoveAll(r => r.Id == rec.Id);
            if (errors.Count > 0) all.Add(rec);
            Save(all);
        }
        return errors;
    }

    private static string ServiceKey(string name) => $@"HKLM\SYSTEM\CurrentControlSet\Services\{name}";
    private static string TaskFile(string path) => Path.Combine(KnownDirs.TasksDir, path.TrimStart('\\'));

    /// <summary>Anota o estado atual, sem mudar nada (o que será gravado no journal).</summary>
    private static void Capture(BlockChange c)
    {
        switch (c.Kind)
        {
            case BlockKind.RegistryValue:
            {
                using var k = RegUtil.Open(c.Target);
                var v = k?.GetValue(c.ValueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                c.PrevExists = v != null;
                if (v != null) { c.PrevKind = k!.GetValueKind(c.ValueName).ToString(); c.PrevData = Encode(v); }
                break;
            }
            case BlockKind.Service:
            {
                var start = ReadDword(ServiceKey(c.Target), "Start");
                c.PrevStart = start == 2 ? (ReadDword(ServiceKey(c.Target), "DelayedAutostart") == 1 ? "delayed-auto" : "auto") : start == 4 ? "disabled" : "demand";
                break;
            }
            case BlockKind.ImageBlock:
            {
                // Um filtro por caminho: dois executáveis com o mesmo nome em pastas diferentes não se sobrescrevem.
                c.ValueName ??= IfeoFilterKey(c.Target);
                using var k = RegUtil.Open($@"{IfeoRoot}\{Path.GetFileName(c.Target)}");
                c.PrevUseFilter = k?.GetValue("UseFilter") != null;
                break;
            }
        }
    }

    private static void ApplyOne(BlockChange c)
    {
        switch (c.Kind)
        {
            case BlockKind.RegistryValue:
            {
                using var w = CreateKey(c.Target);
                if (c.ValueKind == "Binary") w.SetValue(c.ValueName, Convert.FromHexString(c.NewData!), RegistryValueKind.Binary);
                else w.SetValue(c.ValueName, int.Parse(c.NewData!), RegistryValueKind.DWord);
                break;
            }
            case BlockKind.Service:
            {
                var (code, output) = ProcUtil.Run("sc.exe", $"config \"{c.Target}\" start= disabled", 15000);
                if (code != 0) throw new InvalidOperationException(output.Trim());
                break;
            }
            case BlockKind.ScheduledTask:
            {
                var (code, output) = ProcUtil.Run("schtasks.exe", $"/Change /TN \"{c.Target}\" /Disable", 15000);
                if (code != 0) throw new InvalidOperationException(output.Trim());
                break;
            }
            case BlockKind.ImageBlock:
            {
                var stub = Path.Combine(Environment.SystemDirectory, "systray.exe");   // sai na hora, sem janela
                if (!File.Exists(stub)) throw new InvalidOperationException(L.T("systray.exe não encontrado no Windows."));
                var exeKey = $@"{IfeoRoot}\{Path.GetFileName(c.Target)}";
                c.ValueName ??= IfeoFilterKey(c.Target);
                using var k = CreateKey(exeKey);
                k.SetValue("UseFilter", 1, RegistryValueKind.DWord);
                using var f = k.CreateSubKey(c.ValueName, true);
                f.SetValue("FilterFullPath", c.Target, RegistryValueKind.String);
                f.SetValue("Debugger", stub, RegistryValueKind.String);
                break;
            }
        }
    }

    private static void RestoreOne(BlockChange c)
    {
        switch (c.Kind)
        {
            case BlockKind.RegistryValue:
            {
                using var k = RegUtil.Open(c.Target, writable: true);
                if (k == null) return;
                if (!c.PrevExists) { k.DeleteValue(c.ValueName!, false); return; }
                var kind = Enum.TryParse<RegistryValueKind>(c.PrevKind, out var pk) ? pk : RegistryValueKind.Binary;
                k.SetValue(c.ValueName, Decode(c.PrevData!, kind), kind);
                break;
            }
            case BlockKind.Service:
            {
                if (!RegUtil.Exists(ServiceKey(c.Target))) return;   // o serviço foi desinstalado: não há o que devolver
                var (code, output) = ProcUtil.Run("sc.exe", $"config \"{c.Target}\" start= {c.PrevStart ?? "demand"}", 15000);
                if (code != 0) throw new InvalidOperationException(output.Trim());
                if (c.PrevStart is "auto" or "delayed-auto") ProcUtil.Run("sc.exe", $"start \"{c.Target}\"", 15000);
                break;
            }
            case BlockKind.ScheduledTask:
            {
                if (!File.Exists(TaskFile(c.Target))) return;        // a tarefa foi apagada junto com o programa
                var (code, output) = ProcUtil.Run("schtasks.exe", $"/Change /TN \"{c.Target}\" /Enable", 15000);
                if (code != 0) throw new InvalidOperationException(output.Trim());
                break;
            }
            case BlockKind.ImageBlock:
            {
                var exeKey = $@"{IfeoRoot}\{Path.GetFileName(c.Target)}";
                using var k = RegUtil.Open(exeKey, writable: true);
                if (k == null) return;
                k.DeleteSubKeyTree(c.ValueName ?? IfeoFilterName, false);
                // Só tira o UseFilter quando não sobra nenhum filtro (de outro bloqueio nosso ou de outro programa).
                if (!HasIfeoFilters(k)) k.DeleteValue("UseFilter", false);
                // A chave do executável foi criada por nós e ficou vazia: remove.
                if (k.ValueCount == 0 && k.SubKeyCount == 0)
                {
                    using var parent = RegUtil.Open(IfeoRoot, writable: true);
                    parent?.DeleteSubKey(Path.GetFileName(c.Target), false);
                }
                break;
            }
        }
    }

    /// <summary>A mudança continua valendo? (programas às vezes religam o que foi desligado ao atualizar.)</summary>
    public static bool IsApplied(BlockChange c)
    {
        try
        {
            switch (c.Kind)
            {
                case BlockKind.RegistryValue:
                {
                    using var k = RegUtil.Open(c.Target);
                    var v = k?.GetValue(c.ValueName);
                    if (v == null) return false;
                    if (c.ValueKind == "Binary")
                    {
                        var want = Convert.FromHexString(c.NewData!)[0];
                        // StartupApproved: qualquer primeiro byte ímpar = desabilitado (o Gerenciador de Tarefas usa 03 e 07).
                        return v is byte[] b && b.Length > 0 && (b[0] == want || ((want & 1) == 1 && (b[0] & 1) == 1));
                    }
                    return v.ToString() == c.NewData;
                }
                case BlockKind.Service:
                    return ReadDword($@"HKLM\SYSTEM\CurrentControlSet\Services\{c.Target}", "Start") is 4 or null;
                case BlockKind.ScheduledTask:
                {
                    var file = Path.Combine(KnownDirs.TasksDir, c.Target.TrimStart('\\'));
                    if (!File.Exists(file)) return true;   // a tarefa sumiu: continua sem reabrir
                    return ReadTaskEnabled(file) == false;
                }
                case BlockKind.ImageBlock:
                {
                    using var f = RegUtil.Open($@"{IfeoRoot}\{Path.GetFileName(c.Target)}\{c.ValueName ?? IfeoFilterName}");
                    return f != null && f.GetValue("Debugger") != null && SamePath(f.GetValue("FilterFullPath") as string, c.Target);
                }
            }
        }
        catch (Exception swallowed) { Log.Swallowed(swallowed); }
        return true;
    }

    // ================= Quarentena (arquivo) =================

    public static List<BlockedProcess> Load()
    {
        lock (FileGate)
        {
            if (!File.Exists(StoreFile)) return new();
            try { return JsonSerializer.Deserialize<List<BlockedProcess>>(File.ReadAllText(StoreFile)) ?? new(); }
            catch (Exception ex)
            {
                // Arquivo corrompido: NUNCA devolver lista vazia em silêncio — o próximo Save apagaria o registro de
                // bloqueios ainda ativos no Windows (IFEO, serviços), e ninguém mais conseguiria desfazê-los.
                Log.Error("process-quarantine.json corrompido", ex);
                try { File.Copy(StoreFile, StoreFile + $".corrompido-{DateTime.Now:yyyyMMdd-HHmmss}", overwrite: true); }
                catch (Exception swallowed) { Log.Swallowed(swallowed); }
                try
                {
                    var bak = StoreFile + ".bak";
                    if (File.Exists(bak)) return JsonSerializer.Deserialize<List<BlockedProcess>>(File.ReadAllText(bak)) ?? new();
                }
                catch (Exception swallowed) { Log.Swallowed(swallowed); }
                return new();
            }
        }
    }

    /// <summary>Lista a quarentena conferindo, item por item, se o bloqueio ainda está de pé.</summary>
    public static List<BlockedProcess> LoadWithStatus()
    {
        List<BlockedProcess> list;
        lock (FileGate)
        {
            list = Load();
            if (Reconcile(list)) Save(list);
        }
        var live = LiveProcesses();
        foreach (var r in list)
        {
            foreach (var c in r.Changes) c.StillApplied = !c.Applied || IsApplied(c);
            r.Running = IsRunning(r, live, null);
        }
        return list.OrderByDescending(r => r.BlockedUtc).ToList();
    }

    private static void Update(BlockedProcess rec)
    {
        lock (FileGate)
        {
            var all = Load();
            var i = all.FindIndex(r => r.Id == rec.Id);
            if (i >= 0) all[i] = rec; else all.Add(rec);
            Save(all);
        }
    }

    private static void Save(List<BlockedProcess> all)
    {
        lock (FileGate)
            AtomicFile.WriteAllText(StoreFile, JsonSerializer.Serialize(all, new JsonSerializerOptions { WriteIndented = true }), keepBackup: true);
    }

    /// <summary>
    /// Desfaz TODOS os bloqueios (usado ao desinstalar o DeepUninstaller): sem isso, programas continuariam impedidos
    /// de abrir — inclusive pelo Debugger do IFEO — sem nenhuma explicação para o usuário.
    /// Os que não puderam ser desfeitos continuam no arquivo.
    /// </summary>
    public static List<string> RestoreAll()
    {
        var errors = new List<string>();
        foreach (var rec in Load())
        {
            try { errors.AddRange(Restore(rec).Select(e => $"{rec.Name}: {e}")); }
            catch (Exception ex) { errors.Add($"{rec.Name}: {ex.Message}"); }
        }
        return errors;
    }

    // ================= Leitura do sistema =================

    internal sealed record StartupSource(string Name, string? Exe, string? Args, string ApprovedKey, string Where, bool Disabled);
    private sealed record SvcSource(string Name, string Display, string? Exe, int? Start);
    private sealed record TaskSource(string Path, string? Exe, string? Args);

    /// <summary>Tudo o que inicia com o Windows (chaves Run e pastas Inicializar), marcando o que foi desabilitado no Gerenciador de Tarefas.</summary>
    internal static List<StartupSource> ReadStartupSources()
    {
        var list = new List<StartupSource>();
        var runs = new (string run, string approved, string where)[]
        {
            (@"HKCU\Software\Microsoft\Windows\CurrentVersion\Run", $@"HKCU\{ApprovedRoot}\Run", L.T("inicialização do usuário")),
            (@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Run", $@"HKLM\{ApprovedRoot}\Run", L.T("inicialização de todos os usuários")),
            (@"HKLM\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Run", $@"HKLM\{ApprovedRoot}\Run32", L.T("inicialização de todos os usuários")),
        };
        foreach (var (run, approved, where) in runs)
        {
            try
            {
                using var k = RegUtil.Open(run);
                if (k == null) continue;
                foreach (var name in k.GetValueNames())
                {
                    var cmd = RegUtil.GetString(k, name);
                    list.Add(new StartupSource(name, ProcessCollector.ExtractExe(cmd), ArgsOf(cmd), approved, where, IsApprovedDisabled(approved, name)));
                }
            }
            catch (Exception swallowed) { Log.Swallowed(swallowed); }
        }
        foreach (var (folder, approved) in new[]
                 {
                     (KnownDirs.Startup, $@"HKCU\{ApprovedRoot}\StartupFolder"),
                     (Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup), $@"HKLM\{ApprovedRoot}\StartupFolder"),
                 })
        {
            if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder)) continue;
            foreach (var f in PathUtil.Files(folder))
            {
                var name = Path.GetFileName(f);
                if (name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)) continue;
                var exe = f.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) ? ShortcutTarget(f) : f.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? f : null;
                list.Add(new StartupSource(name, exe, null, approved, L.T("pasta Inicializar"), IsApprovedDisabled(approved, name)));
            }
        }
        return list;
    }

    private static bool IsApprovedDisabled(string approvedKey, string name)
    {
        try
        {
            using var k = RegUtil.Open(approvedKey);
            return k?.GetValue(name) is byte[] { Length: > 0 } b && (b[0] & 1) == 1;
        }
        catch { return false; }
    }

    /// <summary>"03 00 00 00" + hora atual: o mesmo formato que o Gerenciador de Tarefas grava ao desabilitar.</summary>
    internal static string DisabledStamp()
    {
        var bytes = new byte[12];
        bytes[0] = 3;
        BitConverter.GetBytes(DateTime.UtcNow.ToFileTimeUtc()).CopyTo(bytes, 4);
        return Convert.ToHexString(bytes);
    }

    /// <summary>Lê o alvo de um atalho .lnk procurando o primeiro caminho de .exe dentro dele (sem COM).</summary>
    internal static string? ShortcutTarget(string lnk)
    {
        try
        {
            var bytes = File.ReadAllBytes(lnk);
            foreach (var text in new[] { Encoding.Unicode.GetString(bytes), Encoding.Latin1.GetString(bytes) })
            {
                var m = System.Text.RegularExpressions.Regex.Match(text, @"[A-Za-z]:\\[^\0""<>|*?]{1,240}?\.exe", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                if (m.Success) return m.Value;
            }
        }
        catch (Exception swallowed) { Log.Swallowed(swallowed); }
        return null;
    }

    private static List<SvcSource> ReadServices()
    {
        var list = new List<SvcSource>();
        const string root = @"HKLM\SYSTEM\CurrentControlSet\Services";
        foreach (var name in RegUtil.SubKeys(root))
        {
            using var k = RegUtil.Open($@"{root}\{name}");
            if (k == null) continue;
            var type = k.GetValue("Type") as int? ?? 0;
            if ((type & 0x30) == 0) continue;   // só serviços Win32 (não drivers)
            var display = RegUtil.GetString(k, "DisplayName") ?? name;
            if (display.StartsWith('@')) display = name;
            list.Add(new SvcSource(name, display, ProcessCollector.ExtractExe(RegUtil.GetString(k, "ImagePath")), k.GetValue("Start") as int?));
        }
        return list;
    }

    private static List<TaskSource> ReadTasks()
    {
        var list = new List<TaskSource>();
        IEnumerable<string> files;
        try { files = Directory.EnumerateFiles(KnownDirs.TasksDir, "*", PathUtil.Deep).ToList(); } catch { return list; }
        foreach (var f in files)
        {
            try
            {
                var doc = XDocument.Load(f);
                var ns = doc.Root?.Name.Namespace ?? XNamespace.None;
                if (ReadTaskEnabled(doc, ns) == false) continue;
                foreach (var cmd in doc.Descendants(ns + "Command"))
                {
                    var exe = ProcessCollector.ExtractExe(cmd.Value) ?? UserContext.ExpandForUser(cmd.Value.Trim().Trim('"'));
                    var args = cmd.Parent?.Element(ns + "Arguments")?.Value;
                    list.Add(new TaskSource(f[KnownDirs.TasksDir.Length..].Replace('/', '\\').EnsureLeadingBackslash(), exe, args));
                }
            }
            catch (Exception swallowed) { Log.Swallowed(swallowed); }
        }
        return list;
    }

    private static bool? ReadTaskEnabled(string file)
    {
        try { var doc = XDocument.Load(file); return ReadTaskEnabled(doc, doc.Root?.Name.Namespace ?? XNamespace.None); } catch { return null; }
    }

    private static bool? ReadTaskEnabled(XDocument doc, XNamespace ns)
    {
        var e = doc.Root?.Element(ns + "Settings")?.Element(ns + "Enabled")?.Value;
        return e == null ? true : !e.Trim().Equals("false", StringComparison.OrdinalIgnoreCase);
    }

    private static string EnsureLeadingBackslash(this string s) => s.StartsWith('\\') ? s : "\\" + s;

    // ================= Utilitários =================

    private static bool SamePath(string? a, string b)
    {
        if (string.IsNullOrWhiteSpace(a)) return false;
        try
        {
            return string.Equals(Path.GetFullPath(UserContext.ExpandForUser(a.Trim().Trim('"'))), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    private static int? ReadDword(string key, string name)
    {
        using var k = RegUtil.Open(key);
        return k?.GetValue(name) as int?;
    }

    private static RegistryKey CreateKey(string full)
    {
        var s = RegUtil.Split(full) ?? throw new InvalidOperationException(L.T("Chave inválida: ") + full);
        return RegUtil.Create(full) ?? throw new InvalidOperationException(L.T("Não foi possível abrir ") + full);
    }

    private static string Encode(object v) => v switch
    {
        byte[] b => Convert.ToHexString(b),
        string[] arr => JsonSerializer.Serialize(arr),
        _ => Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture) ?? "",
    };

    private static object Decode(string data, RegistryValueKind kind) => kind switch
    {
        RegistryValueKind.Binary => Convert.FromHexString(data),
        RegistryValueKind.DWord => int.Parse(data, System.Globalization.CultureInfo.InvariantCulture),
        RegistryValueKind.QWord => long.Parse(data, System.Globalization.CultureInfo.InvariantCulture),
        RegistryValueKind.MultiString => JsonSerializer.Deserialize<string[]>(data) ?? Array.Empty<string>(),
        _ => data,
    };
}
