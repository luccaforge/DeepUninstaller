using System.Text.RegularExpressions;
using DeepUninstaller.Core.Util;

namespace DeepUninstaller.Core.Monitor;

/// <summary>Reconhece, pelo nome/caminho/linha de comando, se um processo é um instalador.</summary>
public static class InstallerDetector
{
    private static readonly Regex MsiInstall = new(@"(^|\s)[/-](i|package)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex MsiUninstall = new(@"(^|\s)[/-](x|uninstall)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex SetupName = new(@"(setup|install|instal|wizard)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Instaladores do próprio Windows / atualizadores / nossos: nunca contam.
    private static readonly string[] IgnoredNames =
    {
        "setuphost", "setupprep", "setupact", "setupcleanuptask", "setupplatform", "windowsupdatebox", "wsetup",
        "microsoftedgeupdate", "googleupdate", "deepuninstaller", "installagent", "tiworker", "trustedinstaller",
        "appinstaller", "winget", "backgroundtaskhost",
    };

    public static bool IsInstaller(string? name, string? exePath, string? commandLine)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        var n = name.Trim().ToLowerInvariant();
        var stem = n.EndsWith(".exe") ? n[..^4] : n;
        var cmd = commandLine ?? "";
        var path = exePath ?? "";

        // Desinstaladores nunca são instaladores.
        if (stem.StartsWith("unins") || stem.Contains("uninstall") || stem.Contains("desinstal")) return false;
        if (IgnoredNames.Any(i => stem.Contains(i))) return false;

        var win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (path.Length > 0 && !string.IsNullOrEmpty(win) && path.StartsWith(win, StringComparison.OrdinalIgnoreCase)
            && !stem.Equals("msiexec")) return false;

        // msiexec: só a instância "cliente" com /i ou /package (o serviço roda com /V e não conta).
        if (stem == "msiexec")
            return MsiInstall.IsMatch(cmd) && !MsiUninstall.IsMatch(cmd);

        if (cmd.Contains("/uninstall", StringComparison.OrdinalIgnoreCase) || cmd.Contains("--uninstall", StringComparison.OrdinalIgnoreCase)) return false;

        // Autoextraíveis do Inno Setup / NSIS rodando da pasta Temp.
        var inTemp = path.Contains(@"\Temp\", StringComparison.OrdinalIgnoreCase);
        if (inTemp && (n.EndsWith(".tmp") || Regex.IsMatch(path, @"\\Temp\\(is-[^\\]+\.tmp|ns[a-z]\w*\.tmp|\{[0-9a-f\-]{36}\})\\", RegexOptions.IgnoreCase)))
            return true;

        return SetupName.IsMatch(stem);
    }

    /// <summary>Nome legível para o instalador (usado só como rótulo provisório).</summary>
    public static string Label(string name, string? commandLine)
    {
        if (name.StartsWith("msiexec", StringComparison.OrdinalIgnoreCase) && commandLine != null)
        {
            var m = Regex.Match(commandLine, @"([^\\/""\s]+)\.msi", RegexOptions.IgnoreCase);
            if (m.Success) return m.Groups[1].Value;
        }
        return name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
    }
}

public sealed class WatcherEventArgs : EventArgs
{
    public string Message { get; init; } = "";
    public InstallTrace? Trace { get; init; }
}

/// <summary>
/// Fica de olho nos processos: quando um instalador abre, tira a foto "antes" sozinho; quando todos os
/// instaladores terminam, tira a "depois" e salva o rastro. Sem o usuário precisar fazer nada.
/// </summary>
public sealed class InstallWatcher : IDisposable
{
    private const int PollMs = 3000;
    private const int QuietPollsToFinish = 6;           // ~18 s sem nenhum instalador rodando
    private static readonly TimeSpan MaxDuration = TimeSpan.FromHours(3);

    private readonly Func<bool> _enabled;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _gate = new();
    private Task? _startTask;
    private string? _label;
    private DateTime _startedUtc;
    private int _quiet;
    private bool _finishing;
    // Aviso instantâneo de "processo abriu" (WMI). Sem ele, o instalador só era percebido no próximo ciclo
    // de 3 s — e o que ele criasse nesse intervalo ficava fora do rastro.
    private System.Management.ManagementEventWatcher? _startTrace;
    private readonly SemaphoreSlim _wake = new(0);

    public InstallWatcher(Func<bool> enabled) { _enabled = enabled; }

    public bool IsCapturing { get; private set; }
    public string? CurrentLabel => _label;

    /// <summary>Um instalador foi detectado e a foto "antes" começou.</summary>
    public event EventHandler<WatcherEventArgs>? Started;
    /// <summary>A captura terminou (Trace == null quando descartada ou cancelada).</summary>
    public event EventHandler<WatcherEventArgs>? Finished;

    public void Start()
    {
        // Sobra de uma captura automática interrompida (app fechado no meio): não vale mais.
        if (InstallMonitor.PendingAuto) InstallMonitor.CancelPending();
        try
        {
            _startTrace = new System.Management.ManagementEventWatcher(
                StartQuery());
            _startTrace.EventArrived += (_, e) =>
            {
                try
                {
                    var name = e.NewEvent["ProcessName"] as string;
                    if (!IsCapturing && name != null && LooksLikeInstaller(name)) _wake.Release();
                }
                catch (Exception ex) { Log.Swallowed(ex); }
            };
            _startTrace.Start();
        }
        catch (Exception ex)
        {
            // Precisa de administrador; sem ele, fica só a verificação a cada 3 s.
            Log.Warn("Aviso instantâneo de processos indisponível; usando verificação periódica", ex);
            _startTrace = null;
        }
        _ = Task.Run(Loop);
    }

    /// <summary>EventQuery, e não WqlEventQuery: esse tenta ler o SELECT como nome de classe e falha com "Parâmetro inválido".</summary>
    internal static System.Management.EventQuery StartQuery() => new("WQL", "SELECT ProcessName FROM Win32_ProcessStartTrace");

    /// <summary>Filtro rápido só pelo nome (a confirmação com caminho e linha de comando vem no Scan).</summary>
    internal static bool LooksLikeInstaller(string name) =>
        InstallerDetector.IsInstaller(name, null, null)
        || name.StartsWith("msiexec", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase);

    private async Task Loop()
    {
        var ct = _cts.Token;
        while (!ct.IsCancellationRequested)
        {
            try { await _wake.WaitAsync(PollMs, ct); } catch { return; }
            try
            {
                if (!IsCapturing && !_enabled()) continue;
                var running = Scan();
                if (!IsCapturing)
                {
                    if (running.Count == 0 || InstallMonitor.HasPending) continue;   // ou o usuário já está fazendo o modo manual
                    Begin(running[0]);
                }
                else
                {
                    _quiet = running.Count > 0 ? 0 : _quiet + 1;
                    if (_quiet >= QuietPollsToFinish || DateTime.UtcNow - _startedUtc > MaxDuration) await FinishNowAsync();
                }
            }
            catch { /* o vigia nunca pode derrubar o programa */ }
        }
    }

    private void Begin((string name, string? cmd) first)
    {
        lock (_gate)
        {
            if (IsCapturing) return;
            IsCapturing = true;
            _quiet = 0;
            _startedUtc = DateTime.UtcNow;
            _label = InstallerDetector.Label(first.name, first.cmd);
        }
        _startTask = InstallMonitor.StartAsync(_label!, null, _cts.Token, auto: true);
        Started?.Invoke(this, new WatcherEventArgs { Message = L.F($"Instalação detectada (“{_label}”). Monitorando…") });
    }

    /// <summary>Conclui agora (também usado pelo botão "Já instalei" quando a captura é automática).</summary>
    public async Task FinishNowAsync(IProgress<string>? progress = null)
    {
        lock (_gate)
        {
            if (!IsCapturing || _finishing) return;
            _finishing = true;
        }
        InstallTrace? trace = null;
        string msg;
        try
        {
            try { if (_startTask != null) await _startTask; } catch (Exception swallowed) { Log.Swallowed(swallowed); }
            if (InstallMonitor.HasPending) trace = await InstallMonitor.FinishAsync(progress);
            msg = trace != null
                ? L.F($"Rastro “{trace.Name}” salvo com {trace.Items.Count} item(ns). Será usado sozinho quando você remover esse programa.")
                : L.T("O instalador terminou, mas nada de novo foi instalado. Nenhum rastro salvo.");
        }
        catch (Exception ex) { msg = L.T("Não foi possível concluir o monitoramento: ") + ex.Message; InstallMonitor.CancelPending(); }
        finally { Reset(); }
        Finished?.Invoke(this, new WatcherEventArgs { Message = msg, Trace = trace });
    }

    public async Task CancelAsync()
    {
        lock (_gate) { if (!IsCapturing || _finishing) return; _finishing = true; }
        try { if (_startTask != null) await _startTask; } catch (Exception swallowed) { Log.Swallowed(swallowed); }
        InstallMonitor.CancelPending();
        Reset();
        Finished?.Invoke(this, new WatcherEventArgs { Message = L.T("Monitoramento cancelado.") });
    }

    private void Reset() { lock (_gate) { IsCapturing = false; _finishing = false; _startTask = null; _label = null; _quiet = 0; } }

    /// <summary>Instaladores rodando agora.</summary>
    private static List<(string name, string? cmd)> Scan()
    {
        var found = new List<(string, string?)>();
        try
        {
            using var searcher = new System.Management.ManagementObjectSearcher("SELECT ProcessId, Name, ExecutablePath, CommandLine FROM Win32_Process");
            foreach (System.Management.ManagementBaseObject o in searcher.Get())
            {
                try
                {
                    if (o["ProcessId"] is uint pid && pid == (uint)Environment.ProcessId) continue;
                    var name = o["Name"] as string;
                    var cmd = o["CommandLine"] as string;
                    if (InstallerDetector.IsInstaller(name, o["ExecutablePath"] as string, cmd)) found.Add((name!, cmd));
                }
                catch (Exception swallowed) { Log.Swallowed(swallowed); }
                finally { o.Dispose(); }
            }
        }
        catch (Exception swallowed) { Log.Swallowed(swallowed); }
        return found;
    }

    public void Dispose()
    {
        try { _startTrace?.Stop(); _startTrace?.Dispose(); } catch (Exception ex) { Log.Swallowed(ex); }
        _cts.Cancel();
        _cts.Dispose();
    }
}
