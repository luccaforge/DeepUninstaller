using System.Xml.Linq;
using DeepUninstaller.Core.Inventory;
using DeepUninstaller.Core.Util;
using Microsoft.Win32;

namespace DeepUninstaller.Core.Processes;

public enum StartupKind { Registry, Folder, Task, StoreApp }

/// <summary>Algo que abre sozinho quando você entra no Windows.</summary>
public sealed class StartupItem
{
    public required StartupKind Kind { get; init; }
    public required string Name { get; init; }
    public string? ExePath { get; init; }
    public string? Command { get; init; }
    /// <summary>De onde vem, em português (registro do usuário, pasta Inicializar, tarefa agendada...).</summary>
    public required string Where { get; init; }
    /// <summary>Chave StartupApproved, caminho da tarefa ou chave do app da Loja.</summary>
    public required string Target { get; init; }
    public string? Publisher { get; init; }
    public bool Enabled { get; set; }
    /// <summary>O arquivo que deveria abrir não existe mais.</summary>
    public bool Broken { get; init; }
}

/// <summary>
/// Lista e liga/desliga o que inicia com o Windows, do mesmo jeito que o Gerenciador de Tarefas (StartupApproved): nada é apagado,
/// então dá para religar quando quiser.
/// </summary>
public static class StartupManager
{
    private const string AppDataKey = @"HKCU\Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\SystemAppData";

    public static List<StartupItem> List()
    {
        var list = new List<StartupItem>();
        foreach (var s in ProcessBlocker.ReadStartupSources())
        {
            var exe = PathUtil.Normalize(s.Exe);
            list.Add(new StartupItem
            {
                Kind = s.ApprovedKey.EndsWith("StartupFolder", StringComparison.OrdinalIgnoreCase) ? StartupKind.Folder : StartupKind.Registry,
                Name = s.Name, ExePath = exe, Command = s.Args is { Length: > 0 } ? $"{exe ?? s.Exe} {s.Args}" : exe ?? s.Exe, Where = s.Where,
                Target = s.ApprovedKey, Publisher = Company(exe), Enabled = !s.Disabled, Broken = exe != null && !File.Exists(exe),
            });
        }
        list.AddRange(LogonTasks());
        list.AddRange(StoreTasks());
        return list.OrderBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    private static string? Company(string? exe) => exe != null && File.Exists(exe) ? ExeInfo.Read(exe).Company : null;

    /// <summary>Tarefas que rodam ao entrar no Windows (fora as do próprio Windows).</summary>
    private static List<StartupItem> LogonTasks()
    {
        var list = new List<StartupItem>();
        IEnumerable<string> files;
        try { files = Directory.EnumerateFiles(KnownDirs.TasksDir, "*", PathUtil.Deep).ToList(); } catch { return list; }
        foreach (var f in files)
        {
            if (f.Contains(@"\Tasks\Microsoft\", StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                var doc = XDocument.Load(f);
                var ns = doc.Root?.Name.Namespace ?? XNamespace.None;
                if (!doc.Descendants(ns + "LogonTrigger").Any(t => t.Element(ns + "Enabled")?.Value.Trim() != "false")) continue;
                var cmd = doc.Descendants(ns + "Command").FirstOrDefault();
                if (cmd is null) continue;
                var exe = PathUtil.ExtractExePath(cmd.Value);
                var args = cmd.Parent?.Element(ns + "Arguments")?.Value;
                var path = "\\" + f[KnownDirs.TasksDir.Length..].TrimStart('\\');
                list.Add(new StartupItem
                {
                    Kind = StartupKind.Task, Name = Path.GetFileName(f), ExePath = exe, Command = $"{exe ?? cmd.Value} {args}".Trim(), Where = L.T("tarefa agendada ao entrar"),
                    Target = path, Publisher = Company(exe), Enabled = doc.Root?.Element(ns + "Settings")?.Element(ns + "Enabled")?.Value.Trim() != "false",
                    Broken = exe != null && !File.Exists(exe),
                });
            }
            catch (Exception ex) { Log.Swallowed(ex); }
        }
        return list;
    }

    /// <summary>Apps da Loja que pedem para iniciar com o Windows. State: 0/1 = desligado, 2 = ligado, 3/4 = decidido por política.</summary>
    private static List<StartupItem> StoreTasks()
    {
        var list = new List<StartupItem>();
        Dictionary<string, Models.InstalledApp>? apps = null;
        foreach (var family in RegUtil.SubKeys(AppDataKey))
            foreach (var task in RegUtil.SubKeys($@"{AppDataKey}\{family}"))
            {
                var key = $@"{AppDataKey}\{family}\{task}";
                using var k = RegUtil.Open(key);
                if (k?.GetValue("State") is not int state || state is < 0 or > 2) continue;
                apps ??= StoreInventory.Load().ToDictionary(a => a.StoreId!, StringComparer.OrdinalIgnoreCase);
                if (!apps.TryGetValue(family, out var app)) continue;
                list.Add(new StartupItem
                {
                    Kind = StartupKind.StoreApp, Name = app.Name, ExePath = app.MainExePath, Command = family, Where = L.T("app da Microsoft Store"),
                    Target = key, Publisher = app.Publisher, Enabled = state == 2,
                });
            }
        return list;
    }

    /// <summary>Liga ou desliga. Lança exceção com o motivo se não conseguir.</summary>
    public static void SetEnabled(StartupItem item, bool enabled)
    {
        switch (item.Kind)
        {
            case StartupKind.Registry or StartupKind.Folder:
            {
                using var k = RegUtil.Create(item.Target) ?? throw new IOException(L.T("Sem acesso à chave"));
                k.SetValue(item.Name, enabled ? new byte[] { 2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 } : Convert.FromHexString(ProcessBlocker.DisabledStamp()), RegistryValueKind.Binary);
                break;
            }
            case StartupKind.Task:
            {
                var (code, output) = ProcUtil.Run("schtasks.exe", $"/Change /TN \"{item.Target}\" /{(enabled ? "Enable" : "Disable")}", 15000);
                if (code != 0) throw new IOException(output.Trim());
                break;
            }
            case StartupKind.StoreApp:
            {
                using var k = RegUtil.Open(item.Target, writable: true) ?? throw new IOException(L.T("Sem acesso à chave"));
                k.SetValue("State", enabled ? 2 : 1, RegistryValueKind.DWord);
                if (!enabled) k.SetValue("LastDisabledTime", (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds(), RegistryValueKind.DWord);
                break;
            }
        }
        item.Enabled = enabled;
        QuarantineHistory(L.F($"Inicialização {(enabled ? L.T("ligada") : L.T("desligada"))}: {item.Name} ({item.Where})"));
    }

    private static void QuarantineHistory(string line) => Actions.QuarantineManager.History(line);
}
