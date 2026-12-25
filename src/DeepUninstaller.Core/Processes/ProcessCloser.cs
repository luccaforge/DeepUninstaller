using DeepUninstaller.Core.Util;
using System.Diagnostics;
using System.ServiceProcess;

namespace DeepUninstaller.Core.Processes;

public sealed class CloseResult
{
    public int ClosedProcesses;
    public long FreedBytes;
    public List<string> ClosedNames = new();
    /// <summary>Janelas que foram avisadas para fechar mas continuam abertas (provavelmente perguntando se quer salvar).</summary>
    public List<string> StillOpen = new();
    public List<string> Blocked = new();
    public List<string> Failed = new();
}

/// <summary>
/// Encerra grupos de processos com segurança:
///  - essenciais do Windows e o próprio DeepUninstaller nunca são tocados (nem como "filhos");
///  - programas com janela recebem um pedido educado de fechamento, para você poder salvar; não são derrubados à força;
///  - serviços são parados do jeito certo antes de matar o processo.
/// </summary>
public static class ProcessCloser
{
    public static CloseResult Close(IEnumerable<ProcGroup> targets, bool includeChildren)
    {
        var result = new CloseResult();
        var list = new List<ProcGroup>();
        foreach (var g in targets)
        {
            if (!g.CanClose) { result.Blocked.Add($"{g.Name} ({(g.IsSelf ? L.T("é o próprio DeepUninstaller") : L.T("essencial do Windows"))})"); continue; }
            if (!list.Contains(g)) list.Add(g);
            if (includeChildren)
                foreach (var child in Descendants(g))
                    // O que você está usando (ou o que é essencial) nunca cai junto.
                    if (child.CanClose && child.Verdict != ProcVerdict.Keep && !list.Contains(child)) list.Add(child);
        }

        foreach (var g in list) CloseGroup(g, result);
        return result;
    }

    private static IEnumerable<ProcGroup> Descendants(ProcGroup g)
    {
        var seen = new HashSet<ProcGroup> { g };
        var queue = new Queue<ProcGroup>(g.Children);
        while (queue.Count > 0)
        {
            var c = queue.Dequeue();
            if (!seen.Add(c)) continue;
            yield return c;
            foreach (var cc in c.Children) queue.Enqueue(cc);
        }
    }

    private static void CloseGroup(ProcGroup g, CloseResult result)
    {
        // 1) Serviços: parar do jeito certo (o Windows não reinicia um serviço que foi parado de propósito)
        foreach (var svc in g.Services.Where(s => s.State == "Running"))
        {
            try
            {
                using var sc = new ServiceController(svc.Name);
                if (sc.CanStop) { sc.Stop(); sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(6)); }
            }
            catch (Exception swallowed) { Log.Swallowed(swallowed); }
        }

        // 2) Processos
        int closed = 0;
        long freed = 0;
        bool pending = false;
        var live = new List<(Process proc, ProcInfo info)>();
        foreach (var info in g.Procs)
        {
            Process p;
            try { p = Process.GetProcessById(info.Pid); }
            catch (ArgumentException) { closed++; freed += info.Memory; continue; }   // já tinha saído (ex.: junto com o serviço)
            catch (Exception ex) { result.Failed.Add($"{g.Name} (pid {info.Pid}): {ex.Message}"); continue; }

            // PID reaproveitado: é outro processo, não encosta. Sem acesso à hora de início, não dá para ter certeza:
            // só segue se o nome bate (antes, "sem acesso" contava como "já fechado" e a RAM aparecia como liberada).
            DateTime? started = null;
            try { started = p.StartTime; } catch (Exception swallowed) { Log.Swallowed(swallowed); }
            bool reused = info.StartTime != null && started != null
                ? Math.Abs((started.Value - info.StartTime.Value).TotalSeconds) > 2
                : !SameName(p, info);
            if (reused) { p.Dispose(); continue; }
            live.Add((p, info));
        }

        bool windowed = g.HasWindow;
        if (windowed)
        {
            foreach (var (p, info) in live.Where(x => x.info.HasWindow)) { try { p.CloseMainWindow(); } catch (Exception swallowed) { Log.Swallowed(swallowed); } }
            var deadline = DateTime.UtcNow.AddSeconds(4);
            while (DateTime.UtcNow < deadline && live.Any(x => x.info.HasWindow && !Exited(x.proc))) Thread.Sleep(150);
        }

        // Se alguma janela continua aberta, o programa está esperando você decidir (salvar?). Não derruba os ajudantes por baixo dele.
        pending = windowed && live.Any(x => x.info.HasWindow && !Exited(x.proc));

        foreach (var (p, info) in live)
        {
            try
            {
                if (Exited(p)) { closed++; freed += info.Memory; continue; }
                if (pending) continue;
                p.Kill();
                if (p.WaitForExit(3000)) { closed++; freed += info.Memory; }
                else result.Failed.Add(L.F($"{g.Name} (pid {info.Pid}) não respondeu"));
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                if (Exited(p)) { closed++; freed += info.Memory; }
                else result.Failed.Add($"{g.Name} (pid {info.Pid}): {ex.Message}");
            }
            catch (Exception ex) { result.Failed.Add($"{g.Name} (pid {info.Pid}): {ex.Message}"); }
        }
        foreach (var (p, _) in live) p.Dispose();

        result.ClosedProcesses += closed;
        result.FreedBytes += freed;
        if (closed > 0) result.ClosedNames.Add(g.Name);
        if (pending) result.StillOpen.Add(g.Name);
    }

    private static bool Exited(Process p)
    {
        try { return p.HasExited; }
        catch
        {
            // Sem acesso ao handle: confere se o PID ainda existe em vez de supor que saiu.
            try { using var again = Process.GetProcessById(p.Id); return false; } catch { return true; }
        }
    }

    private static bool SameName(Process p, ProcInfo info)
    {
        try { return string.Equals(p.ProcessName + ".exe", info.Name, StringComparison.OrdinalIgnoreCase) || string.Equals(p.ProcessName, info.Name, StringComparison.OrdinalIgnoreCase); }
        catch { return false; }
    }
}
