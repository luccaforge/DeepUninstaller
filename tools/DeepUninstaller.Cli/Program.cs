// Ferramenta de diagnóstico: só LÊ o sistema. Não remove nada (exceto o "selftest", que usa um programa FALSO).
//   list [filtro]   -> lista programas
//   scan <filtro>   -> mostra o que seria encontrado para o primeiro programa que bate com o filtro
//   portable        -> lista programas soltos (pastas/exes sem instalação)
//   orphans         -> procura sobras de programas já desinstalados
//   online <filtro> -> consulta a internet (lista de saves, Wikidata, ícone) para o programa
//   selftest        -> teste de ponta a ponta com programas falsos
//   remove "Nome" [--apply] [...] -> mesma remoção sem janela do DeepUninstaller.exe --remove (simulação sem --apply)
using System.Text;
using DeepUninstaller.Core.Actions;
using DeepUninstaller.Core.Inventory;
using DeepUninstaller.Core.Matching;
using DeepUninstaller.Core.Models;
using DeepUninstaller.Core.Monitor;
using DeepUninstaller.Core.Online;
using DeepUninstaller.Core.Orphans;
using DeepUninstaller.Core.Scanners;
using DeepUninstaller.Core.Util;

Console.OutputEncoding = Encoding.UTF8;
var cmd = args.FirstOrDefault() ?? "list";
if (cmd == "selftest") return await SelfTest.Run();
if (cmd == "remove")
{
    var opts = HeadlessRemoval.Parse(new[] { "--remove" }.Concat(args.Skip(1)).ToArray());
    if (opts is null) { Console.WriteLine(HeadlessRemoval.Usage); return 1; }
    return await HeadlessRemoval.RunAsync(opts, Console.Out);
}
var filter = string.Join(' ', args.Skip(1));

if (cmd == "procs")
{
    var swProcs = System.Diagnostics.Stopwatch.StartNew();
    var snap = new DeepUninstaller.Core.Processes.ProcessCollector().Collect();
    var groups = DeepUninstaller.Core.Processes.ProcessAdvisor.Analyze(snap, Environment.ProcessId);
    Console.WriteLine($"RAM: {Format.Bytes(snap.Memory.Used)} de {Format.Bytes(snap.Memory.Total)} ({snap.Memory.Percent}%)  |  {snap.Procs.Count} processos em {groups.Count} grupos  |  coleta+análise {swProcs.Elapsed.TotalSeconds:0.0}s");
    foreach (var v in Enum.GetValues<DeepUninstaller.Core.Processes.ProcVerdict>())
    {
        var of = groups.Where(g => g.Verdict == v && (filter.Length == 0 || g.Name.Contains(filter, StringComparison.OrdinalIgnoreCase) || g.ExeName.Contains(filter, StringComparison.OrdinalIgnoreCase))).ToList();
        if (of.Count == 0) continue;
        Console.WriteLine($"\n=== {v}  ({of.Count} grupos, {Format.Bytes(of.Sum(g => g.Memory))})");
        foreach (var g in of.Take(filter.Length > 0 ? 50 : 15))
        {
            Console.WriteLine($"  {g.Name,-42} {g.Count,3}x {Format.Bytes(g.Memory),9} cpu {g.Cpu,4:0}%  s={g.Score,4}  {g.Reason}");
            if (filter.Length > 0)
            {
                foreach (var s in g.Signals) Console.WriteLine($"        {(s.Weight < 0 ? "manter " : s.Weight > 0 ? "fechar " : "info   ")}{s.Weight,4}  {s.Text}");
                foreach (var l in g.WhyHere) Console.WriteLine($"        aqui   {l}");
                foreach (var l in g.Dependents.Concat(g.DependsOn)) Console.WriteLine($"        dep    {l}");
                Console.WriteLine($"        se fechar: {g.Consequence}");
            }
        }
    }
    var sug = groups.Where(g => g.IsSuggested).ToList();
    Console.WriteLine($"\nSugestões de limpeza: {sug.Count} programas, ~{Format.Bytes(sug.Sum(g => g.Memory))} de RAM");
    return 0;
}

var apps = InventoryService.LoadAll();

if (cmd == "list")
{
    foreach (var a in apps.Where(a => filter.Length == 0 || a.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)))
        Console.WriteLine($"{a.SourceLabel,-16} {a.Name}  [{a.StoreId}] {a.InstallLocation} {a.SizeLabel}");
    Console.WriteLine($"Total: {apps.Count}");
    return 0;
}

if (cmd == "portable")
{
    var sw0 = System.Diagnostics.Stopwatch.StartNew();
    var portable = PortableInventory.Load(apps, AppSettings.Load().ExtraFolders);
    foreach (var a in portable.Where(a => filter.Length == 0 || a.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)))
        Console.WriteLine($"{a.Name,-40} {a.Publisher,-24} {(a.InstallLocation ?? a.MainExePath)}  {a.SizeLabel}");
    Console.WriteLine($"Total: {portable.Count} em {sw0.Elapsed.TotalSeconds:0.0}s");
    return 0;
}

if (cmd == "folders")
{
    var sw0 = System.Diagnostics.Stopwatch.StartNew();
    var portable = PortableInventory.Load(apps, AppSettings.Load().ExtraFolders);
    var roots = FolderAudit.DefaultRoots().Where(r => filter.Length == 0 || r.Label.Contains(filter, StringComparison.OrdinalIgnoreCase)).ToList();
    var entries = await FolderAudit.ScanAsync(roots, apps, portable, new Progress<string>(s => Console.Error.WriteLine("  .. " + s)));
    foreach (var g in entries.GroupBy(e => e.Usage?.Certainty.ToString() ?? e.Assoc.ToString()).OrderBy(g => g.Key))
    {
        Console.WriteLine($"\n=== {g.Key}  ({g.Count()} pastas, {Format.Bytes(g.Sum(x => x.SizeBytes))})");
        foreach (var e in g.Take(g.Key == "System" ? 3 : 40))
            Console.WriteLine($"  {e.RootLabel,-16} {(e.IsFile ? "[arq] " : "")}{e.Name,-28} {Format.Bytes(e.SizeBytes),9} [{e.Assoc}{(e.Program != null ? ": " + e.Program : "")}] s={e.Usage?.Score} {e.Usage?.Summary(3)}");
    }
    Console.WriteLine($"\nTotal: {entries.Count} pastas em {sw0.Elapsed.TotalSeconds:0.0}s");
    return 0;
}

// Classificação de TODAS as pastas/arquivos (uma linha cada, separada por tab) — para comparar antes/depois de mudanças no identificador.
if (cmd == "classify")
{
    var portable = PortableInventory.Load(apps, AppSettings.Load().ExtraFolders);
    var roots = FolderAudit.DefaultRoots().Where(r => filter.Length == 0 || r.Label.Contains(filter, StringComparison.OrdinalIgnoreCase)).ToList();
    var entries = await FolderAudit.ScanAsync(roots, apps, portable, new Progress<string>(_ => { }));
    foreach (var e in entries.OrderBy(e => e.RootLabel).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase))
        Console.WriteLine($"{e.RootLabel}\t{(e.IsFile ? "[arq] " : "")}{e.Name}\t{e.Assoc}\t{e.Program}\t{e.Reason}");
    return 0;
}

if (cmd == "orphans")
{
    var sw0 = System.Diagnostics.Stopwatch.StartNew();
    var portable = PortableInventory.Load(apps, AppSettings.Load().ExtraFolders);
    if (filter == "fantasmas")
    {
        foreach (var g in OrphanFinder.FindGhosts(apps, portable))
            Console.WriteLine($"{g.Name,-40} {string.Join(" | ", g.GhostProofs.Take(2))}");
        return 0;
    }
    var results = await OrphanFinder.FindAsync(apps, portable, new Progress<string>(s => Console.Error.WriteLine("  .. " + s)));
    foreach (var r in results)
    {
        Console.WriteLine($"\n== {r.Name}  ({r.ItemCount} itens, {r.SizeLabel})");
        Console.WriteLine("   prova: " + r.ProofText);
        foreach (var f in r.Findings.Take(12)) Console.WriteLine("   " + (f.SuggestedSelected ? "[x] " : "[ ] ") + f);
    }
    Console.WriteLine($"\nTotal: {results.Count} programa(s) com sobras, em {sw0.Elapsed.TotalSeconds:0.0}s");
    return 0;
}

var app = apps.FirstOrDefault(a => a.Name.Equals(filter, StringComparison.OrdinalIgnoreCase))
          ?? apps.FirstOrDefault(a => a.Name.Contains(filter, StringComparison.OrdinalIgnoreCase));
if (app is null) { Console.WriteLine("Programa não encontrado."); return 1; }

var trace = InstallMonitor.FindFor(app, InstallMonitor.ListTraces());
var ev = EvidenceBuilder.Build(app, apps, trace);
Console.WriteLine($"== {app.Name} ({app.SourceLabel}) ==");

if (cmd == "online")
{
    var enricher = new OnlineEnricher();
    var lines = await enricher.EnrichAsync(app, ev, new Progress<string>(s => Console.Error.WriteLine("  .. " + s)), CancellationToken.None);
    foreach (var l in lines) Console.WriteLine(l);
    Console.WriteLine("Site: " + (app.WebsiteUrl ?? "-"));
    Console.WriteLine("Ícone: " + (await enricher.GetIconAsync(app, CancellationToken.None) ?? "-"));
    foreach (var p in ev.OnlinePaths)
        Console.WriteLine($"  {Labels.Of(p.Kind),-18} {(p.Category == FindingCategory.Saves ? "SAVE  " : "config")} {p.Path}  {(File.Exists(p.Path) || Directory.Exists(p.Path) || p.Kind == FindingKind.RegistryKey && RegUtil.Exists(p.Path) ? "(existe)" : "")}");
    return 0;
}

Console.WriteLine("Pastas: " + string.Join(" | ", ev.InstallDirs));
Console.WriteLine("Tokens: " + string.Join(", ", ev.NameTokens) + " / pasta: " + string.Join(", ", ev.FolderTokens));
Console.WriteLine("Fabricante: " + string.Join(", ", ev.PublisherTokens) + (ev.PublisherHasOtherApps ? " (tem outros apps)" : ""));
Console.WriteLine("Exes: " + string.Join(", ", ev.ExeTokens.Take(20)));
foreach (var w in ev.Warnings) Console.WriteLine("AVISO: " + w);

var sw = System.Diagnostics.Stopwatch.StartNew();
var findings = await ScanEngine.RunAsync(ev, new Progress<string>(s => Console.Error.WriteLine("  .. " + s)));
Console.WriteLine($"\n{findings.Count} itens em {sw.Elapsed.TotalSeconds:0.0}s\n");
foreach (var g in findings.GroupBy(f => f.Category))
{
    Console.WriteLine($"--- {Labels.Of(g.Key)} ---");
    foreach (var f in g) Console.WriteLine((f.SuggestedSelected ? "[x] " : "[ ] ") + (f.IsBlocked ? "(BLOQ) " : "") + f + (f.SizeBytes > 0 ? $" ({Format.Bytes(f.SizeBytes.Value)})" : ""));
}
return 0;
