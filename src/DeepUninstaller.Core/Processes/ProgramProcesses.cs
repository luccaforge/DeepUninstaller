using System.Diagnostics;
using DeepUninstaller.Core.Matching;
using DeepUninstaller.Core.Models;
using DeepUninstaller.Core.Util;

namespace DeepUninstaller.Core.Processes;

/// <param name="Title">Título da janela, quando tem uma (algo pode não estar salvo).</param>
public sealed record OpenProgram(int Pid, string Name, string ExePath, string? Title, DateTime? Started);

/// <summary>Processos do próprio programa que ainda estão abertos: travam arquivos e recriam sobras durante a remoção.</summary>
public static class ProgramProcesses
{
    public static List<OpenProgram> FindOpen(InstalledApp app)
    {
        var dirs = EvidenceBuilder.ResolveInstallDirs(app);
        // App da Loja: a pasta dele é protegida (WindowsApps), mas aqui é só para saber se está aberto.
        if (app.IsPackaged && PathUtil.Normalize(app.InstallLocation) is { } pkg && pkg.Length > 3) dirs.Add(pkg);
        return FindOpen(dirs, app.MainExePath);
    }

    public static List<OpenProgram> FindOpen(IReadOnlyCollection<string> dirs, string? mainExe)
    {
        var list = new List<OpenProgram>();
        if (dirs.Count == 0 && mainExe is null) return list;
        foreach (var p in Process.GetProcesses())
            using (p)
            {
                try
                {
                    if (p.Id == Environment.ProcessId || p.Id <= 4) continue;
                    var exe = p.MainModule?.FileName;
                    if (exe is null) continue;
                    if (!dirs.Any(d => PathUtil.IsStrictlyUnder(exe, d)) && !exe.Equals(mainExe, StringComparison.OrdinalIgnoreCase)) continue;
                    DateTime? started = null;
                    try { started = p.StartTime; } catch (Exception ex) { Log.Swallowed(ex); }
                    list.Add(new OpenProgram(p.Id, p.ProcessName, exe, string.IsNullOrWhiteSpace(p.MainWindowTitle) ? null : p.MainWindowTitle, started));
                }
                catch { /* processo protegido ou que acabou de fechar */ }
            }
        return list;
    }

    /// <summary>
    /// Pede para as janelas fecharem (o programa pode perguntar se quer salvar), espera um pouco e só então encerra o que
    /// sobrou, se <paramref name="force"/>. Devolve o que continua aberto.
    /// </summary>
    public static async Task<List<OpenProgram>> CloseAsync(IReadOnlyList<OpenProgram> targets, bool force, CancellationToken ct = default)
    {
        foreach (var t in targets) With(t, p => p.CloseMainWindow());
        for (int i = 0; i < 16 && targets.Any(t => IsAlive(t) && t.Title != null); i++) await Task.Delay(500, ct);
        if (force)
        {
            foreach (var t in targets) With(t, p => p.Kill(entireProcessTree: false));
            for (int i = 0; i < 10 && targets.Any(IsAlive); i++) await Task.Delay(300, ct);
        }
        return targets.Where(IsAlive).ToList();
    }

    private static bool IsAlive(OpenProgram t) { bool alive = false; With(t, _ => alive = true); return alive; }

    /// <summary>Só age se o PID ainda for do MESMO processo (o Windows reaproveita números).</summary>
    private static void With(OpenProgram t, Action<Process> act)
    {
        try
        {
            using var p = Process.GetProcessById(t.Pid);
            if (p.HasExited || !string.Equals(p.MainModule?.FileName, t.ExePath, StringComparison.OrdinalIgnoreCase)) return;
            if (t.Started != null && p.StartTime != t.Started) return;
            act(p);
        }
        catch (ArgumentException) { /* já fechou */ }
        catch (Exception ex) { Log.Swallowed(ex); }
    }
}
