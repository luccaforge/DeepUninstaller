using DeepUninstaller.Core.Util;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Management;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace DeepUninstaller.Core.Processes;

/// <summary>
/// Lê o estado atual do Windows: processos, memória, janelas, serviços e itens de inicialização.
/// Só LÊ. Mantém a leitura anterior de CPU para calcular o uso em %, então use a mesma instância entre as atualizações.
/// </summary>
public sealed class ProcessCollector
{
    private Dictionary<(int, long), double> _prevCpu = new();
    private long _prevTs;
    private readonly ConcurrentDictionary<string, (string? company, string? desc, string? product)> _versionCache = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, string> _startup = new(StringComparer.OrdinalIgnoreCase);
    private DateTime _startupAt = DateTime.MinValue;

    public ProcessSnapshot Collect()
    {
        if (_prevCpu.Count == 0) { Prime(); Thread.Sleep(700); }   // 1ª leitura: precisa de duas amostras para ter % de CPU

        var wmi = QueryProcessTable();
        var priv = QueryPrivateWorkingSet();
        var windows = EnumerateWindows();
        var (services, svcByPid) = ReadServices();
        if (DateTime.Now - _startupAt > TimeSpan.FromSeconds(60)) { _startup = ReadStartupEntries(); _startupAt = DateTime.Now; }

        var ts = Stopwatch.GetTimestamp();
        double elapsed = _prevTs == 0 ? 1 : (ts - _prevTs) / (double)Stopwatch.Frequency;
        if (elapsed < 0.2) elapsed = 0.2;
        var cpuNow = new Dictionary<(int, long), double>();
        var list = new List<ProcInfo>();

        foreach (var p in Process.GetProcesses())
        {
            try
            {
                if (p.Id == 0) continue;
                var info = new ProcInfo { Pid = p.Id };
                string procName = SafeGet(() => p.ProcessName) ?? "?";
                info.WorkingSet = SafeGet(() => p.WorkingSet64);
                info.SessionId = SafeGet(() => p.SessionId);
                info.StartTime = SafeGet(() => (DateTime?)p.StartTime);
                double cpuSec = SafeGet(() => p.TotalProcessorTime.TotalSeconds);
                info.CpuSeconds = cpuSec;
                var key = (p.Id, info.StartTime?.Ticks ?? 0);
                cpuNow[key] = cpuSec;
                if (_prevCpu.TryGetValue(key, out var before) && cpuSec >= before)
                    info.CpuPercent = Math.Min(100.0 * Environment.ProcessorCount, (cpuSec - before) / elapsed / Environment.ProcessorCount * 100.0);

                if (wmi.TryGetValue(p.Id, out var w)) { info.ParentPid = w.parent; info.ExePath = w.path; info.CommandLine = w.cmd; }
                if (string.IsNullOrEmpty(info.ExePath) && p.Id > 4) info.ExePath = ImagePath(p.Id);   // serviços protegidos não aparecem no WMI
                info.Name = !string.IsNullOrEmpty(info.ExePath) ? Path.GetFileName(info.ExePath)
                          : procName is "System" or "Registry" or "Memory Compression" or "Secure System" ? procName : procName + ".exe";
                if (priv.TryGetValue(p.Id, out var pw)) info.PrivateWs = pw;

                if (windows.TryGetValue(p.Id, out var win))
                {
                    info.HasWindow = true; info.WindowTitle = win.Title; info.IsMinimized = win.Minimized; info.IsForeground = win.Foreground;
                }
                if (svcByPid.TryGetValue(p.Id, out var svcs))
                {
                    info.Services = svcs;
                    if (string.IsNullOrEmpty(info.ExePath)) info.ExePath = ExtractExe(svcs[0].Path);
                }
                if (string.IsNullOrEmpty(info.ExePath)) info.ExePath = null;
                list.Add(info);
            }
            catch (Exception swallowed) { Log.Swallowed(swallowed); }
            finally { p.Dispose(); }
        }
        _prevCpu = cpuNow; _prevTs = ts;

        // Informações do arquivo (fabricante, descrição): só uma vez por executável, e em paralelo.
        var paths = list.Select(p => p.ExePath).Where(x => !string.IsNullOrEmpty(x)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        Parallel.ForEach(paths, new ParallelOptions { MaxDegreeOfParallelism = 4 }, path => _versionCache.GetOrAdd(path!, ReadVersion));
        foreach (var p in list)
        {
            if (p.ExePath != null && _versionCache.TryGetValue(p.ExePath, out var v)) { p.Company = v.company; p.Description = v.desc; p.Product = v.product; }
            if (p.ExePath != null && _startup.TryGetValue(p.ExePath, out var entry)) p.StartupEntry = entry;
        }

        return new ProcessSnapshot { Procs = list, Services = services, Memory = ReadMemory() };
    }

    private void Prime()
    {
        var d = new Dictionary<(int, long), double>();
        foreach (var p in Process.GetProcesses())
        {
            try
            {
                if (p.Id == 0) continue;
                d[(p.Id, SafeGet(() => p.StartTime.Ticks))] = SafeGet(() => p.TotalProcessorTime.TotalSeconds);
            }
            catch (Exception swallowed) { Log.Swallowed(swallowed); }
            finally { p.Dispose(); }
        }
        _prevCpu = d; _prevTs = Stopwatch.GetTimestamp();
    }

    private static T? SafeGet<T>(Func<T> f) { try { return f(); } catch { return default; } }

    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenProcess(int access, bool inherit, int pid);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool QueryFullProcessImageName(IntPtr h, int flags, StringBuilder name, ref int size);

    /// <summary>Caminho do executável direto do Windows (0x1000 = PROCESS_QUERY_LIMITED_INFORMATION funciona até em processos protegidos).</summary>
    private static string? ImagePath(int pid)
    {
        var h = OpenProcess(0x1000, false, pid);
        if (h == IntPtr.Zero) return null;
        try
        {
            var sb = new StringBuilder(1024); int size = sb.Capacity;
            return QueryFullProcessImageName(h, 0, sb, ref size) ? sb.ToString() : null;
        }
        finally { CloseHandle(h); }
    }

    private static (string? company, string? desc, string? product) ReadVersion(string path)
    {
        try
        {
            var v = FileVersionInfo.GetVersionInfo(path);
            static string? Clean(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
            return (Clean(v.CompanyName), Clean(v.FileDescription), Clean(v.ProductName));
        }
        catch { return (null, null, null); }
    }

    // ---------------- WMI ----------------

    private static Dictionary<int, (int parent, string? path, string? cmd)> QueryProcessTable()
    {
        var d = new Dictionary<int, (int, string?, string?)>();
        try
        {
            using var s = new ManagementObjectSearcher("SELECT ProcessId, ParentProcessId, ExecutablePath, CommandLine FROM Win32_Process");
            foreach (ManagementBaseObject o in s.Get())
            {
                try
                {
                    if (o["ProcessId"] is uint pid)
                        d[(int)pid] = (o["ParentProcessId"] is uint pp ? (int)pp : 0, o["ExecutablePath"] as string, o["CommandLine"] as string);
                }
                catch (Exception swallowed) { Log.Swallowed(swallowed); }
                finally { o.Dispose(); }
            }
        }
        catch (Exception swallowed) { Log.Swallowed(swallowed); }
        return d;
    }

    private static Dictionary<int, long> QueryPrivateWorkingSet()
    {
        var d = new Dictionary<int, long>();
        try
        {
            using var s = new ManagementObjectSearcher("SELECT IDProcess, WorkingSetPrivate FROM Win32_PerfRawData_PerfProc_Process");
            foreach (ManagementBaseObject o in s.Get())
            {
                try
                {
                    if (o["IDProcess"] is uint pid && pid != 0 && o["WorkingSetPrivate"] is ulong ws) d[(int)pid] = (long)ws;
                }
                catch (Exception swallowed) { Log.Swallowed(swallowed); }
                finally { o.Dispose(); }
            }
        }
        catch (Exception swallowed) { Log.Swallowed(swallowed); }
        return d;
    }

    private static (List<ServiceInfo>, Dictionary<int, List<ServiceInfo>>) ReadServices()
    {
        var all = new List<ServiceInfo>();
        var byPid = new Dictionary<int, List<ServiceInfo>>();
        try
        {
            using var s = new ManagementObjectSearcher("SELECT Name, DisplayName, ProcessId, StartMode, State, PathName FROM Win32_Service");
            foreach (ManagementBaseObject o in s.Get())
            {
                try
                {
                    var pid = o["ProcessId"] is uint u ? (int)u : 0;
                    if (pid == 0) continue;   // parado: não ocupa RAM, não interessa aqui
                    var svc = new ServiceInfo
                    {
                        Name = o["Name"] as string ?? "", DisplayName = o["DisplayName"] as string ?? "", StartMode = o["StartMode"] as string ?? "",
                        State = o["State"] as string ?? "", Path = o["PathName"] as string, Pid = pid,
                    };
                    svc.DependsOn = ReadServiceDependencies(svc.Name);
                    all.Add(svc);
                    if (!byPid.TryGetValue(pid, out var l)) byPid[pid] = l = new();
                    l.Add(svc);
                }
                catch (Exception swallowed) { Log.Swallowed(swallowed); }
                finally { o.Dispose(); }
            }
        }
        catch (Exception swallowed) { Log.Swallowed(swallowed); }
        return (all, byPid);
    }

    private static List<string> ReadServiceDependencies(string name)
    {
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + name);
            return (k?.GetValue("DependOnService") as string[])?.Where(s => !string.IsNullOrWhiteSpace(s)).ToList() ?? new();
        }
        catch { return new(); }
    }

    // ---------------- Janelas ----------------

    private sealed record WinInfo(string Title, bool Minimized, bool Foreground);

    private delegate bool EnumWindowsProc(IntPtr h, IntPtr l);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc cb, IntPtr l);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr h, uint cmd);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr h, int index);
    [DllImport("user32.dll")] private static extern int GetWindowTextLength(IntPtr h);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr h, StringBuilder sb, int max);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr h, int attr, out int value, int size);

    /// <summary>Janelas que o usuário realmente vê (visíveis, sem dono, não "fantasmas" de apps suspensos).</summary>
    private static Dictionary<int, WinInfo> EnumerateWindows()
    {
        var map = new Dictionary<int, WinInfo>();
        GetWindowThreadProcessId(GetForegroundWindow(), out var fgPid);
        EnumWindows((h, _) =>
        {
            try
            {
                if (!IsWindowVisible(h) || GetWindow(h, 4) != IntPtr.Zero) return true;   // 4 = GW_OWNER
                int ex = GetWindowLong(h, -20);                                           // GWL_EXSTYLE
                if ((ex & 0x80) != 0 && (ex & 0x40000) == 0) return true;                 // janela de ferramenta
                if (DwmGetWindowAttribute(h, 14, out int cloaked, 4) == 0 && cloaked != 0) return true;   // app suspenso
                int len = GetWindowTextLength(h);
                if (len == 0) return true;
                var sb = new StringBuilder(len + 1);
                GetWindowText(h, sb, sb.Capacity);
                var title = sb.ToString();
                if (title == "Program Manager") return true;
                GetWindowThreadProcessId(h, out var pid);
                var win = new WinInfo(title, IsIconic(h), pid == fgPid && h == GetForegroundWindow());
                // Fica com a janela mais relevante do processo: em primeiro plano > aberta > minimizada.
                if (!map.TryGetValue((int)pid, out var old) || Rank(win) > Rank(old)) map[(int)pid] = win;
            }
            catch (Exception swallowed) { Log.Swallowed(swallowed); }
            return true;
        }, IntPtr.Zero);
        return map;
    }

    private static int Rank(WinInfo w) => w.Foreground ? 2 : w.Minimized ? 0 : 1;

    // ---------------- Memória ----------------

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength, dwMemoryLoad;
        public ulong ullTotalPhys, ullAvailPhys, ullTotalPageFile, ullAvailPageFile, ullTotalVirtual, ullAvailVirtual, ullAvailExtendedVirtual;
    }
    [DllImport("kernel32.dll")] private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX m);

    public static MemoryStatus ReadMemory()
    {
        var m = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        return GlobalMemoryStatusEx(ref m) ? new MemoryStatus((long)m.ullTotalPhys, (long)m.ullAvailPhys) : default;
    }

    // ---------------- Inicialização com o Windows ----------------

    private static readonly (RegistryHive hive, string path)[] RunKeys =
    {
        (RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run"),
        (RegistryHive.LocalMachine, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Run"),
        (RegistryHive.CurrentUser, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run"),
    };

    /// <summary>Executável → de onde ele é iniciado sozinho (chave Run ou pasta Inicializar).</summary>
    internal static Dictionary<string, string> ReadStartupEntries()
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (hive, path) in RunKeys)
        {
            try
            {
                using var k = RegUtil.Open((hive == RegistryHive.CurrentUser ? "HKCU\\" : "HKLM\\") + path);
                if (k == null) continue;
                foreach (var name in k.GetValueNames())
                {
                    var exe = ExtractExe(k.GetValue(name) as string);
                    if (exe != null) d.TryAdd(exe, $"{(hive == RegistryHive.CurrentUser ? "Run do usuário" : "Run")}: {name}");
                }
            }
            catch (Exception swallowed) { Log.Swallowed(swallowed); }
        }
        foreach (var folder in new[] { KnownDirs.Startup, Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup) })
        {
            try
            {
                if (!Directory.Exists(folder)) continue;
                foreach (var f in Directory.EnumerateFiles(folder, "*.exe")) d.TryAdd(f, "Pasta Inicializar");
            }
            catch (Exception swallowed) { Log.Swallowed(swallowed); }
        }
        return d;
    }

    internal static string? ExtractExe(string? command)
    {
        if (string.IsNullOrWhiteSpace(command)) return null;
        var s = UserContext.ExpandForUser(command.Trim());
        if (s.StartsWith('"')) { var end = s.IndexOf('"', 1); return end > 1 ? s[1..end] : null; }
        var i = s.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        return i > 0 ? s[..(i + 4)] : null;
    }
}
