using System.Security.Cryptography;
using System.Text.Json;
using DeepUninstaller.Core.Util;

namespace DeepUninstaller.Core.Online;

/// <param name="Sha256">Hash do arquivo informado pelo GitHub (null se a release não traz).</param>
public sealed record UpdateInfo(Version Version, string Tag, string DownloadUrl, string? Sha256, string Notes, string PageUrl);

/// <summary>
/// Procura uma versão nova na última "release" do repositório no GitHub. Nada do seu PC é enviado (é um GET público).
/// Só baixa o instalador do próprio repositório, por HTTPS, e confere o hash quando o GitHub informa um.
/// </summary>
public static class UpdateChecker
{
    public const string Repo = "luccaforge/DeepUninstaller";
    public const string AssetName = "DeepUninstaller-Setup.exe";
    public static string ApiUrl => $"https://api.github.com/repos/{Repo}/releases/latest";

    /// <summary>Devolve a versão nova, ou null se já está na última, se estiver offline ou se a release for inválida.</summary>
    public static async Task<UpdateInfo?> CheckAsync(IOnlineClient client, Version current, CancellationToken ct)
    {
        var r = await client.GetStringAsync(ApiUrl, ct);
        if (!r.Ok) return null;
        var info = Parse(r.Value!);
        return info != null && info.Version > current ? info : null;
    }

    public static UpdateInfo? Parse(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (Bool(root, "draft") || Bool(root, "prerelease")) return null;
            var tag = Str(root, "tag_name");
            if (tag == null || !TryParseVersion(tag, out var version)) return null;
            if (!root.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array) return null;
            foreach (var a in assets.EnumerateArray())
            {
                if (!AssetName.Equals(Str(a, "name"), StringComparison.OrdinalIgnoreCase)) continue;
                var url = Str(a, "browser_download_url");
                if (!IsTrustedUrl(url)) return null;
                var digest = Str(a, "digest");
                var sha = digest != null && digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) ? digest[7..].Trim().ToLowerInvariant() : null;
                return new UpdateInfo(version, tag, url!, sha, Str(root, "body") ?? "", Str(root, "html_url") ?? $"https://github.com/{Repo}/releases");
            }
        }
        catch (Exception ex) { Log.Swallowed(ex); }
        return null;
    }

    /// <summary>"v1.2.0" → 1.2.0. Aceita 2 a 4 números; ignora sufixos como "-beta" (que a Parse já recusa via prerelease).</summary>
    public static bool TryParseVersion(string tag, out Version version)
    {
        var t = tag.Trim().TrimStart('v', 'V');
        var cut = t.IndexOfAny(new[] { '-', '+', ' ' });
        if (cut >= 0) t = t[..cut];
        var ok = Version.TryParse(t, out var v) && v != null;
        version = ok ? new Version(v!.Major, v.Minor, Math.Max(v.Build, 0)) : new Version(0, 0, 0);
        return ok;
    }

    /// <summary>Só aceita arquivos do próprio repositório, por HTTPS.</summary>
    public static bool IsTrustedUrl(string? url) =>
        url != null && Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps
        && u.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
        && u.AbsolutePath.StartsWith($"/{Repo}/releases/download/", StringComparison.OrdinalIgnoreCase);

    /// <summary>Baixa o instalador para a pasta temporária. null = falhou ou o hash não confere.</summary>
    public static async Task<string?> DownloadAsync(IOnlineClient client, UpdateInfo info, CancellationToken ct)
    {
        if (!IsTrustedUrl(info.DownloadUrl)) return null;
        var dir = Path.Combine(Path.GetTempPath(), "DeepUninstaller-update");
        var file = Path.Combine(dir, AssetName);
        try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch (Exception ex) { Log.Swallowed(ex); }
        if (!await client.DownloadFileAsync(info.DownloadUrl, file, null, ct)) return null;
        if (info.Sha256 != null)
        {
            string actual;
            await using (var fs = File.OpenRead(file)) actual = Convert.ToHexString(await SHA256.HashDataAsync(fs, ct)).ToLowerInvariant();
            if (actual != info.Sha256) { try { File.Delete(file); } catch (Exception ex) { Log.Swallowed(ex); } return null; }
        }
        return file;
    }

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    private static bool Bool(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
}
