using DeepUninstaller.Core.Inventory;
using DeepUninstaller.Core.Matching;
using DeepUninstaller.Core.Models;
using DeepUninstaller.Core.Monitor;
using DeepUninstaller.Core.Scanners;
using DeepUninstaller.Core.Util;

namespace DeepUninstaller.Core.Actions;

/// <summary>Opções da remoção sem janela (linha de comando / scripts).</summary>
public sealed record HeadlessOptions(
    string Name,
    // false = só mostra o que faria (padrão, igual ao modo simulação da janela)
    bool Apply = false,
    // executa o desinstalador oficial antes de procurar as sobras
    bool RunNative = true,
    // pede ao desinstalador oficial para rodar sem perguntas (quando ele suporta)
    bool SilentNative = true,
    // também remove itens de "Atenção" (nunca os Perigosos nem os Bloqueados)
    bool IncludeCaution = false);

/// <summary>
/// Remoção completa sem interface: DeepUninstaller.exe --remove "Nome" [--apply] [--no-native] [--interactive-native] [--include-caution]
/// Só remove o que a janela marcaria sozinha (Seguro e pré-selecionado). Saves, itens perigosos e bloqueados nunca saem por aqui.
/// </summary>
public static class HeadlessRemoval
{
    public const int ExitOk = 0, ExitError = 1, ExitNotFound = 2, ExitAmbiguous = 3, ExitPartial = 4;

    public static async Task<int> RunAsync(HeadlessOptions o, TextWriter output, CancellationToken ct = default)
    {
        try
        {
            Log.Info($"Remoção por linha de comando: “{o.Name}” (aplicar={o.Apply}, desinstalador={o.RunNative}, silencioso={o.SilentNative})");
            var apps = InventoryService.LoadAll();
            var exact = apps.Where(a => a.Name.Equals(o.Name, StringComparison.OrdinalIgnoreCase)).ToList();
            var matches = exact.Count > 0 ? exact : apps.Where(a => a.Name.Contains(o.Name, StringComparison.OrdinalIgnoreCase)).ToList();
            if (matches.Count == 0) { output.WriteLine(L.F($"Programa não encontrado: {o.Name}")); return ExitNotFound; }
            if (matches.Count > 1)
            {
                output.WriteLine(L.F($"Mais de um programa corresponde a “{o.Name}”. Use o nome exato:"));
                foreach (var m in matches.Take(20)) output.WriteLine($"  - {m.Name}  ({m.SourceLabel})");
                return ExitAmbiguous;
            }
            var app = matches[0];
            output.WriteLine(L.F($"Programa: {app.Name} ({app.SourceLabel})"));
            if (!o.Apply) output.WriteLine(L.T("MODO SIMULAÇÃO: nada será alterado. Use --apply para remover de verdade."));

            var trace = InstallMonitor.FindFor(app, InstallMonitor.ListTraces());
            var ev = EvidenceBuilder.Build(app, apps, trace);

            if (o.RunNative && o.Apply && NativeUninstaller.HasNativeUninstaller(app))
            {
                if (NativeUninstaller.SuspiciousUninstallerWarning(app) is { } w) output.WriteLine(L.T("AVISO: ") + w);
                if (app.IsPackaged)
                {
                    output.WriteLine(L.T("Pedindo ao Windows para remover o app…"));
                    if (await NativeUninstaller.UninstallAndWaitAsync(app, o.SilentNative, TimeSpan.FromMinutes(5), ct) is { } err) output.WriteLine(L.T("AVISO: ") + err);
                }
                else if (app.Source == AppSource.Steam && app.StoreId != null)
                {
                    output.WriteLine(L.T("Pedindo à Steam para desinstalar (confirme na janela da Steam)…"));
                    NativeUninstaller.StartSteamUninstall(app.StoreId);
                    for (int i = 0; i < 300 && NativeUninstaller.StillInstalled(app); i++) await Task.Delay(1000, ct);
                }
                else if (NativeUninstaller.Build(app, o.SilentNative) is { } psi)
                {
                    output.WriteLine(L.F($"Executando o desinstalador oficial: {psi.FileName} {psi.Arguments}"));
                    var code = await NativeUninstaller.RunAsync(app, psi, ct);
                    output.WriteLine(L.F($"O desinstalador terminou (código {code?.ToString() ?? "?"})."));
                    // Inno/NSIS se copiam para o Temp e o original sai logo: espera até 5 min o registro sumir.
                    for (int i = 0; i < 300 && NativeUninstaller.StillInstalled(app); i++) await Task.Delay(1000, ct);
                }
                if (NativeUninstaller.StillInstalled(app)) output.WriteLine(L.T("AVISO: o programa ainda aparece como instalado; seguindo só com as sobras."));
            }

            output.WriteLine(L.T("Procurando sobras…"));
            var findings = await ScanEngine.RunAsync(ev, null, ct);
            var selected = findings.Where(f => !f.IsBlocked && f.Category != FindingCategory.Saves &&
                                               (f.SuggestedSelected || o.IncludeCaution && f.Risk == RiskLevel.Caution && !f.FromWeb)).ToList();
            output.WriteLine(L.F($"{findings.Count} item(ns) encontrados; {selected.Count} serão removidos."));
            foreach (var f in selected) output.WriteLine($"  [{Labels.Of(f.Risk)}] {Labels.Of(f.Kind)}: {f.DisplayPath}");
            var skipped = findings.Count - selected.Count;
            if (skipped > 0) output.WriteLine(L.F($"  ({skipped} item(ns) ficaram de fora: saves, perigosos, bloqueados ou que precisam de revisão — use a janela para conferir.)"));

            var session = QuarantineManager.Execute(app.Name, selected, dryRun: !o.Apply);
            if (!o.Apply) return ExitOk;
            output.WriteLine(L.F($"Quarentena: {session.DoneCount} item(ns), {session.SizeLabel}") + (session.FailedCount > 0 ? L.F($", {session.FailedCount} falha(s)") : "") + L.F($". Sessão: {session.Id}"));
            foreach (var i in session.Items.Where(i => i.Status == ItemStatus.Failed)) output.WriteLine(L.F($"  FALHOU: {i.DisplayPath} — {i.Error}"));
            return session.FailedCount > 0 ? ExitPartial : ExitOk;
        }
        catch (OperationCanceledException) { output.WriteLine(L.T("Cancelado.")); return ExitError; }
        catch (Exception ex)
        {
            Log.Error("Remoção por linha de comando falhou", ex);
            output.WriteLine(L.T("ERRO: ") + ex.Message);
            return ExitError;
        }
    }

    /// <summary>Lê os argumentos (--remove "Nome" ...). Devolve null se não é uma remoção por linha de comando.</summary>
    public static HeadlessOptions? Parse(IReadOnlyList<string> args)
    {
        var i = -1;
        for (int k = 0; k < args.Count; k++)
            if (args[k].Equals("--remove", StringComparison.OrdinalIgnoreCase) || args[k].Equals("/remove", StringComparison.OrdinalIgnoreCase)) { i = k; break; }
        if (i < 0 || i + 1 >= args.Count) return null;
        bool Has(string f) => args.Any(a => a.Equals(f, StringComparison.OrdinalIgnoreCase));
        return new HeadlessOptions(args[i + 1],
            Apply: Has("--apply"),
            RunNative: !Has("--no-native"),
            SilentNative: !Has("--interactive-native"),
            IncludeCaution: Has("--include-caution"));
    }

    public static string Usage =>
        L.T("Uso: DeepUninstaller.exe --remove \"Nome do programa\" [--apply] [--no-native] [--interactive-native] [--include-caution]\n") +
        L.T("  --apply               remove de verdade (sem isto é só uma simulação)\n") +
        L.T("  --no-native           não executa o desinstalador oficial, só limpa as sobras\n") +
        L.T("  --interactive-native  deixa o desinstalador oficial mostrar as janelas dele\n") +
        L.T("  --include-caution     remove também itens de \"Atenção\" (saves e itens perigosos nunca saem por aqui)\n") +
        L.T("Códigos de saída: 0 ok, 1 erro, 2 não encontrado, 3 nome ambíguo, 4 removido com falhas.");
}
