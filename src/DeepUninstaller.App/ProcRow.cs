using System.IO;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using DeepUninstaller.Core.Processes;
using DeepUninstaller.Core.Util;

namespace DeepUninstaller.App;

public sealed record SignalLine(string Mark, string Text, Brush Brush);

/// <summary>Uma linha do gerenciador de processos: um programa (com todos os seus processos) e o veredito sobre ele.</summary>
public partial class ProcRow : ObservableObject
{
    private static Brush B(string hex) { var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex)); b.Freeze(); return b; }

    private static readonly Brush Keep = B("#60A5FA"), Close = B("#34D399"), Info = B("#94A3B8");

    // Pincéis congelados e reaproveitados: antes cada leitura de Accent/Soft criava um novo a cada atualização (4 s).
    private static readonly Brush AccCritical = B("#94A3B8"), AccSuspicious = B("#F43F5E"), AccUseful = B("#CBD5E1"),
        AccOptional = B("#86EFAC"), AccReclaim = B("#22C55E");
    private static readonly Brush SoftCritical = B("#26475569"), SoftSuspicious = B("#26F43F5E"), SoftKeep = B("#2660A5FA"),
        SoftUseful = B("#1F94A3B8"), SoftClose = B("#2622C55E");

    public ProcGroup G { get; private set; }

    /// <summary>Avisa a janela quando a marcação muda (para atualizar o contador de "marcados").</summary>
    public Action? Changed { get; set; }

    [ObservableProperty] private bool isChecked;
    partial void OnIsCheckedChanged(bool value) => Changed?.Invoke();

    /// <summary>Ícone do programa (veja <see cref="AppIcons"/>). Até ele carregar, a lista mostra o símbolo do veredito.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasIcon), nameof(ShowGlyph))] private ImageSource? icon;
    public bool HasIcon => Icon != null;
    public bool ShowGlyph => Icon == null;
    private string? _iconKey;

    public ProcRow(ProcGroup g) { G = g; Build(); LoadIcon(); }

    private void LoadIcon()
    {
        var key = AppIcons.KeyOf(G);
        if (key == _iconKey) return;
        _iconKey = key;
        var g = G;
        _ = Task.Run(() => AppIcons.ForGroup(g)).ContinueWith(t =>
        {
            if (t.IsCompletedSuccessfully)
                System.Windows.Application.Current?.Dispatcher.BeginInvoke(() => { if (_iconKey == key) Icon = t.Result; });
        });
    }

    public void Update(ProcGroup g)
    {
        G = g;
        Build();
        LoadIcon();
        if (!g.CanClose && IsChecked) IsChecked = false;   // ficou essencial depois de marcado: desmarca
        OnPropertyChanged(string.Empty);
    }

    /// <summary>Lido pelos leitores de tela.</summary>
    public override string ToString() => $"{Name}, {VerdictLabel}, {MemoryLabel}";

    // ---- Lista ----
    public string Key => G.Key;
    public string Name => G.Name;
    public long Memory => G.Memory;
    public double Cpu => G.Cpu;
    public string MemoryLabel => Format.Bytes(G.Memory);
    public string CpuLabel => G.Cpu >= 0.1 ? $"{G.Cpu:0.#}% CPU" : "0% CPU";
    public string CountLabel => G.IsMerged ? L.F($"{G.Members.Count} programas, {G.Count} processos") : G.Count > 1 ? L.F($"{G.Count} processos") : L.T("1 processo");
    public string VerdictLabel => G.VerdictLabel;
    public string VerdictHint => G.VerdictHint;
    public string Reason => G.Reason;
    public bool CanClose => G.CanClose;
    public bool IsSuggested => G.IsSuggested;

    public string Glyph => G.Verdict switch
    {
        ProcVerdict.Critical => "",     // cadeado
        ProcVerdict.Suspicious => "",   // alerta
        ProcVerdict.Keep => "",         // alfinete
        ProcVerdict.Useful => "",       // info
        _ => "",                        // botão de ligar/desligar
    };

    public Brush Accent => G.Verdict switch
    {
        ProcVerdict.Critical => AccCritical,
        ProcVerdict.Suspicious => AccSuspicious,
        ProcVerdict.Keep => Keep,
        ProcVerdict.Useful => AccUseful,
        ProcVerdict.Optional => AccOptional,
        _ => AccReclaim,
    };

    public Brush Soft => G.Verdict switch
    {
        ProcVerdict.Critical => SoftCritical,
        ProcVerdict.Suspicious => SoftSuspicious,
        ProcVerdict.Keep => SoftKeep,
        ProcVerdict.Useful => SoftUseful,
        _ => SoftClose,
    };

    // ---- Detalhe ----
    public string Category => G.Category;
    public string WhatItIs => G.WhatItIs;
    public string Consequence => G.Consequence;
    public string Path => G.ExePath ?? L.T("(caminho protegido pelo Windows)");
    public bool HasPath => G.ExePath != null && File.Exists(G.ExePath);
    public string Company => G.Company ?? "";
    public string Meta => $"{MemoryLabel}  •  {CpuLabel}  •  {CountLabel}";
    public string Pids => G.Count <= 6 ? "PID " + string.Join(", ", G.Pids) : "PID " + string.Join(", ", G.Pids.Take(6)) + L.F($" e mais {G.Count - 6}");

    public IReadOnlyList<string> WhyLines { get; private set; } = Array.Empty<string>();
    public IReadOnlyList<SignalLine> SignalLines { get; private set; } = Array.Empty<SignalLine>();
    public IReadOnlyList<string> DependLines { get; private set; } = Array.Empty<string>();
    public bool HasDepends => DependLines.Count > 0;

    private void Build()
    {
        WhyLines = G.WhyHere.ToList();
        DependLines = G.Dependents.Concat(G.DependsOn).ToList();
        SignalLines = G.Signals
            .OrderBy(s => s.Weight == 0 ? 1 : 0).ThenBy(s => s.Weight < 0 ? 0 : 1).ThenByDescending(s => Math.Abs(s.Weight))
            .Select(s => s.Weight < 0 ? new SignalLine(L.T("manter"), s.Text, Keep)
                       : s.Weight > 0 ? new SignalLine(L.T("fechar"), s.Text, Close)
                       : new SignalLine("info", s.Text, Info))
            .ToList();
    }
}
