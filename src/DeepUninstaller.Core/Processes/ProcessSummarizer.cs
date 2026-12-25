using System.Text.RegularExpressions;
using DeepUninstaller.Core.Util;

namespace DeepUninstaller.Core.Processes;

/// <summary>
/// "Modo resumido": reúne várias linhas soltas que pertencem à mesma coisa numa só (ex.: o WebView2 e o programa que o usa,
/// um programa e os ajudantes que ele abriu, os vários serviços do Windows, os processos de uma mesma empresa).
/// Só reúne linhas com o MESMO veredito, então a linha resumida nunca esconde um processo essencial dentro de um dispensável.
/// </summary>
public static class ProcessSummarizer
{
    private static readonly Regex WebViewHost = new(@"--webview-exe-name=([^\s""]+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly HashSet<string> Interpreters = new(StringComparer.OrdinalIgnoreCase)
        { "node", "python", "pythonw", "java", "javaw", "dotnet", "powershell", "pwsh", "cmd", "wscript", "cscript" };

    public static List<ProcGroup> Summarize(IReadOnlyList<ProcGroup> groups)
    {
        var buckets = new Dictionary<(string owner, ProcVerdict v), List<ProcGroup>>();
        var result = new List<ProcGroup>();
        foreach (var g in groups)
        {
            var owner = g.IsSelf ? null : OwnerOf(g, 0);
            if (owner == null) { result.Add(g); continue; }
            if (!buckets.TryGetValue((owner, g.Verdict), out var list)) buckets[(owner, g.Verdict)] = list = new();
            list.Add(g);
        }
        foreach (var ((owner, _), members) in buckets)
            result.Add(members.Count == 1 ? members[0] : Merge(owner, members));
        return result.OrderByDescending(g => g.Memory).ToList();
    }

    /// <summary>Chave do "dono" do grupo: grupos com a mesma chave (e mesmo veredito) viram uma linha só. null = fica sozinho.</summary>
    private static string? OwnerOf(ProcGroup g, int depth)
    {
        var n = Norm(g.ExeName);

        if (n == "svchost") return "win:Serviços do Windows";
        if (g.Role == ProcRole.Core) return "win:Núcleo do Windows";

        // WebView2 junto do programa que o usa
        if (n == "msedgewebview2")
            foreach (var p in g.Procs)
                if (p.CommandLine != null && WebViewHost.Match(p.CommandLine) is { Success: true } m)
                    return "app:" + Norm(m.Groups[1].Value);

        // Ajudante sem janela junto de quem o abriu (mas nunca dentro do Explorer, de serviços ou do núcleo do Windows)
        var parent = g.Parent;
        if (depth < 6 && parent != null && !g.HasWindow && !parent.IsSelf
            && parent.Role is not (ProcRole.Core or ProcRole.Host or ProcRole.Shell)
            && parent.Verdict is not (ProcVerdict.Critical or ProcVerdict.Suspicious))
            return OwnerOf(parent, depth + 1) ?? "app:" + Norm(parent.ExeName);

        if (g.WindowsComponent) return "win:" + (g.Role is ProcRole.Shell ? L.T("Interface do Windows") : g.Services.Count > 0 ? L.T("Serviços do Windows") : L.T("Componentes do Windows"));

        if (!Interpreters.Contains(n) && !string.IsNullOrWhiteSpace(g.Company)
            && !g.Company!.Contains("Microsoft", StringComparison.OrdinalIgnoreCase))
            return "co:" + g.Company.Trim().ToLowerInvariant();

        return "app:" + n;
    }

    private static ProcGroup Merge(string owner, List<ProcGroup> members)
    {
        members = members.OrderByDescending(m => m.Memory).ToList();
        var main = members[0];
        // O "dono" (quem abriu os outros, ou o programa que usa o WebView2) dá o nome e o ícone, se estiver na lista.
        var roots = members.Where(m => m.Parent == null || !members.Contains(m.Parent)).ToList();
        var root = roots.Count == 1 ? roots[0] : main;
        if (owner.StartsWith("app:")) root = members.FirstOrDefault(m => Norm(m.ExeName) == owner[4..]) ?? root;

        string name = owner.StartsWith("win:") ? owner[4..]
                    : owner.StartsWith("co:") ? (main.Company ?? root.Name)
                    : root.Name;

        var g = new ProcGroup
        {
            Key = $"merged|{owner}|{main.Verdict}",
            Name = name,
            ExeName = root.ExeName,
            ExePath = owner.StartsWith("win:") ? null : root.ExePath ?? main.ExePath,
            Company = main.Company,
            Description = main.Description,
            Category = owner.StartsWith("win:") ? owner[4..] : main.Category,
            Procs = members.SelectMany(m => m.Procs).ToList(),
            Memory = members.Sum(m => m.Memory),
            Cpu = members.Sum(m => m.Cpu),
            HasWindow = members.Any(m => m.HasWindow),
            IsForeground = members.Any(m => m.IsForeground),
            IsMinimized = members.Where(m => m.HasWindow).Any() && members.Where(m => m.HasWindow).All(m => m.IsMinimized),
            WindowTitle = members.Select(m => m.WindowTitle).FirstOrDefault(t => t != null),
            Services = members.SelectMany(m => m.Services).DistinctBy(s => s.Name).ToList(),
            StartupEntry = members.Select(m => m.StartupEntry).FirstOrDefault(s => s != null),
            Started = members.Where(m => m.Started != null).Select(m => m.Started).Min(),
            Verdict = main.Verdict,
            Score = main.Score,
            SystemManaged = members.All(m => m.SystemManaged),
            Members = members,
            HasEvidence = members.Any(m => m.HasEvidence),
            Pinned = members.Any(m => m.Pinned),
            Role = main.Role,
            WindowsComponent = members.All(m => m.WindowsComponent),
        };

        g.Signals.AddRange(main.Signals);
        var names = members.Select(m => m.Name).Distinct().ToList();
        g.WhatItIs = (owner.StartsWith("win:")
                ? L.F($"Reúne {members.Count} itens do Windows ({string.Join(", ", names.Take(5))}{(names.Count > 5 ? L.F($" e mais {names.Count - 5}") : "")}).")
                : L.F($"Reúne {members.Count} programas relacionados: {string.Join(", ", names.Take(5))}{(names.Count > 5 ? L.F($" e mais {names.Count - 5}") : "")}."))
            + " " + main.WhatItIs;
        g.WhyHere.Add(L.F($"Modo resumido: {members.Count} programas ({g.Procs.Count} processos) agrupados numa linha. Desligue o modo para ver cada um."));
        foreach (var m in members.Take(8)) g.WhyHere.Add($"{m.Name} — {Format.Bytes(m.Memory)}");
        if (members.Count > 8) g.WhyHere.Add(L.F($"…e mais {members.Count - 8}."));
        g.Dependents.AddRange(members.SelectMany(m => m.Dependents).Distinct().Take(4));
        g.DependsOn.AddRange(members.SelectMany(m => m.DependsOn).Distinct().Take(4));
        var cons = members.Select(m => m.Consequence).Where(c => c.Length > 0).Distinct().Take(3).ToList();
        g.Consequence = (g.Verdict == ProcVerdict.Critical ? "" : L.F($"Encerra os {members.Count} programas do grupo. ")) + string.Join(" ", cons);
        return g;
    }

    private static string Norm(string exe) => (exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? exe[..^4] : exe).ToLowerInvariant();
}
