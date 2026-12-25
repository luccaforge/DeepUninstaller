using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace DeepUninstaller.Core.Util;

public static class Format
{
    public static string Bytes(long b)
    {
        string[] u = { "B", "KB", "MB", "GB", "TB" };
        double v = b; int i = 0;
        while (v >= 1024 && i < u.Length - 1) { v /= 1024; i++; }
        return $"{v.ToString(i == 0 ? "0" : "0.0", L.Culture)} {u[i]}";
    }
}

public static partial class TextNorm
{
    /// <summary>Minúsculas, sem acento, só [a-z0-9].</summary>
    public static string Compact(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "";
        var d = s.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(d.Length);
        foreach (var ch in d)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark) continue;
            var c = char.ToLowerInvariant(ch);
            if (c is >= 'a' and <= 'z' or >= '0' and <= '9') sb.Append(c);
        }
        return sb.ToString();
    }

    [GeneratedRegex(@"\([^)]*\)|\[[^\]]*\]")]
    private static partial Regex ParenRx();

    [GeneratedRegex(@"\b(v(ersion|ers[aã]o)?\s*)?\d+([.,_]\d+)+[a-z]?\b|\b(x64|x86|64[- ]?bits?|32[- ]?bits?|amd64|arm64|win64|win32)\b", RegexOptions.IgnoreCase)]
    private static partial Regex VersionRx();

    [GeneratedRegex(@"[,\.]?\s*\b(inc|llc|ltd|limited|corp|corporation|gmbh|s\.?a|co|company|incorporated|ab|oy|bv|pty|srl|s\.?r\.?o)\b\.?", RegexOptions.IgnoreCase)]
    private static partial Regex CorpRx();

    public static IEnumerable<string> NameVariants(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) yield break;
        var full = Compact(name);
        if (full.Length > 0) yield return full;
        var stripped = Compact(VersionRx().Replace(ParenRx().Replace(name, " "), " "));
        if (stripped.Length > 0 && stripped != full) yield return stripped;
        // "Programa - Algo" -> "Programa"
        var dash = name.IndexOf(" - ", StringComparison.Ordinal);
        if (dash > 3)
        {
            var head = Compact(VersionRx().Replace(name[..dash], " "));
            if (head.Length >= 5) yield return head;
        }
    }

    /// <summary>Palavras do nome, sem versão nem parênteses, normalizadas.</summary>
    public static IEnumerable<string> Words(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) yield break;
        var clean = VersionRx().Replace(ParenRx().Replace(name, " "), " ");
        foreach (var w in Regex.Split(clean, @"[^\p{L}\p{N}]+"))
        {
            var c = Compact(w);
            if (c.Length > 0) yield return c;
        }
    }

    public static IEnumerable<string> PublisherVariants(string? publisher)
    {
        if (string.IsNullOrWhiteSpace(publisher)) yield break;
        var full = Compact(publisher);
        if (full.Length >= 3) yield return full;
        var stripped = Compact(CorpRx().Replace(publisher, " "));
        if (stripped.Length >= 3 && stripped != full) yield return stripped;
    }
}

public static class PathUtil
{
    public static string? Normalize(string? p)
    {
        if (string.IsNullOrWhiteSpace(p)) return null;
        try
        {
            var s = UserContext.ExpandForUser(p.Trim().Trim('"').Trim()).Replace('/', '\\');
            if (s.Length < 2 || !(Path.IsPathFullyQualified(s))) return null;
            s = Path.GetFullPath(s);
            if (s.Length > 3) s = s.TrimEnd('\\');
            return s;
        }
        catch { return null; }
    }

    public static bool IsUnderOrEqual(string path, string root) =>
        path.Equals(root, StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith(root.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);

    public static bool IsStrictlyUnder(string path, string root) =>
        path.StartsWith(root.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);

    /// <summary>Extrai o caminho do executável de uma linha de comando ou de um DisplayIcon ("x.exe,0").</summary>
    public static string? ExtractExePath(string? cmd)
    {
        if (string.IsNullOrWhiteSpace(cmd)) return null;
        cmd = UserContext.ExpandForUser(cmd.Trim());
        string candidate;
        if (cmd.StartsWith('"'))
        {
            var end = cmd.IndexOf('"', 1);
            candidate = end > 1 ? cmd[1..end] : cmd.Trim('"');
        }
        else
        {
            var idx = cmd.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
            candidate = idx > 0 ? cmd[..(idx + 4)] : cmd;
            var comma = candidate.LastIndexOf(',');
            if (comma > 2 && idx < 0) candidate = candidate[..comma];
        }
        var c2 = candidate.LastIndexOf(',');
        if (c2 > 2 && int.TryParse(candidate[(c2 + 1)..].Trim(), out _)) candidate = candidate[..c2];
        return Normalize(candidate);
    }

    public static (string file, string args) SplitCommand(string cmd)
    {
        cmd = UserContext.ExpandForUser(cmd.Trim());
        if (cmd.StartsWith('"'))
        {
            var end = cmd.IndexOf('"', 1);
            if (end > 1) return (cmd[1..end], cmd[(end + 1)..].Trim());
        }
        var idx = cmd.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        if (idx > 0) return (cmd[..(idx + 4)], cmd[(idx + 4)..].Trim());
        var sp = cmd.IndexOf(' ');
        return sp > 0 ? (cmd[..sp], cmd[(sp + 1)..].Trim()) : (cmd, "");
    }

    public static readonly EnumerationOptions Shallow = new()
    {
        IgnoreInaccessible = true, RecurseSubdirectories = false,
        AttributesToSkip = FileAttributes.ReparsePoint
    };

    public static readonly EnumerationOptions Deep = new()
    {
        IgnoreInaccessible = true, RecurseSubdirectories = true,
        AttributesToSkip = FileAttributes.ReparsePoint
    };

    public static IEnumerable<string> Dirs(string dir)
    {
        try { return Directory.EnumerateDirectories(dir, "*", Shallow).ToList(); }
        catch { return Array.Empty<string>(); }
    }

    public static IEnumerable<string> Files(string dir, string pattern = "*")
    {
        try { return Directory.EnumerateFiles(dir, pattern, Shallow).ToList(); }
        catch { return Array.Empty<string>(); }
    }

    public static int EntryCount(string dir)
    {
        try { return Directory.EnumerateFileSystemEntries(dir, "*", new EnumerationOptions { IgnoreInaccessible = true }).Count(); }
        catch { return -1; }
    }

    public static long Size(string path)
    {
        try
        {
            if (File.Exists(path)) return new FileInfo(path).Length;
            if (!Directory.Exists(path)) return 0;
            long total = 0;
            foreach (var f in new DirectoryInfo(path).EnumerateFiles("*", Deep))
            {
                try { total += f.Length; } catch (Exception swallowed) { Log.Swallowed(swallowed); }
            }
            return total;
        }
        catch { return 0; }
    }

    public static bool IsReparsePoint(string path)
    {
        try { return File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint); }
        catch { return false; }
    }

    /// <summary>Verifica se um texto (valor do registro, linha de comando, XML) referencia uma das pastas.</summary>
    public static bool References(string? data, IEnumerable<string> dirs)
    {
        if (string.IsNullOrEmpty(data)) return false;
        var text = UserContext.ExpandForUser(data).Replace('/', '\\');
        foreach (var dir in dirs)
        {
            if (dir.Length < 4) continue;
            int idx = 0;
            while ((idx = text.IndexOf(dir, idx, StringComparison.OrdinalIgnoreCase)) >= 0)
            {
                var after = idx + dir.Length;
                if (after == text.Length || "\\\" ,;|<".Contains(text[after])) return true;
                idx = after;
            }
        }
        return false;
    }

    public static string Leaf(string path)
    {
        var t = path.TrimEnd('\\');
        var i = t.LastIndexOf('\\');
        return i >= 0 ? t[(i + 1)..] : t;
    }
}

public static class RegUtil
{
    public static (RegistryHive hive, string sub)? Split(string full)
    {
        var i = full.IndexOf('\\');
        var root = i < 0 ? full : full[..i];
        var sub = i < 0 ? "" : full[(i + 1)..];
        RegistryHive? h = root.ToUpperInvariant() switch
        {
            "HKLM" or "HKEY_LOCAL_MACHINE" => RegistryHive.LocalMachine,
            "HKCU" or "HKEY_CURRENT_USER" => RegistryHive.CurrentUser,
            "HKCR" or "HKEY_CLASSES_ROOT" => RegistryHive.ClassesRoot,
            "HKU" or "HKEY_USERS" => RegistryHive.Users,
            _ => null
        };
        if (h is null) return null;
        // Elevado com a senha de outra conta: o HKCU "de verdade" é o do usuário da sessão (HKU\SID).
        if (h == RegistryHive.CurrentUser && UserContext.Current is { IsOtherUser: true } u)
            return (RegistryHive.Users, sub.Length == 0 ? u.Sid : u.Sid + "\\" + sub);
        return (h.Value, sub);
    }

    /// <summary>Caminho para ferramentas externas (reg.exe): troca HKCU pelo HKU\SID do usuário da sessão quando necessário.</summary>
    public static string ToNative(string full)
    {
        var s = Split(full);
        if (s is null) return full;
        var root = s.Value.hive switch
        {
            RegistryHive.LocalMachine => "HKLM", RegistryHive.CurrentUser => "HKCU", RegistryHive.ClassesRoot => "HKCR",
            RegistryHive.Users => "HKU", _ => full[..Math.Max(0, full.IndexOf('\\'))]
        };
        return s.Value.sub.Length == 0 ? root : root + "\\" + s.Value.sub;
    }

    // As raízes (HKLM, HKCU...) são abertas uma vez só e reaproveitadas: abrir uma nova a cada leitura
    // vazava milhares de handles por varredura e deixava tudo lento.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<RegistryHive, RegistryKey> BaseKeys = new();
    private static RegistryKey Base(RegistryHive h) => BaseKeys.GetOrAdd(h, x => RegistryKey.OpenBaseKey(x, RegistryView.Registry64));

    public static RegistryKey? Open(string full, bool writable = false)
    {
        try
        {
            var s = Split(full);
            if (s is null) return null;
            // A raiz em si é devolvida como uma nova cópia para que o chamador possa fazer Dispose sem afetar o cache.
            if (s.Value.sub.Length == 0) return RegistryKey.OpenBaseKey(s.Value.hive, RegistryView.Registry64);
            return Base(s.Value.hive).OpenSubKey(s.Value.sub, writable);
        }
        catch (Exception ex) { Log.Swallowed(ex); return null; }
    }

    /// <summary>Abre (ou cria) a chave para escrita.</summary>
    public static RegistryKey? Create(string full)
    {
        var s = Split(full);
        if (s is null) return null;
        return Base(s.Value.hive).CreateSubKey(s.Value.sub, true);
    }

    public static bool Exists(string full)
    {
        using var k = Open(full);
        return k != null;
    }

    public static string[] SubKeys(string full)
    {
        try { using var k = Open(full); return k?.GetSubKeyNames() ?? Array.Empty<string>(); }
        catch { return Array.Empty<string>(); }
    }

    public static string? GetString(RegistryKey? k, string? name)
    {
        try { return k?.GetValue(name)?.ToString(); } catch { return null; }
    }

    public static string? GetString(string full, string? name)
    {
        using var k = Open(full);
        return GetString(k, name);
    }

    public static string Combine(string a, string b) => a.TrimEnd('\\') + "\\" + b;

    public static string Parent(string full)
    {
        var i = full.TrimEnd('\\').LastIndexOf('\\');
        return i > 0 ? full[..i] : full;
    }

    /// <summary>GUID do MSI no formato "empacotado" usado em Installer\Products.</summary>
    public static string? PackGuid(string? guid)
    {
        if (string.IsNullOrWhiteSpace(guid)) return null;
        var g = guid.Trim('{', '}').Replace("-", "");
        if (g.Length != 32) return null;
        static string Rev(string s) => new(s.Reverse().ToArray());
        var sb = new StringBuilder();
        sb.Append(Rev(g[..8])).Append(Rev(g[8..12])).Append(Rev(g[12..16]));
        for (int i = 16; i < 32; i += 2) sb.Append(g[i + 1]).Append(g[i]);
        return sb.ToString().ToUpperInvariant();
    }
}

public static class ProcUtil
{
    public static (int exit, string output) Run(string file, string args, int timeoutMs = 60000)
    {
        try
        {
            var psi = new ProcessStartInfo(file, args)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
                // reg.exe, sc.exe e schtasks.exe escrevem no codepage OEM (850 no Brasil): sem isto os acentos saem quebrados.
                StandardOutputEncoding = OemEncoding, StandardErrorEncoding = OemEncoding,
            };
            using var p = Process.Start(psi)!;
            var outTask = p.StandardOutput.ReadToEndAsync();
            var errTask = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(timeoutMs)) { try { p.Kill(true); } catch (Exception swallowed) { Log.Swallowed(swallowed); } return (-1, "timeout"); }
            return (p.ExitCode, outTask.Result + errTask.Result);
        }
        catch (Exception ex) { return (-1, ex.Message); }
    }

    private static readonly Lazy<Encoding> Oem = new(() =>
    {
        try
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            // O codepage do console vem do idioma do SISTEMA, não do formato regional do usuário (podem ser diferentes).
            return Encoding.GetEncoding((int)GetOEMCP());
        }
        catch { return Encoding.UTF8; }
    });

    [DllImport("kernel32.dll")] private static extern uint GetOEMCP();
    public static Encoding OemEncoding => Oem.Value;

    public static bool IsRunning(params string[] names) =>
        names.Any(n => { try { return Process.GetProcessesByName(n).Length > 0; } catch { return false; } });
}

public static class KnownDirs
{
    [DllImport("shell32.dll")]
    private static extern int SHGetKnownFolderPath([MarshalAs(UnmanagedType.LPStruct)] Guid rfid, uint flags, IntPtr token, out IntPtr path);

    private static string? Known(Guid id)
    {
        try
        {
            if (SHGetKnownFolderPath(id, 0, IntPtr.Zero, out var p) != 0) return null;
            var s = Marshal.PtrToStringUni(p);
            Marshal.FreeCoTaskMem(p);
            return s;
        }
        catch { return null; }
    }

    private static string F(Environment.SpecialFolder f) => Environment.GetFolderPath(f);

    // Pastas do USUÁRIO: quando o processo foi elevado com a senha de outra conta, vêm do perfil de quem está
    // na sessão (UserContext), e não do administrador.
    private static string U(string shellValue, Func<string> fallback) =>
        UserContext.IsOtherUser ? (UserContext.ShellFolder(shellValue) ?? fallback()) : fallback();
    private static string Profile => UserContext.Current is { IsOtherUser: true } u ? u.ProfilePath : F(Environment.SpecialFolder.UserProfile);

    public static string UserProfile => Profile;
    public static string Roaming => U("AppData", () => UserContext.IsOtherUser ? Path.Combine(Profile, "AppData", "Roaming") : F(Environment.SpecialFolder.ApplicationData));
    public static string Local => U("Local AppData", () => UserContext.IsOtherUser ? Path.Combine(Profile, "AppData", "Local") : F(Environment.SpecialFolder.LocalApplicationData));
    public static string LocalLow => UserContext.IsOtherUser ? Path.Combine(Profile, "AppData", "LocalLow")
        : Known(new Guid("A520A1A4-1780-4FF6-BD18-167343C5AF16")) ?? Path.Combine(UserProfile, "AppData", "LocalLow");
    public static string SavedGames => U("{4C5C32FF-BB9D-43B0-B5B4-2D72E54EAAA4}", () => UserContext.IsOtherUser ? Path.Combine(Profile, "Saved Games")
        : Known(new Guid("4C5C32FF-BB9D-43b0-B5B4-2D72E54EAAA4")) ?? Path.Combine(UserProfile, "Saved Games"));
    public static string Downloads => U("{374DE290-123F-4565-9164-39C4925E467B}", () => UserContext.IsOtherUser ? Path.Combine(Profile, "Downloads")
        : Known(new Guid("374DE290-123F-4565-9164-39C4925E467B")) ?? Path.Combine(UserProfile, "Downloads"));
    public static string Documents => U("Personal", () => UserContext.IsOtherUser ? Path.Combine(Profile, "Documents") : F(Environment.SpecialFolder.MyDocuments));
    public static string Pictures => U("My Pictures", () => UserContext.IsOtherUser ? Path.Combine(Profile, "Pictures") : F(Environment.SpecialFolder.MyPictures));
    public static string Music => U("My Music", () => UserContext.IsOtherUser ? Path.Combine(Profile, "Music") : F(Environment.SpecialFolder.MyMusic));
    public static string Videos => U("My Video", () => UserContext.IsOtherUser ? Path.Combine(Profile, "Videos") : F(Environment.SpecialFolder.MyVideos));
    public static string? OneDrive => UserContext.IsOtherUser ? UserContext.UserEnvironment("OneDrive") : Environment.GetEnvironmentVariable("OneDrive");
    public static string Startup => U("Startup", () => UserContext.IsOtherUser ? Path.Combine(Roaming, @"Microsoft\Windows\Start Menu\Programs\Startup") : F(Environment.SpecialFolder.Startup));
    public static string ProgramData => F(Environment.SpecialFolder.CommonApplicationData);
    public static string ProgramFiles => Environment.GetEnvironmentVariable("ProgramW6432") ?? F(Environment.SpecialFolder.ProgramFiles);
    public static string ProgramFilesX86 => F(Environment.SpecialFolder.ProgramFilesX86);
    public static string CommonFiles => Path.Combine(ProgramFiles, "Common Files");
    public static string CommonFilesX86 => Path.Combine(ProgramFilesX86, "Common Files");
    public static string Windows => F(Environment.SpecialFolder.Windows);
    public static string Desktop => U("Desktop", () => UserContext.IsOtherUser ? Path.Combine(Profile, "Desktop") : F(Environment.SpecialFolder.DesktopDirectory));
    public static string PublicDesktop => F(Environment.SpecialFolder.CommonDesktopDirectory);
    public static string PublicDocuments => F(Environment.SpecialFolder.CommonDocuments);
    public static string StartMenuPrograms => U("Programs", () => UserContext.IsOtherUser ? Path.Combine(Roaming, @"Microsoft\Windows\Start Menu\Programs") : F(Environment.SpecialFolder.Programs));
    public static string CommonStartMenuPrograms => F(Environment.SpecialFolder.CommonPrograms);
    public static string Temp => (UserContext.IsOtherUser ? UserContext.UserEnvironment("TEMP") ?? Path.Combine(Local, "Temp") : Path.GetTempPath()).TrimEnd('\\');
    public static string LocalPrograms => Path.Combine(Local, "Programs");
    public static string TasksDir => Path.Combine(Windows, "System32", "Tasks");
    public static string UsersRoot => Path.GetDirectoryName(UserProfile) ?? @"C:\Users";
    public static string TaskbarPins => Path.Combine(Roaming, @"Microsoft\Internet Explorer\Quick Launch\User Pinned");

    private static string? _dataRoot;
    private static string? _dataRootOverride;

    /// <summary>ProgramData\DeepUninstaller (criada uma vez só, no primeiro acesso).</summary>
    public static string DataRoot
    {
        get
        {
            if (_dataRootOverride != null) return _dataRootOverride;
            if (_dataRoot != null) return _dataRoot;
            var d = Path.Combine(ProgramData, "DeepUninstaller");
            Directory.CreateDirectory(d);
            return _dataRoot = d;
        }
    }

    /// <summary>Só para testes: grava quarentena/configurações numa pasta temporária.</summary>
    internal static void OverrideDataRoot(string? dir) { if (dir != null) Directory.CreateDirectory(dir); _dataRootOverride = dir; }

    /// <summary>Cria a subpasta uma vez por caminho (em vez de chamar CreateDirectory a cada acesso).</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> Ensured = new(StringComparer.OrdinalIgnoreCase);
    public static string Ensure(string dir)
    {
        if (!Ensured.ContainsKey(dir) || !Directory.Exists(dir)) { Directory.CreateDirectory(dir); Ensured[dir] = true; }
        return dir;
    }
}

public static class Native
{
    private const int MOVEFILE_DELAY_UNTIL_REBOOT = 0x4;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool MoveFileEx(string existing, string? newName, int flags);

    /// <summary>Agenda a exclusão de um arquivo ou pasta (recursivo) na próxima reinicialização.</summary>
    public static int ScheduleDeleteOnReboot(string path)
    {
        int n = 0;
        try
        {
            if (Directory.Exists(path) && !PathUtil.IsReparsePoint(path))
            {
                foreach (var f in Directory.EnumerateFiles(path, "*", PathUtil.Deep))
                    if (MoveFileEx(f, null, MOVEFILE_DELAY_UNTIL_REBOOT)) n++;
                var dirs = Directory.EnumerateDirectories(path, "*", PathUtil.Deep).OrderByDescending(d => d.Length);
                foreach (var d in dirs) if (MoveFileEx(d, null, MOVEFILE_DELAY_UNTIL_REBOOT)) n++;
            }
            if (MoveFileEx(path, null, MOVEFILE_DELAY_UNTIL_REBOOT)) n++;
        }
        catch (Exception swallowed) { Log.Swallowed(swallowed); }
        return n;
    }
}
