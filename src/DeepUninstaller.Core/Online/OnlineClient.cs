using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DeepUninstaller.Core.Util;

namespace DeepUninstaller.Core.Online;

/// <summary>Acesso à internet. Nunca lança exceção: sem rede / erro devolve null. Os testes usam uma versão falsa.</summary>
public interface IOnlineClient
{
    /// <summary>Texto da resposta. null = offline ou erro de rede; (404, "") = servidor respondeu "não existe".</summary>
    Task<OnlineResponse<string>> GetStringAsync(string url, CancellationToken ct);
    Task<OnlineResponse<byte[]>> GetBytesAsync(string url, int maxBytes, CancellationToken ct);
    /// <summary>Baixa um arquivo grande direto para o disco (ex.: lista de saves). Devolve false se falhar.</summary>
    Task<bool> DownloadFileAsync(string url, string destination, IProgress<string>? progress, CancellationToken ct);
}

/// <param name="Reachable">Falso = não deu para falar com o servidor (offline). Nunca guardar isto no cache.</param>
public sealed record OnlineResponse<T>(bool Reachable, int Status, T? Value) where T : class
{
    public bool Ok => Reachable && Status is >= 200 and < 300 && Value != null;
    public static OnlineResponse<T> Offline => new(false, 0, null);
}

public sealed class HttpOnlineClient : IOnlineClient
{
    // Só o nome do programa (ou o id da loja) vai na URL. Nada do seu PC: nem caminhos, nem usuário.
    private static readonly HttpClient Http = Create();
    private static readonly SemaphoreSlim Gate = new(2);

    private static HttpClient Create()
    {
        var h = new HttpClient(new HttpClientHandler { AllowAutoRedirect = true, AutomaticDecompression = DecompressionMethods.All }) { Timeout = TimeSpan.FromSeconds(8) };
        h.DefaultRequestHeaders.UserAgent.ParseAdd("DeepUninstaller/1.0");
        return h;
    }

    public async Task<OnlineResponse<string>> GetStringAsync(string url, CancellationToken ct)
    {
        await Gate.WaitAsync(ct);
        try
        {
            using var r = await Http.GetAsync(url, ct);
            var text = r.IsSuccessStatusCode ? await r.Content.ReadAsStringAsync(ct) : "";
            return new(true, (int)r.StatusCode, text);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { return OnlineResponse<string>.Offline; }
        finally { Gate.Release(); }
    }

    public async Task<OnlineResponse<byte[]>> GetBytesAsync(string url, int maxBytes, CancellationToken ct)
    {
        await Gate.WaitAsync(ct);
        try
        {
            using var r = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!r.IsSuccessStatusCode) return new(true, (int)r.StatusCode, Array.Empty<byte>());
            if (r.Content.Headers.ContentLength > maxBytes) return new(true, 413, Array.Empty<byte>());
            var bytes = await r.Content.ReadAsByteArrayAsync(ct);
            return bytes.Length > maxBytes ? new(true, 413, Array.Empty<byte>()) : new(true, (int)r.StatusCode, bytes);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { return OnlineResponse<byte[]>.Offline; }
        finally { Gate.Release(); }
    }

    public async Task<bool> DownloadFileAsync(string url, string destination, IProgress<string>? progress, CancellationToken ct)
    {
        var tmp = destination + ".part";
        try
        {
            using var big = new HttpClient(new HttpClientHandler { AutomaticDecompression = DecompressionMethods.All }) { Timeout = TimeSpan.FromMinutes(5) };
            big.DefaultRequestHeaders.UserAgent.ParseAdd("DeepUninstaller/1.0");
            using var r = await big.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!r.IsSuccessStatusCode) return false;
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            await using (var src = await r.Content.ReadAsStreamAsync(ct))
            await using (var dst = File.Create(tmp))
            {
                var buf = new byte[81920];
                long total = 0; int n; long last = 0;
                while ((n = await src.ReadAsync(buf, ct)) > 0)
                {
                    await dst.WriteAsync(buf.AsMemory(0, n), ct);
                    total += n;
                    if (total - last > 2_000_000) { last = total; progress?.Report(L.F($"Baixando a lista de saves dos jogos… {Format.Bytes(total)}")); }
                }
            }
            File.Move(tmp, destination, true);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { try { File.Delete(tmp); } catch (Exception swallowed) { Log.Swallowed(swallowed); } throw; }
        catch { try { File.Delete(tmp); } catch (Exception swallowed) { Log.Swallowed(swallowed); } return false; }
    }
}

/// <summary>Cache em disco das respostas (validade de 30 dias, inclusive "não achei"). Depois da primeira consulta, funciona offline.</summary>
public sealed class OnlineCache
{
    public static readonly TimeSpan DefaultTtl = TimeSpan.FromDays(30);
    public string Folder { get; }
    public string IconsFolder => Path.Combine(Folder, "icons");

    public OnlineCache(string? folder = null)
    {
        Folder = folder ?? Path.Combine(KnownDirs.DataRoot, "OnlineCache");
    }

    private string FileFor(string key)
    {
        var h = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(key)))[..20].ToLowerInvariant();
        return Path.Combine(Folder, h + ".json");
    }

    private sealed record Entry(DateTime Expires, string Json);

    public bool TryGet<T>(string key, out T? value)
    {
        value = default;
        try
        {
            var f = FileFor(key);
            if (!File.Exists(f)) return false;
            var e = JsonSerializer.Deserialize<Entry>(File.ReadAllText(f));
            if (e is null || e.Expires < DateTime.UtcNow) return false;
            value = JsonSerializer.Deserialize<T>(e.Json);
            return true;
        }
        catch { return false; }
    }

    public void Set<T>(string key, T value, TimeSpan? ttl = null)
    {
        try
        {
            Directory.CreateDirectory(Folder);
            var e = new Entry(DateTime.UtcNow + (ttl ?? DefaultTtl), JsonSerializer.Serialize(value));
            File.WriteAllText(FileFor(key), JsonSerializer.Serialize(e));
        }
        catch (Exception swallowed) { Log.Swallowed(swallowed); }
    }

    public long SizeBytes => PathUtil.Size(Folder);

    public void Clear()
    {
        try { if (Directory.Exists(Folder)) Directory.Delete(Folder, true); } catch (Exception swallowed) { Log.Swallowed(swallowed); }
    }

    /// <summary>Caminho do ícone em cache para um programa, se existir (png/ico/jpg).</summary>
    public string? FindIcon(string appName)
    {
        var stem = IconStem(appName);
        foreach (var ext in new[] { ".png", ".ico", ".jpg" })
        {
            var p = Path.Combine(IconsFolder, stem + ext);
            if (File.Exists(p)) return p;
        }
        return null;
    }

    public static string IconStem(string appName) =>
        Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(TextNorm.Compact(appName))))[..16].ToLowerInvariant();
}
