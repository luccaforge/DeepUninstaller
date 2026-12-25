using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DeepUninstaller.Core.Inventory;
using DeepUninstaller.Core.Processes;
using DeepUninstaller.Core.Util;

namespace DeepUninstaller.App;

/// <summary>
/// Ícones de programas, processos e itens de inicialização. Muitos executáveis não têm ícone próprio (ajudantes, serviços, apps da
/// Loja), então tenta, em ordem: o logo do app da Loja, o ícone do .exe, o da janela, o do programa a que ele pertence, o de quem o abriu,
/// o logo do Windows (componentes do sistema) e, por fim, o ícone genérico. Pode ser chamado fora da thread da interface.
/// </summary>
static class AppIcons
{
    private const int Size = 48;
    private static readonly ConcurrentDictionary<string, ImageSource?> Cache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> Interpreters = new(StringComparer.OrdinalIgnoreCase)
        { "java", "javaw", "python", "pythonw", "node", "dotnet", "wscript", "cscript", "mshta", "applicationframehost" };

    // ---------------- Processos ----------------

    /// <summary>Identifica de onde sai o ícone: se não mudou, não precisa procurar de novo.</summary>
    public static string KeyOf(ProcGroup g) => g.IsMerged ? "m|" + string.Join("|", g.Leaves.Take(4).Select(l => l.ExePath ?? l.ExeName)) : $"{g.ExePath ?? g.ExeName}|{g.HasWindow}";

    public static ImageSource ForGroup(ProcGroup g)
    {
        var leaves = g.Leaves.ToList();
        if (g.IsMerged && leaves.All(IsWindowsPart)) return WindowsLogo;   // "Serviços do Windows", "Núcleo do Windows"...
        // O dono da linha primeiro (quem dá o nome a ela), depois os que mais usam memória.
        var ordered = leaves.OrderByDescending(l => l.Name == g.Name).ToList();
        foreach (var l in ordered) if (Own(l) is { } i) return i;
        foreach (var l in ordered) if (l.ExePath != null && !IsWindowsPart(l) && FromFolder(l.ExePath) is { } i) return i;
        foreach (var l in ordered)
        {
            var parent = l.OpenedBy;
            for (int depth = 0; parent != null && depth < 4; depth++, parent = parent.OpenedBy)
            {
                if (IsWindowsPart(parent) || parent.IsSelf) break;
                if (Own(parent) is { } i) return i;
            }
        }
        if (ordered.Any(IsWindowsPart)) return WindowsLogo;
        // Serviço de driver sem ícone (AMD, Intel, Logitech...): usa o de um programa instalado do mesmo fabricante.
        foreach (var l in ordered) if (Brand(l.Company) is { } b && Brands.TryGetValue(b, out var icon)) return icon;
        return Generic;
    }

    private static readonly ConcurrentDictionary<string, ImageSource> Brands = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Guarda o ícone de um programa instalado para representar o fabricante dele.</summary>
    public static void RememberBrand(string? publisher, ImageSource? icon) { if (icon != null && Brand(publisher) is { } b) Brands.TryAdd(b, icon); }

    /// <summary>"Intel(R) Corporation" e "Intel Corporation" são o mesmo: vale a primeira palavra. Da Microsoft não: são programas demais.</summary>
    private static string? Brand(string? company)
    {
        var first = TextNorm.Compact(company?.Split(' ', '(', ',').FirstOrDefault(x => x.Length > 0));
        if (first == "amd") return "advanced";   // Advanced Micro Devices
        return first.Length < 3 || first is "microsoft" or "the" ? null : first;
    }

    /// <summary>O ícone do próprio programa: app da Loja, janela (Java, Python...) ou .exe.</summary>
    private static ImageSource? Own(ProcGroup g)
    {
        var exe = g.ExePath ?? FindSystemExe(g.ExeName);
        var window = g.HasWindow && (exe == null || Interpreters.Contains(Path.GetFileNameWithoutExtension(exe))) ? FromWindow(g.Pids) : null;
        return window ?? FromExe(exe) ?? (g.HasWindow ? FromWindow(g.Pids) : null);
    }

    private static bool IsWindowsPart(ProcGroup g)
    {
        if (g.ExePath == null) return g.Category.Contains("Windows", StringComparison.OrdinalIgnoreCase) || g.Verdict == ProcVerdict.Critical || FindSystemExe(g.ExeName) != null;
        // DriverStore: drivers e serviços da AMD, Intel, Logitech... ficam na pasta do Windows, mas não são dele.
        return PathUtil.IsStrictlyUnder(g.ExePath, KnownDirs.Windows) && !g.ExePath.Contains(@"\DriverStore\", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Processo protegido: o Windows não diz o caminho, mas quase sempre é o de System32.</summary>
    private static string? FindSystemExe(string exeName)
    {
        if (string.IsNullOrWhiteSpace(exeName)) return null;
        var n = exeName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? exeName : exeName + ".exe";
        try { var p = Path.Combine(Environment.SystemDirectory, Path.GetFileName(n)); return File.Exists(p) ? p : null; }
        catch (Exception ex) { Log.Swallowed(ex); return null; }
    }

    // ---------------- Arquivos ----------------

    /// <summary>Logo do pacote (apps da Loja) ou ícone gravado no executável. null = não tem.</summary>
    public static ImageSource? FromExe(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        return Cache.GetOrAdd(path, p => PackageLogo(p) ?? FromFile(p, 0));
    }

    /// <summary>Como <see cref="FromExe"/>, mas procura também na pasta do programa e nunca devolve vazio.</summary>
    public static ImageSource ForExe(string? path)
    {
        if (FromExe(path) is { } own) return own;
        if (path != null && PathUtil.IsStrictlyUnder(path, KnownDirs.Windows)) return WindowsLogo;
        return (path != null ? FromFolder(path) : null) ?? Generic;
    }

    /// <summary>Ícone de um .exe, .dll, .ico ou imagem. <paramref name="index"/> negativo = número do recurso.</summary>
    public static ImageSource? FromFile(string path, int index)
    {
        try
        {
            if (!File.Exists(path)) return null;
            if (Path.GetExtension(path).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".bmp") return Bitmap(path, 96);
            var icons = new IntPtr[1];
            if (PrivateExtractIcons(path, index, Size, Size, icons, null, 1, 0) is 0 or uint.MaxValue || icons[0] == IntPtr.Zero) return null;
            return FromHandle(icons[0], destroy: true);
        }
        catch (Exception ex) { Log.Swallowed(ex); return null; }
    }

    public static ImageSource? Bitmap(string path, int decodeWidth)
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

    /// <summary>Apps da Loja e do sistema: o ícone de verdade é o logo citado no AppxManifest.xml, não o do .exe.</summary>
    private static ImageSource? PackageLogo(string exe)
    {
        if (!exe.Contains(@"\WindowsApps\", StringComparison.OrdinalIgnoreCase) && !exe.Contains(@"\SystemApps\", StringComparison.OrdinalIgnoreCase)
            && !exe.Contains(@"\XboxGames\", StringComparison.OrdinalIgnoreCase)) return null;
        try
        {
            var dir = Path.GetDirectoryName(exe);
            for (int i = 0; i < 6 && dir is { Length: > 3 }; i++, dir = Path.GetDirectoryName(dir))
            {
                var manifest = Path.Combine(dir, "AppxManifest.xml");
                if (!File.Exists(manifest)) continue;
                var logo = StoreInventory.LogoFile(dir, StoreInventory.ReadManifest(manifest)?.Logo);
                return logo != null ? Bitmap(logo, 96) : null;
            }
        }
        catch (Exception ex) { Log.Swallowed(ex); }
        return null;
    }

    /// <summary>
    /// Ajudante sem ícone (crashpad_handler.exe, serviço de atualização...): usa o do executável principal da pasta do programa,
    /// subindo até a raiz dele ("Program Files\Nome").
    /// </summary>
    public static ImageSource? FromFolder(string exe) => Cache.GetOrAdd("dir|" + Path.GetDirectoryName(exe), _ =>
    {
        try
        {
            var dir = Path.GetDirectoryName(exe);
            for (int i = 0; i < 5 && dir is { Length: > 3 } && !IsContainer(dir); i++, dir = Path.GetDirectoryName(dir))
            {
                var name = Path.GetFileName(dir);
                var candidates = PathUtil.Files(dir, "*.exe").Where(f => !f.Equals(exe, StringComparison.OrdinalIgnoreCase))
                    .OrderBy(f => Path.GetFileName(f).StartsWith("unins", StringComparison.OrdinalIgnoreCase))
                    .ThenByDescending(f => TextNorm.Compact(Path.GetFileNameWithoutExtension(f)) == TextNorm.Compact(name))
                    .ThenByDescending(f => new FileInfo(f).Length).Take(6);
                foreach (var c in candidates) if (FromExe(c) is { } icon) return icon;
                foreach (var ico in PathUtil.Files(dir, "*.ico").Take(2)) if (FromFile(ico, 0) is { } icon) return icon;
            }
        }
        catch (Exception ex) { Log.Swallowed(ex); }
        return null;
    });

    /// <summary>Pastas que guardam programas de vários donos: não dá para emprestar ícone de um vizinho.</summary>
    private static bool IsContainer(string dir)
    {
        var d = dir.TrimEnd('\\');
        if (PathUtil.IsUnderOrEqual(d, KnownDirs.Windows)) return true;
        return new[] { KnownDirs.ProgramFiles, KnownDirs.ProgramFilesX86, KnownDirs.CommonFiles, KnownDirs.CommonFilesX86, KnownDirs.ProgramData, KnownDirs.Local,
                KnownDirs.LocalLow, KnownDirs.Roaming, KnownDirs.LocalPrograms, KnownDirs.UserProfile, KnownDirs.Desktop, KnownDirs.Downloads, KnownDirs.Documents,
                KnownDirs.Temp, KnownDirs.PublicDesktop }.Any(c => d.Equals(c.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            || Path.GetFileName(d).ToLowerInvariant() is "windowsapps" or "xboxgames" or "common" or "steamapps" or "packages" or "microsoft";
    }

    // ---------------- Janela ----------------

    private static ImageSource? FromWindow(IEnumerable<int> pids)
    {
        foreach (var pid in pids.Take(12))
        {
            try
            {
                using var p = Process.GetProcessById(pid);
                var hwnd = p.MainWindowHandle;
                if (hwnd == IntPtr.Zero) continue;
                foreach (var kind in new[] { 1, 2, 0 })   // ICON_BIG, ICON_SMALL2, ICON_SMALL
                    if (SendMessageTimeout(hwnd, 0x7F, kind, 0, 2, 200, out var h) != IntPtr.Zero && h != IntPtr.Zero) return FromHandle(h, destroy: false);
                var cls = GetClassLongPtr(hwnd, -14);     // GCLP_HICON
                if (cls != IntPtr.Zero) return FromHandle(cls, destroy: false);
            }
            catch (Exception ex) { Log.Swallowed(ex); }
        }
        return null;
    }

    private static ImageSource? FromHandle(IntPtr h, bool destroy)
    {
        try
        {
            var src = Imaging.CreateBitmapSourceFromHIcon(h, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            src.Freeze();
            return src;
        }
        catch (Exception ex) { Log.Swallowed(ex); return null; }
        finally { if (destroy) DestroyIcon(h); }
    }

    // ---------------- Padrões ----------------

    /// <summary>As quatro janelas do Windows, para componentes do próprio sistema.</summary>
    public static readonly ImageSource WindowsLogo = Drawing("#38BDF8", "M2,2 H11 V11 H2 Z M13,2 H22 V11 H13 Z M2,13 H11 V22 H2 Z M13,13 H22 V22 H13 Z");

    /// <summary>Programa sem nenhum ícone: uma janelinha neutra.</summary>
    public static readonly ImageSource Generic = Drawing("#94A3B8", "F0 M4,3 H20 A2,2 0 0 1 22,5 V19 A2,2 0 0 1 20,21 H4 A2,2 0 0 1 2,19 V5 A2,2 0 0 1 4,3 Z M4,8 V19 H20 V8 Z");

    private static ImageSource Drawing(string color, string path)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
        var group = new DrawingGroup();
        group.Children.Add(new GeometryDrawing(Brushes.Transparent, null, new RectangleGeometry(new Rect(0, 0, 24, 24))));   // mantém a margem
        group.Children.Add(new GeometryDrawing(brush, null, Geometry.Parse(path)));
        var img = new DrawingImage(group);
        img.Freeze();
        return img;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint PrivateExtractIcons(string file, int index, int cx, int cy, IntPtr[] icons, uint[]? ids, uint count, uint flags);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr h);
    [DllImport("user32.dll")] private static extern IntPtr SendMessageTimeout(IntPtr hwnd, uint msg, nint w, nint l, uint flags, uint timeout, out IntPtr result);
    [DllImport("user32.dll", EntryPoint = "GetClassLongPtrW")] private static extern IntPtr GetClassLongPtr(IntPtr hwnd, int index);
}
