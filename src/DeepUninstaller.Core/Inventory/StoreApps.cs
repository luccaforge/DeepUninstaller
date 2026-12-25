using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using DeepUninstaller.Core.Models;
using DeepUninstaller.Core.Util;

namespace DeepUninstaller.Core.Inventory;

/// <summary>Apps da Microsoft Store e jogos do Xbox instalados para o usuário (pacotes MSIX/AppX).</summary>
public static partial class StoreInventory
{
    private const string PackagesKey = @"HKCU\Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages";

    [GeneratedRegex(@"^(?<name>[^_]+)_(?<ver>[^_]+)_(?<arch>[^_]*)_(?<res>[^_]*)_(?<pub>[a-z0-9]{13})$", RegexOptions.IgnoreCase)]
    private static partial Regex FullNameRx();

    /// <summary>
    /// Peças do próprio Windows que também são pacotes. Tirar uma delas quebra a Loja, a Segurança do Windows, a instalação de
    /// outros apps... Não aparecem na lista.
    /// </summary>
    private static readonly string[] Essential =
    {
        "Microsoft.WindowsStore", "Microsoft.StorePurchaseApp", "Microsoft.DesktopAppInstaller", "Microsoft.SecHealthUI", "Microsoft.Services.Store",
        "Microsoft.VCLibs", "Microsoft.NET.", "Microsoft.UI.Xaml", "Microsoft.WindowsAppRuntime", "MicrosoftCorporationII.WinAppRuntime", "Microsoft.WinAppRuntime",
        "Microsoft.Winget", "MicrosoftWindows.", "Microsoft.Windows.", "windows.immersivecontrolpanel", "Microsoft.AAD", "Microsoft.AccountsControl",
        "Microsoft.LockApp", "Microsoft.CredDialogHost", "Microsoft.ECApp", "Microsoft.AsyncTextService", "Microsoft.BioEnrollment", "Microsoft.Win32WebViewHost",
        "Microsoft.XboxIdentityProvider", "Microsoft.GamingServices", "Microsoft.DirectXRuntime", "Microsoft.LanguageExperiencePack", "Microsoft.HEIFImageExtension",
        "Microsoft.WebpImageExtension", "Microsoft.VP9VideoExtensions", "Microsoft.WebMediaExtensions", "Microsoft.HEVCVideoExtension", "Microsoft.AV1VideoExtension",
        "Microsoft.RawImageExtension", "Microsoft.MPEG2VideoExtension", "Microsoft.AVCEncoderVideoExtension", "Microsoft.ApplicationCompatibilityEnhancements",
        "Windows.", "Microsoft.Ink", "Microsoft.OneCoreUAP", "NcsiUwpApp", "1527c705-839a-4832-9118-54d4Bd6a0c89", "c5e2524a-ea46-4f67-841f-6a9465d9d515",
        "E2A4F912-2574-4A75-9BB0-0D023378592B", "F46D4000-FD22-4DB4-AC8E-4E1DDDE828FE",
    };

    public static List<InstalledApp> Load()
    {
        var list = new List<InstalledApp>();
        foreach (var full in RegUtil.SubKeys(PackagesKey))
        {
            try { if (Read(full) is { } app) list.Add(app); }
            catch (Exception ex) { Log.Swallowed(ex); }
        }
        // Mais de uma versão registrada (atualização pendente): fica a mais nova.
        return list.GroupBy(a => a.StoreId, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.OrderByDescending(a => Version.TryParse(a.Version, out var v) ? v : new Version(0, 0)).First()).ToList();
    }

    /// <summary>"Nome_1.0_x64__pub" → (nome, versão, família). null = não é um nome de pacote.</summary>
    internal static (string name, string version, string family)? ParseFullName(string full)
    {
        var m = FullNameRx().Match(full);
        return m.Success ? (m.Groups["name"].Value, m.Groups["ver"].Value, $"{m.Groups["name"].Value}_{m.Groups["pub"].Value}") : null;
    }

    internal static bool IsEssential(string packageName) => Essential.Any(e => packageName.StartsWith(e, StringComparison.OrdinalIgnoreCase));

    private static InstalledApp? Read(string full)
    {
        if (ParseFullName(full) is not { } id || IsEssential(id.name)) return null;
        var key = $@"{PackagesKey}\{full}";
        var root = PathUtil.Normalize(RegUtil.GetString(key, "PackageRootFolder"));
        if (root is null || !Directory.Exists(root) || PathUtil.IsUnderOrEqual(root, KnownDirs.Windows)) return null;   // SystemApps = parte do Windows

        var info = ReadManifest(Path.Combine(root, "AppxManifest.xml"));
        if (info is null || info.Framework || info.Executables.Count == 0) return null;   // biblioteca/idioma, não é um app

        var name = Resolve(RegUtil.GetString(key, "DisplayName"), full) ?? Resolve(info.DisplayName, full) ?? Friendly(id.name);
        bool game = File.Exists(Path.Combine(root, "MicrosoftGame.config")) || root.Contains(@"\XboxGames\", StringComparison.OrdinalIgnoreCase);
        var exe = info.Executables.Select(e => Path.Combine(root, e)).FirstOrDefault(File.Exists);
        return new InstalledApp
        {
            Id = "store:" + id.family, Name = name, Source = game ? AppSource.Xbox : AppSource.Loja,
            Publisher = Resolve(info.Publisher, full), Version = id.version, InstallLocation = RealLocation(root),
            StoreId = id.family, PackageFullName = full, MainExePath = exe, DisplayIcon = LogoFile(root, info.Logo),
        };
    }

    public sealed record ManifestInfo(string? DisplayName, string? Publisher, string? Logo, bool Framework, List<string> Executables);

    public static ManifestInfo? ReadManifest(string file)
    {
        try
        {
            if (!File.Exists(file)) return null;
            var root = XDocument.Load(file).Root;
            if (root is null) return null;
            XElement? El(XElement? e, string n) => e?.Elements().FirstOrDefault(x => x.Name.LocalName == n);
            var props = El(root, "Properties");
            var apps = El(root, "Applications")?.Elements().Where(x => x.Name.LocalName == "Application").ToList() ?? new();
            // Só componentes sem ícone no menu Iniciar (AppListEntry="none"): peças de apoio, não apps.
            apps.RemoveAll(a => El(a, "VisualElements")?.Attribute("AppListEntry")?.Value.Equals("none", StringComparison.OrdinalIgnoreCase) == true);
            var visual = apps.Select(a => El(a, "VisualElements")).FirstOrDefault(v => v != null);
            // O logo do app (44x44) é o ícone de verdade; o de Properties é o da página na Loja.
            var logo = visual?.Attribute("Square44x44Logo")?.Value ?? visual?.Attribute("Square150x150Logo")?.Value ?? El(props, "Logo")?.Value;
            return new ManifestInfo(El(props, "DisplayName")?.Value, El(props, "PublisherDisplayName")?.Value, logo,
                El(props, "Framework")?.Value.Trim().Equals("true", StringComparison.OrdinalIgnoreCase) == true,
                apps.Select(a => a.Attribute("Executable")?.Value ?? "app").Where(e => e.Length > 0).ToList());
        }
        catch (Exception ex) { Log.Swallowed(ex); return null; }
    }

    /// <summary>
    /// O manifesto cita "Assets\Logo.png", mas no disco só existem as variações (Logo.scale-200.png, Logo.targetsize-48_altform-unplated.png).
    /// Escolhe a mais próxima de 48 px.
    /// </summary>
    public static string? LogoFile(string root, string? logo)
    {
        if (string.IsNullOrWhiteSpace(logo)) return null;
        try
        {
            var exact = Path.Combine(root, logo);
            var dir = Path.GetDirectoryName(exact);
            var stem = Path.GetFileNameWithoutExtension(exact);
            if (dir is null || !Directory.Exists(dir)) return null;
            var all = PathUtil.Files(dir, stem + "*.png").Where(f =>
            {
                var n = Path.GetFileNameWithoutExtension(f);
                return n.Length == stem.Length || n[stem.Length] == '.';
            }).ToList();
            static int Score(string f)
            {
                var n = Path.GetFileName(f).ToLowerInvariant();
                int s = n.Contains("contrast-") ? 1000 : 0;
                if (n.Contains("altform-lightunplated")) s += 40;
                var t = Regex.Match(n, @"targetsize-(\d+)");
                if (t.Success) return s + Math.Abs(int.Parse(t.Groups[1].Value) - 48);
                var c = Regex.Match(n, @"scale-(\d+)");
                return s + 60 + (c.Success ? Math.Abs(int.Parse(c.Groups[1].Value) - 200) / 10 : 5);
            }
            return all.OrderBy(Score).FirstOrDefault() ?? (File.Exists(exact) ? exact : null);
        }
        catch (Exception ex) { Log.Swallowed(ex); return null; }
    }

    /// <summary>Jogos do Xbox: a pasta em WindowsApps é uma junção para X:\XboxGames\Nome\Content.</summary>
    private static string RealLocation(string root)
    {
        try { return new DirectoryInfo(root).ResolveLinkTarget(true)?.FullName is { } t && Directory.Exists(t) ? t : root; }
        catch (Exception ex) { Log.Swallowed(ex); return root; }
    }

    /// <summary>"@{Pacote?ms-resource://...}" ou "ms-resource:Nome" → texto no idioma do Windows. Texto comum volta como está.</summary>
    private static string? Resolve(string? s, string full)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        if (s.StartsWith("ms-resource:", StringComparison.OrdinalIgnoreCase))
        {
            var rest = s["ms-resource:".Length..];
            var name = ParseFullName(full)?.name;
            foreach (var uri in rest.StartsWith("//") ? new[] { s } : rest.StartsWith('/')
                         ? new[] { "ms-resource://" + name + rest } : new[] { $"ms-resource://{name}/Resources/{rest}", $"ms-resource://{name}/{rest}" })
                if (Indirect($"@{{{full}?{uri}}}") is { } r) return r;
            return null;
        }
        return s.StartsWith("@{") ? Indirect(s) : s.Trim();
    }

    private static string? Indirect(string s)
    {
        var sb = new StringBuilder(512);
        return SHLoadIndirectString(s, sb, sb.Capacity, IntPtr.Zero) == 0 && sb.Length > 0 && !sb.ToString().StartsWith("ms-resource") ? sb.ToString().Trim() : null;
    }

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
    private static extern int SHLoadIndirectString(string source, StringBuilder outBuf, int cch, IntPtr reserved);

    /// <summary>"SpotifyAB.SpotifyMusic" → "SpotifyMusic".</summary>
    private static string Friendly(string packageName) => packageName[(packageName.LastIndexOf('.') + 1)..];

    /// <summary>O pacote ainda está registrado para o usuário?</summary>
    public static bool IsInstalled(string family) =>
        RegUtil.SubKeys(PackagesKey).Any(f => ParseFullName(f)?.family.Equals(family, StringComparison.OrdinalIgnoreCase) == true);

    /// <summary>
    /// Pede ao Windows para remover o pacote (Remove-AppxPackage), para o usuário da sessão. Devolve null se deu certo, ou o erro.
    /// </summary>
    public static async Task<string?> RemoveAsync(InstalledApp app, CancellationToken ct)
    {
        var full = app.PackageFullName;
        // Só um nome de pacote válido chega ao PowerShell.
        if (full is null || app.StoreId is null || !Regex.IsMatch(full, @"^[A-Za-z0-9.\-_~]+$")) return L.T("Nome de pacote inválido");
        var script = $"$ErrorActionPreference='Stop'; try {{ Remove-AppxPackage -Package '{full}' }} catch {{ [Console]::Error.WriteLine($_.Exception.Message); exit 1 }}";
        var args = "-NoProfile -NonInteractive -ExecutionPolicy Bypass -WindowStyle Hidden -EncodedCommand " + Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        var ps = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
        Log.Info($"Removendo o pacote {full}");
        string error = "";
        if (UserContext.IsOtherUser)
        {
            // O pacote é do usuário da sessão, não do administrador que elevou.
            using var p = UnelevatedLauncher.Start($"\"{ps}\" {args}", null);
            if (p is null) return L.T("Não foi possível abrir o PowerShell como o usuário da sessão");
            await p.WaitForExitAsync(ct);
        }
        else
        {
            var (code, output) = await Task.Run(() => ProcUtil.Run(ps, args, 10 * 60_000), ct);
            if (code != 0) error = output.Trim();
        }
        for (int i = 0; i < 10 && IsInstalled(app.StoreId); i++) await Task.Delay(500, ct);
        if (!IsInstalled(app.StoreId)) return null;
        return error.Length > 0 ? error : L.T("O Windows não removeu o app");
    }
}
