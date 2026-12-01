using System.Runtime.CompilerServices;
using System.Text;

namespace DeepUninstaller.Core.Util;

public enum LogLevel { Debug, Info, Warn, Error }

/// <summary>
/// Log simples em arquivo (ProgramData\DeepUninstaller\logs\AAAA-MM-DD.log). Nunca lança exceção.
/// Erros "engolidos" de propósito (arquivo sem acesso, chave inexistente...) vão como Debug e só são gravados
/// com <see cref="Verbose"/> ligado — assim o log não enche numa varredura, mas dá para investigar um problema.
/// </summary>
public static class Log
{
    private static readonly object Gate = new();
    private static string? _dirOverride;

    /// <summary>Grava também as mensagens de Debug (inclui todos os erros ignorados). Liga com a variável DEEPUNINSTALLER_VERBOSE=1.</summary>
    public static bool Verbose { get; set; } = Environment.GetEnvironmentVariable("DEEPUNINSTALLER_VERBOSE") == "1";

    /// <summary>Quantos erros foram ignorados nesta execução (mostrado no log ao fechar, útil para diagnóstico).</summary>
    public static int SwallowedCount => _swallowed;
    private static int _swallowed;

    public static string Folder => _dirOverride ?? Path.Combine(KnownDirs.DataRoot, "logs");

    /// <summary>Só para testes.</summary>
    internal static void RedirectTo(string? folder) => _dirOverride = folder;

    public static void Debug(string msg) { if (Verbose) Write(LogLevel.Debug, msg); }
    public static void Info(string msg) => Write(LogLevel.Info, msg);
    public static void Warn(string msg, Exception? ex = null) => Write(LogLevel.Warn, ex is null ? msg : $"{msg}: {ex}");
    public static void Error(string msg, Exception? ex = null) => Write(LogLevel.Error, ex is null ? msg : $"{msg}: {ex}");

    /// <summary>Para os catch que ignoram o erro de propósito: conta e, no modo detalhado, registra de onde veio.</summary>
    public static void Swallowed(Exception ex, [CallerFilePath] string file = "", [CallerMemberName] string member = "", [CallerLineNumber] int line = 0)
    {
        Interlocked.Increment(ref _swallowed);
        if (Verbose) Write(LogLevel.Debug, $"ignorado em {Path.GetFileName(file)}:{line} ({member}): {ex.GetType().Name}: {ex.Message}");
    }

    private static void Write(LogLevel level, string msg)
    {
        try
        {
            var dir = Folder;
            Directory.CreateDirectory(dir);
            var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{level.ToString().ToUpperInvariant(),-5}] {msg}{Environment.NewLine}";
            lock (Gate) File.AppendAllText(Path.Combine(dir, $"{DateTime.Now:yyyy-MM-dd}.log"), line, Encoding.UTF8);
        }
        catch { /* o log nunca pode derrubar o programa */ }
    }

    /// <summary>Apaga logs com mais de <paramref name="days"/> dias.</summary>
    public static void Cleanup(int days = 30)
    {
        try
        {
            foreach (var f in Directory.EnumerateFiles(Folder, "*.log"))
                if (File.GetLastWriteTimeUtc(f) < DateTime.UtcNow.AddDays(-days)) File.Delete(f);
        }
        catch (Exception ex) { Swallowed(ex); }
    }
}

/// <summary>Gravação atômica: escreve num arquivo temporário ao lado e troca de uma vez. Uma queda no meio nunca deixa o arquivo pela metade.</summary>
public static class AtomicFile
{
    public static void WriteAllText(string path, string content, bool keepBackup = false)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(path))!;
        Directory.CreateDirectory(dir);
        var tmp = Path.Combine(dir, "." + Path.GetFileName(path) + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp");
        try
        {
            using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var w = new StreamWriter(fs, new UTF8Encoding(false)))
            {
                w.Write(content);
                w.Flush();
                fs.Flush(flushToDisk: true);
            }
            if (File.Exists(path))
            {
                var bak = keepBackup ? path + ".bak" : null;
                File.Replace(tmp, path, bak, ignoreMetadataErrors: true);
            }
            else File.Move(tmp, path);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch (Exception swallowed) { Log.Swallowed(swallowed); }
        }
    }
}
