using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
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
            var bmp = LoadBitmap(path, 96);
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
                if (header != null) Cover = LoadBitmap(header, 460);
                if (icon != null) Icon = LoadBitmap(icon, 64);
            }
            Icon ??= ExeIcon(App);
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

    private static ImageSource? LoadBitmap(string path, int decodeWidth)
    {
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.UriSource = new Uri(path);
        bmp.DecodePixelWidth = decodeWidth;
        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint ExtractIconEx(string file, int index, IntPtr[]? large, IntPtr[]? small, uint count);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr h);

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

        foreach (var (path, index) in candidates)
        {
            if (!File.Exists(path)) continue;
            var large = new IntPtr[1];
            if (ExtractIconEx(path, index, large, null, 1) == 0 || large[0] == IntPtr.Zero) continue;
            try
            {
                var src = Imaging.CreateBitmapSourceFromHIcon(large[0], Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                src.Freeze();
                return src;
            }
            finally { DestroyIcon(large[0]); }
        }
        return null;
    }
}
