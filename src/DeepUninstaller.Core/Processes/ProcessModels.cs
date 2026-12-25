using DeepUninstaller.Core.Util;

namespace DeepUninstaller.Core.Processes;

/// <summary>O que fazer com o processo, do ponto de vista de quem quer liberar RAM.</summary>
public enum ProcVerdict
{
    /// <summary>Se encerrar, o Windows cai ou perde a sessão. Bloqueado.</summary>
    Critical,
    /// <summary>Usa nome de processo do Windows mas roda de outro lugar.</summary>
    Suspicious,
    /// <summary>Em uso agora ou sustentando algo em uso.</summary>
    Keep,
    /// <summary>Não atrapalha e algo pode depender dele; sem motivo forte para fechar.</summary>
    Useful,
    /// <summary>Pode fechar sem perder nada importante.</summary>
    Optional,
    /// <summary>Dispensável E pesado: fechar devolve RAM de verdade.</summary>
    Reclaim,
}

/// <summary>Weight &lt; 0 = motivo para MANTER; weight &gt; 0 = motivo para FECHAR.</summary>
public sealed record ProcSignal(string Text, int Weight);

public sealed class ServiceInfo
{
    public string Name = "";
    public string DisplayName = "";
    public string StartMode = "";
    public string State = "";
    public string? Path;
    public int Pid;
    public List<string> DependsOn = new();
    public bool IsMicrosoft;

    public string StartModeLabel => StartMode switch
    {
        "Auto" => L.T("automático"),
        "Manual" => "manual",
        "Disabled" => L.T("desativado"),
        "Boot" or "System" => L.T("do sistema"),
        _ => StartMode.ToLowerInvariant(),
    };
}

/// <summary>Um processo do Windows, com tudo que foi possível descobrir sobre ele.</summary>
public sealed class ProcInfo
{
    public int Pid;
    public int ParentPid;
    public string Name = "";
    public string? ExePath;
    public string? CommandLine;
    public string? Company;
    public string? Description;
    public string? Product;
    public long WorkingSet;
    public long PrivateWs;
    public double CpuPercent;
    public double CpuSeconds;
    public DateTime? StartTime;
    public int SessionId;
    public bool HasWindow;
    public bool IsMinimized;
    public bool IsForeground;
    public string? WindowTitle;
    public List<ServiceInfo> Services = new();
    public string? StartupEntry;

    /// <summary>Working set privado (o que o Gerenciador de Tarefas mostra); cai para o working set total se não houver.</summary>
    public long Memory => PrivateWs > 0 ? PrivateWs : WorkingSet;
}

public readonly record struct MemoryStatus(long Total, long Available)
{
    public long Used => Total - Available;
    public int Percent => Total <= 0 ? 0 : (int)Math.Round(Used * 100.0 / Total);
}

public sealed class ProcessSnapshot
{
    public List<ProcInfo> Procs { get; init; } = new();
    public List<ServiceInfo> Services { get; init; } = new();
    public MemoryStatus Memory { get; init; }
    public DateTime At { get; init; } = DateTime.Now;
}

/// <summary>Todos os processos de um mesmo programa (ex.: as dezenas de processos do Chrome) tratados como uma coisa só.</summary>
public sealed class ProcGroup
{
    public string Key = "";
    public string Name = "";
    public string ExeName = "";
    public string? ExePath;
    public string? Company;
    public string? Description;
    public string Category = L.T("Programa");
    public List<ProcInfo> Procs = new();

    public long Memory;
    public double Cpu;
    public bool HasWindow, IsMinimized, IsForeground;
    public string? WindowTitle;
    public List<ServiceInfo> Services = new();
    public string? StartupEntry;
    public DateTime? Started;
    public bool IsSelf;
    /// <summary>Componente do Windows que o próprio Windows reabre sozinho (Widgets, Phone Link, Game Bar e os WebView2 deles): fechar não adianta.</summary>
    public bool SystemManaged;
    /// <summary>Preenchido só no modo resumido: os programas que foram reunidos nesta linha.</summary>
    public List<ProcGroup> Members = new();
    public bool IsMerged => Members.Count > 0;
    /// <summary>Os grupos "de verdade" (um por programa). Fechar ou bloquear uma linha resumida age em cada um deles.</summary>
    public IEnumerable<ProcGroup> Leaves => IsMerged ? Members.SelectMany(m => m.Leaves) : new[] { this };

    // Começa neutro: Decide() ignora grupos já marcados como Critical/Suspicious, então o padrão do enum (0 = Critical) não pode valer.
    public ProcVerdict Verdict = ProcVerdict.Useful;
    public int Score;
    public List<ProcSignal> Signals = new();

    /// <summary>"Por que isso está aqui": quem abriu, qual serviço, se inicia com o Windows.</summary>
    public List<string> WhyHere = new();
    /// <summary>Quem precisa deste processo.</summary>
    public List<string> Dependents = new();
    /// <summary>De quem este processo precisa.</summary>
    public List<string> DependsOn = new();
    public string WhatItIs = "";
    public string Consequence = "";

    /// <summary>Há um motivo concreto (programa conhecido, atualizador, serviço de terceiros, inicialização) para achar que é dispensável.</summary>
    internal bool HasEvidence;
    /// <summary>Sustenta algo em uso (ou abriu o DeepUninstaller): é "Manter" qualquer que seja a soma dos sinais.</summary>
    internal bool Pinned;
    internal ProcRole? Role;
    /// <summary>Componente da Microsoft que roda da pasta do Windows.</summary>
    internal bool WindowsComponent;
    internal ProcGroup? Parent;
    /// <summary>Quem abriu este programa (null = o Windows, ou já fechou).</summary>
    public ProcGroup? OpenedBy => Parent;
    internal readonly HashSet<ProcGroup> Children = new();
    internal readonly HashSet<ProcGroup> NeededBy = new();
    internal readonly HashSet<ProcGroup> Needs = new();

    public int Count => Procs.Count;
    public IEnumerable<int> Pids => Procs.Select(p => p.Pid);
    public bool CanClose => Verdict != ProcVerdict.Critical && !IsSelf;
    public bool IsSuggested => Verdict == ProcVerdict.Reclaim || (Verdict == ProcVerdict.Optional && Memory >= 40L * 1024 * 1024);

    public string VerdictLabel => Verdict switch
    {
        ProcVerdict.Critical => L.T("Essencial"),
        ProcVerdict.Suspicious => L.T("Suspeito"),
        ProcVerdict.Keep => L.T("Manter"),
        ProcVerdict.Useful => L.T("Neutro"),
        ProcVerdict.Optional => L.T("Dispensável"),
        _ => L.T("Desperdício de RAM"),
    };

    public string VerdictHint => Verdict switch
    {
        ProcVerdict.Critical => L.T("Não dá para encerrar: o Windows depende dele."),
        ProcVerdict.Suspicious => L.T("Nome de processo do Windows rodando de fora da pasta do sistema. Investigue."),
        ProcVerdict.Keep => L.T("Em uso agora, ou algo que você usa depende dele."),
        ProcVerdict.Useful => L.T("Não atrapalha e pode ser necessário. Só feche se souber o que é."),
        ProcVerdict.Optional => L.T("Pode fechar sem perder nada importante."),
        _ => L.T("Dispensável e pesado: fechar devolve RAM de verdade."),
    };

    /// <summary>O motivo mais forte, na direção do veredito (para mostrar na lista).</summary>
    public string Reason
    {
        get
        {
            var withWeight = Signals.Where(s => s.Weight != 0).ToList();
            if (withWeight.Count == 0) return Signals.FirstOrDefault()?.Text ?? "";
            bool wantClose = Verdict is ProcVerdict.Optional or ProcVerdict.Reclaim;
            var aligned = withWeight.Where(s => wantClose ? s.Weight > 0 : s.Weight < 0).OrderByDescending(s => Math.Abs(s.Weight)).FirstOrDefault();
            return (aligned ?? withWeight.OrderByDescending(s => Math.Abs(s.Weight)).First()).Text;
        }
    }

    public string MemoryLabel => Format.Bytes(Memory);
}
