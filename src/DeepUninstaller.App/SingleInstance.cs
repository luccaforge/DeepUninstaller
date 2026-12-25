using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using DeepUninstaller.Core.Util;

namespace DeepUninstaller.App;

/// <summary>
/// Uma janela por sessão do Windows: duas abertas ao mesmo tempo mexeriam na mesma quarentena, nos mesmos bloqueios e nas mesmas
/// configurações. A segunda só manda a primeira aparecer (e repassa o que o botão direito pediu).
/// </summary>
sealed class SingleInstance : IDisposable
{
    private static readonly string Name = $"DeepUninstaller.{System.Diagnostics.Process.GetCurrentProcess().SessionId}";
    private readonly Mutex _mutex;
    private readonly CancellationTokenSource _cts = new();

    private SingleInstance(Mutex m) { _mutex = m; }

    /// <summary>null = já existe outra aberta.</summary>
    public static SingleInstance? Acquire()
    {
        var m = new Mutex(false, $@"Local\{Name}");
        try { if (m.WaitOne(0)) return new SingleInstance(m); }
        catch (AbandonedMutexException) { return new SingleInstance(m); }   // a anterior foi derrubada: a vaga é nossa
        m.Dispose();
        return null;
    }

    /// <summary>Pede à janela já aberta para aparecer. false = ela não respondeu.</summary>
    public static bool Notify(string? path)
    {
        try
        {
            AllowSetForegroundWindow(-1);
            using var pipe = new NamedPipeClientStream(".", Name, PipeDirection.Out);
            pipe.Connect(5000);
            using var w = new StreamWriter(pipe, new UTF8Encoding(false));
            w.Write(path ?? "");
            return true;
        }
        catch (Exception ex) { Log.Warn("A janela já aberta não respondeu", ex); return false; }
    }

    /// <param name="onMessage">Chamado fora da thread da interface, com o caminho pedido ("" = só mostrar a janela).</param>
    public void Listen(Action<string> onMessage) => _ = Task.Run(async () =>
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                using var pipe = new NamedPipeServerStream(Name, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                await pipe.WaitForConnectionAsync(_cts.Token);
                using var r = new StreamReader(pipe, Encoding.UTF8);
                var buf = new char[4096];
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                limit.CancelAfter(3000);
                var n = await r.ReadBlockAsync(buf, limit.Token);
                onMessage(new string(buf, 0, n));
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { Log.Swallowed(ex); try { await Task.Delay(500, _cts.Token); } catch (OperationCanceledException) { } }
        }
    });

    public void Dispose()
    {
        _cts.Cancel();
        try { _mutex.ReleaseMutex(); } catch (Exception ex) { Log.Swallowed(ex); }
        _mutex.Dispose();
    }

    [DllImport("user32.dll")] private static extern bool AllowSetForegroundWindow(int pid);
}
