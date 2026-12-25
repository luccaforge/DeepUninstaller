using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using DeepUninstaller.Core.Util;

namespace DeepUninstaller.Core.Online;

/// <param name="Sha256">Hash do arquivo informado pelo GitHub (null se a release não traz).</param>
public sealed record UpdateInfo(Version Version, string Tag, string DownloadUrl, string? Sha256, string Notes, string PageUrl);

/// <summary>
/// Procura uma versão nova na última "release" do repositório no GitHub. Nada do seu PC é enviado (é um GET público).
/// Só baixa o instalador do próprio repositório, por HTTPS, e SEMPRE confere o hash informado pelo GitHub: sem hash, não instala.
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

    private static string UpdateRoot => Path.Combine(KnownDirs.DataRoot, "Update");

    /// <summary>Apaga instaladores de atualizações anteriores.</summary>
    public static void CleanUp()
    {
        try { if (Directory.Exists(UpdateRoot)) Actions.QuarantineManager.ForceDelete(UpdateRoot); } catch (Exception ex) { Log.Swallowed(ex); }
    }

    /// <summary>
    /// Pasta nova, de nome imprevisível, em que só administradores (e o Windows) podem gravar. O instalador vai rodar como
    /// administrador: na pasta Temp, qualquer programa do usuário conseguiria trocá-lo entre a conferência e a execução.
    /// </summary>
    internal static string CreateSafeFolder()
    {
        var sec = new DirectorySecurity();
        sec.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        void Allow(IdentityReference who, FileSystemRights rights) => sec.AddAccessRule(new FileSystemAccessRule(who, rights,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        Allow(admins, FileSystemRights.FullControl);
        Allow(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl);
        using var me = WindowsIdentity.GetCurrent();
        if (new WindowsPrincipal(me).IsInRole(WindowsBuiltInRole.Administrator)) sec.SetOwner(admins);
        else Allow(me.User!, FileSystemRights.FullControl);   // só em compilações de teste, sem administrador
        var dir = new DirectoryInfo(Path.Combine(UpdateRoot, Convert.ToHexString(RandomNumberGenerator.GetBytes(8))));
        Directory.CreateDirectory(UpdateRoot);
        dir.Create(sec);
        return dir.FullName;
    }

    /// <summary>
    /// Abre o instalador TRAVADO contra alterações (ninguém consegue gravar, apagar nem mover enquanto o arquivo estiver aberto) e
    /// confere o hash já com a trava. Mantenha o retorno aberto até o instalador ter iniciado. null = não confere.
    /// </summary>
    public static FileStream? OpenVerified(string file, string sha256)
    {
        FileStream? fs = null;
        try
        {
            fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (Convert.ToHexString(SHA256.HashData(fs)).Equals(sha256, StringComparison.OrdinalIgnoreCase)) return fs;
        }
        catch (Exception ex) { Log.Swallowed(ex); }
        fs?.Dispose();
        return null;
    }

    /// <summary>Baixa o instalador para uma pasta protegida. null = falhou, o GitHub não informou o hash ou ele não confere.</summary>
    public static async Task<string?> DownloadAsync(IOnlineClient client, UpdateInfo info, CancellationToken ct)
    {
        if (!IsTrustedUrl(info.DownloadUrl) || info.Sha256 is not { Length: 64 }) return null;
        CleanUp();
        var file = Path.Combine(CreateSafeFolder(), AssetName);
        if (!await client.DownloadFileAsync(info.DownloadUrl, file, null, ct)) return null;
        using (var ok = await Task.Run(() => OpenVerified(file, info.Sha256), ct))
            if (ok != null) return file;
        CleanUp();
        return null;
    }

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    private static bool Bool(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
}
