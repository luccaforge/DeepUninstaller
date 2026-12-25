using System.IO;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using DeepUninstaller.Core.Inventory;
using DeepUninstaller.Core.Models;
using DeepUninstaller.Core.Util;

namespace DeepUninstaller.App;

/// <summary>Programa na lista, com ícone/capa carregados em segundo plano.</summary>
public partial class AppItem : ObservableObject
{
    public InstalledApp App { get; }
    public AppItem(InstalledApp app) { App = app; }

    [ObservableProperty] private ImageSource? icon;
    [ObservableProperty] private ImageSource? cover;

    /// <summary>Marcado para desinstalar vários de uma vez.</summary>
    [ObservableProperty] private bool isChecked;
    public Action? CheckedChanged { get; set; }
    partial void OnIsCheckedChanged(bool value) => CheckedChanged?.Invoke();

    public override string ToString() => $"{Name}, {SourceLabel}, {SizeLabel}";

    public string Name => App.Name;
    public string Initial => string.IsNullOrEmpty(App.Name) ? "?" : App.Name.TrimStart('{', '[', '(')[..1].ToUpperInvariant();
    public string Subtitle => string.Join("  •  ", new[] { App.Publisher, App.Version is { Length: > 0 } v ? "v" + v : null }.Where(s => !string.IsNullOrWhiteSpace(s)));
    public string SourceLabel => App.SourceLabel;
    public string SizeLabel => App.SizeLabel;
    public long Size => App.SizeBytes ?? 0;
    public bool IsGame => App.IsGame;

    public Brush SourceBrush => App.Source switch
    {
        AppSource.Steam => B("#1B75BB"),
        AppSource.Epic => B("#3D3D46"),
        AppSource.Gog => B("#7C3AED"),
        AppSource.Ea => B("#E2442F"),
        AppSource.Ubisoft => B("#0070FF"),
        AppSource.Msi => B("#334155"),
        AppSource.Loja => B("#0E7490"),
        AppSource.Xbox => B("#107C10"),
        AppSource.Portatil => B("#0F766E"),
        AppSource.Removido => B("#9A3412"),
        _ => B("#2B3346"),
    };

    public bool HasIcon => Icon != null || Cover != null;

    /// <summary>Ícone baixado da internet (arquivo em cache). Só é usado quando o programa não tem ícone próprio.</summary>
    public void SetOnlineIcon(string path)
    {
        try
        {
            var bmp = AppIcons.Bitmap(path, 96);
            if (bmp is null) return;
            System.Windows.Application.Current.Dispatcher.Invoke(() => Icon ??= bmp);
        }
        catch (Exception swallowed) { Log.Swallowed(swallowed); }
    }

    private static SolidColorBrush B(string hex) { var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex)); b.Freeze(); return b; }

    public void LoadImages()
    {
        try
        {
            if (App.Source == AppSource.Steam && App.StoreId != null)
            {
                var (icon, header) = SteamArt(App.StoreId);
                if (header != null) Cover = AppIcons.Bitmap(header, 460);
                if (icon != null) Icon = AppIcons.Bitmap(icon, 64);
            }
            Icon ??= ExeIcon(App);
            if (App.Source is AppSource.Programa or AppSource.Msi) AppIcons.RememberBrand(App.Publisher, Icon);
        }
        catch (Exception swallowed) { Log.Swallowed(swallowed); }
    }

    private static (string? icon, string? header) SteamArt(string appid)
    {
        var root = SteamLocator.SteamRoot();
        if (root is null) return (null, null);
        var dir = Path.Combine(root, "appcache", "librarycache", appid);
        string? header = null, icon = null;
        if (Directory.Exists(dir))
        {
            foreach (var f in Directory.EnumerateFiles(dir, "*.*", SearchOption.AllDirectories))
            {
                var n = Path.GetFileNameWithoutExtension(f);
                if (n.Equals("header", StringComparison.OrdinalIgnoreCase)) header ??= f;
                else if (n.Length == 40 && n.All(Uri.IsHexDigit)) icon ??= f;
            }
            header ??= Directory.EnumerateFiles(dir, "library_hero.jpg", SearchOption.AllDirectories).FirstOrDefault();
        }
        else
        {
            var flat = Path.Combine(root, "appcache", "librarycache", $"{appid}_header.jpg");
            if (File.Exists(flat)) header = flat;
            var flatIcon = Path.Combine(root, "appcache", "librarycache", $"{appid}_icon.jpg");
            if (File.Exists(flatIcon)) icon = flatIcon;
        }
        return (icon, header);
    }

    private static ImageSource? ExeIcon(InstalledApp app)
    {
        var candidates = new List<(string path, int index)>();
        if (!string.IsNullOrWhiteSpace(app.DisplayIcon))
        {
            var raw = Environment.ExpandEnvironmentVariables(app.DisplayIcon.Trim().Trim('"'));
            int idx = 0;
            var comma = raw.LastIndexOf(',');
            if (comma > 2 && int.TryParse(raw[(comma + 1)..].Trim(), out var i)) { idx = i; raw = raw[..comma].Trim().Trim('"'); }
            candidates.Add((raw, idx));
        }
        if (app.InstallLocation != null && Directory.Exists(app.InstallLocation))
        {
            try
            {
                var exe = Directory.EnumerateFiles(app.InstallLocation, "*.exe", SearchOption.TopDirectoryOnly)
                    .FirstOrDefault(f => !Path.GetFileName(f).StartsWith("unins", StringComparison.OrdinalIgnoreCase));
                if (exe != null) candidates.Add((exe, 0));
            }
            catch (Exception swallowed) { Log.Swallowed(swallowed); }
        }
        var uninst = PathUtil.ExtractExePath(app.UninstallString);
        if (uninst != null && !uninst.Contains("msiexec", StringComparison.OrdinalIgnoreCase)) candidates.Add((uninst, 0));

        // MSI: o Windows guarda o ícone do produto à parte (é o que aparece nas Configurações).
        if (RegUtil.PackGuid(app.ProductCode) is { } packed)
            foreach (var root in new[] { @"HKLM\Software\Classes\Installer\Products", @"HKCU\Software\Microsoft\Installer\Products" })
                if (RegUtil.GetString($@"{root}\{packed}", "ProductIcon") is { Length: > 0 } product) candidates.Add((Environment.ExpandEnvironmentVariables(product), 0));
        if (app.MainExePath != null) candidates.Add((app.MainExePath, 0));

        foreach (var (path, index) in candidates)
            if (AppIcons.FromFile(path, index) is { } icon) return icon;
        return app.InstallLocation != null ? AppIcons.FromFolder(Path.Combine(app.InstallLocation, "x.exe")) : null;
    }
}
