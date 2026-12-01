using System.Text.Json;
using System.Text.Json.Nodes;
using System.ServiceProcess;
using DeepUninstaller.Core.Models;
using DeepUninstaller.Core.Util;
using Microsoft.Win32;

namespace DeepUninstaller.Core.Actions;

public enum ItemStatus { Pending, Done, Failed, Restored, Simulated }

public sealed class QuarantineItem
{
    public FindingKind Kind { get; set; }
    public FindingCategory Category { get; set; }
    public string OriginalPath { get; set; } = "";
    public string? ValueName { get; set; }
    public string? StoredPath { get; set; }
    public RegistryValueKind RegKind { get; set; }
    public string? Data { get; set; }
    public long Size { get; set; }
    public ItemStatus Status { get; set; }
    public string? Error { get; set; }

    public string KindLabel => Labels.Of(Kind);
    public string DisplayPath => ValueName != null ? $"{OriginalPath}  →  {ValueName}" : OriginalPath;
    public string StatusLabel => Status switch
    {
        ItemStatus.Done => "Na quarentena",
        ItemStatus.Failed => "Falhou",
        ItemStatus.Restored => "Restaurado",
        ItemStatus.Simulated => "Simulado",
        _ => "Pendente"
    };
}

public sealed class QuarantineSession
{
    public string Id { get; set; } = "";
    public string AppName { get; set; } = "";
    public DateTime CreatedUtc { get; set; }
    public bool DryRun { get; set; }
    public bool Restored { get; set; }
    public List<string> VolumeFolders { get; set; } = new();
    public List<QuarantineItem> Items { get; set; } = new();

    [System.Text.Json.Serialization.JsonIgnore] public string Folder { get; set; } = "";
    public long TotalSize => Items.Where(i => i.Status == ItemStatus.Done).Sum(i => i.Size);
    public string CreatedLabel => CreatedUtc.ToLocalTime().ToString("dd/MM/yyyy HH:mm");
    public string SizeLabel => Format.Bytes(TotalSize);
    public int DoneCount => Items.Count(i => i.Status == ItemStatus.Done);
    public int FailedCount => Items.Count(i => i.Status == ItemStatus.Failed);
    public string StateLabel => Restored ? "Restaurada" : $"{DoneCount} na quarentena" + (FailedCount > 0 ? $", {FailedCount} falha(s)" : "");
}

public static class QuarantineManager
{
    public static string Root { get { var d = Path.Combine(KnownDirs.DataRoot, "Quarantine"); Directory.CreateDirectory(d); return d; } }
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private static int Order(FindingKind k) => k switch
    {
        FindingKind.Service => 0, FindingKind.ScheduledTask => 1, FindingKind.LauncherEntry => 2,
        FindingKind.File => 3, FindingKind.Directory => 4, FindingKind.RegistryValue => 5, FindingKind.RegistryKey => 6, _ => 9
    };

    public static QuarantineSession Execute(string appName, IEnumerable<Finding> findings, bool dryRun, IProgress<string>? progress = null)
    {
        var safe = string.Concat(appName.Select(c => Path.GetInvalidFileNameChars().Contains(c) || c == ' ' ? '_' : c));
        if (safe.Length > 40) safe = safe[..40];
        var s = new QuarantineSession { Id = $"{DateTime.Now:yyyyMMdd-HHmmss}_{safe}", AppName = appName, CreatedUtc = DateTime.UtcNow, DryRun = dryRun };
        s.Folder = Path.Combine(Root, s.Id);

        var ordered = findings
            .Where(f => !f.IsBlocked)
            .OrderBy(f => Order(f.Kind))
            .ThenByDescending(f => f.Path.Length) // mais profundos primeiro
            .ToList();

        if (!dryRun) Directory.CreateDirectory(s.Folder);
        int n = 0;
        foreach (var f in ordered)
        {
            var item = new QuarantineItem { Kind = f.Kind, Category = f.Category, OriginalPath = f.Path, ValueName = f.ValueName, Size = f.SizeBytes ?? 0 };
            s.Items.Add(item);
            n++;
            progress?.Report($"[{n}/{ordered.Count}] {f.DisplayPath}");
            if (dryRun) { item.Status = ItemStatus.Simulated; continue; }
            try
            {
                var store = Path.Combine(StoreFolder(s, f.Path), n.ToString("D4"));
                Directory.CreateDirectory(store);
                switch (f.Kind)
                {
                    case FindingKind.Directory:
                        if (!Directory.Exists(f.Path)) throw new IOException("Já não existe");
                        item.StoredPath = Path.Combine(store, PathUtil.Leaf(f.Path));
                        Directory.Move(f.Path, item.StoredPath);
                        break;
                    case FindingKind.File:
                        if (!File.Exists(f.Path)) throw new IOException("Já não existe");
                        item.StoredPath = Path.Combine(store, Path.GetFileName(f.Path));
                        File.Move(f.Path, item.StoredPath);
                        break;
                    case FindingKind.RegistryKey:
                        item.StoredPath = Path.Combine(store, "key.reg");
                        ExportKey(f.Path, item.StoredPath);
                        DeleteKey(f.Path);
                        break;
                    case FindingKind.RegistryValue:
                        BackupAndDeleteValue(f.Path, f.ValueName, item);
                        break;
                    case FindingKind.Service:
                        item.StoredPath = Path.Combine(store, "service.reg");
                        RemoveService(f.Path, item.StoredPath);
                        break;
                    case FindingKind.ScheduledTask:
                        item.StoredPath = Path.Combine(store, "task.xml");
                        File.Copy(KnownDirs.TasksDir + f.Path, item.StoredPath, true);
                        var (code, outp) = ProcUtil.Run("schtasks.exe", $"/delete /tn \"{f.Path}\" /f");
                        if (code != 0) throw new IOException(outp.Trim());
                        break;
                    case FindingKind.LauncherEntry:
                        item.Data = RemoveEpicEntry(f.Path, f.ValueName!);
                        break;
                }
                item.Status = ItemStatus.Done;
            }
            catch (Exception ex)
            {
                item.Status = ItemStatus.Failed;
                item.Error = ex is UnauthorizedAccessException or IOException ? FriendlyIo(ex) : ex.Message;
            }
        }
        if (!dryRun) SaveManifest(s);
        return s;
    }

    private static string FriendlyIo(Exception ex) =>
        ex.HResult is unchecked((int)0x80070020) or unchecked((int)0x80070021) ? "Arquivo em uso por outro programa (feche-o ou agende para a reinicialização)" : ex.Message;

    /// <summary>Guarda na mesma unidade do item, para que mover seja instantâneo mesmo em jogos de 100 GB.</summary>
    private static string StoreFolder(QuarantineSession s, string original)
    {
        var sysRoot = Path.GetPathRoot(Root)!;
        var root = Path.GetPathRoot(original);
        if (root is null || original.StartsWith("HK", StringComparison.OrdinalIgnoreCase) || root.Equals(sysRoot, StringComparison.OrdinalIgnoreCase) || !original.Contains(':'))
            return s.Folder;
        var vol = Path.Combine(root, "DeepUninstaller.Quarantine");
        if (!Directory.Exists(vol))
        {
            var di = Directory.CreateDirectory(vol);
            di.Attributes |= FileAttributes.Hidden;
        }
        var folder = Path.Combine(vol, s.Id);
        if (!s.VolumeFolders.Contains(folder, StringComparer.OrdinalIgnoreCase)) s.VolumeFolders.Add(folder);
        return folder;
    }

    private static void ExportKey(string key, string file)
    {
        var (code, outp) = ProcUtil.Run("reg.exe", $"export \"{key}\" \"{file}\" /y /reg:64");
        if (code != 0) throw new IOException("Falha ao exportar a chave: " + outp.Trim());
    }

    private static void DeleteKey(string key)
    {
        var parent = RegUtil.Parent(key);
        using var pk = RegUtil.Open(parent, writable: true) ?? throw new IOException("Sem acesso à chave pai");
        pk.DeleteSubKeyTree(PathUtil.Leaf(key), throwOnMissingSubKey: false);
    }

    private static void BackupAndDeleteValue(string key, string? name, QuarantineItem item)
    {
        using var k = RegUtil.Open(key, writable: true) ?? throw new IOException("Sem acesso à chave");
        var kind = k.GetValueKind(name);
        var val = k.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        item.RegKind = kind;
        item.Data = val switch
        {
            string[] arr => string.Join('\0', arr),
            byte[] b => Convert.ToBase64String(b),
            null => null,
            _ => Convert.ToString(val, System.Globalization.CultureInfo.InvariantCulture)
        };
        k.DeleteValue(name ?? "", throwOnMissingValue: false);
    }

    private static void RemoveService(string name, string regFile)
    {
        try
        {
            using var sc = new ServiceController(name);
            if (sc.Status != ServiceControllerStatus.Stopped)
            {
                sc.Stop();
                sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(20));
            }
        }
        catch { }
        ExportKey($@"HKLM\SYSTEM\CurrentControlSet\Services\{name}", regFile);
        var (code, outp) = ProcUtil.Run("sc.exe", $"delete \"{name}\"");
        if (code != 0) throw new IOException(outp.Trim());
    }

    private static string RemoveEpicEntry(string datFile, string appName)
    {
        var root = JsonNode.Parse(File.ReadAllText(datFile))!.AsObject();
        var list = root["InstallationList"]!.AsArray();
        var entry = list.FirstOrDefault(e => string.Equals(e?["AppName"]?.GetValue<string>(), appName, StringComparison.OrdinalIgnoreCase))
                    ?? throw new IOException("Entrada não encontrada");
        var json = entry.ToJsonString();
        list.Remove(entry);
        File.WriteAllText(datFile, root.ToJsonString(Json));
        return json;
    }

    private static void SaveManifest(QuarantineSession s)
    {
        Directory.CreateDirectory(s.Folder);
        File.WriteAllText(Path.Combine(s.Folder, "manifest.json"), JsonSerializer.Serialize(s, Json));
    }

    public static List<QuarantineSession> ListSessions()
    {
        var list = new List<QuarantineSession>();
        foreach (var d in PathUtil.Dirs(Root))
        {
            try
            {
                var s = JsonSerializer.Deserialize<QuarantineSession>(File.ReadAllText(Path.Combine(d, "manifest.json")));
                if (s is null) continue;
                s.Folder = d;
                list.Add(s);
            }
            catch { }
        }
        return list.OrderByDescending(s => s.CreatedUtc).ToList();
    }

    /// <summary>Desfaz a sessão (na ordem inversa).</summary>
    public static List<string> Restore(QuarantineSession s, IProgress<string>? progress = null)
    {
        var errors = new List<string>();
        foreach (var item in Enumerable.Reverse(s.Items).Where(i => i.Status == ItemStatus.Done))
        {
            progress?.Report("Restaurando " + item.DisplayPath);
            try
            {
                switch (item.Kind)
                {
                    case FindingKind.Directory:
                        if (Directory.Exists(item.OriginalPath)) throw new IOException("Já existe uma pasta no local original");
                        Directory.CreateDirectory(Path.GetDirectoryName(item.OriginalPath)!);
                        Directory.Move(item.StoredPath!, item.OriginalPath);
                        break;
                    case FindingKind.File:
                        Directory.CreateDirectory(Path.GetDirectoryName(item.OriginalPath)!);
                        File.Move(item.StoredPath!, item.OriginalPath, overwrite: false);
                        break;
                    case FindingKind.RegistryKey:
                    case FindingKind.Service:
                        var (code, outp) = ProcUtil.Run("reg.exe", $"import \"{item.StoredPath}\" /reg:64");
                        if (code != 0) throw new IOException(outp.Trim());
                        break;
                    case FindingKind.RegistryValue:
                        RestoreValue(item);
                        break;
                    case FindingKind.ScheduledTask:
                        var (c2, o2) = ProcUtil.Run("schtasks.exe", $"/create /tn \"{item.OriginalPath}\" /xml \"{item.StoredPath}\" /f");
                        if (c2 != 0) throw new IOException(o2.Trim());
                        break;
                    case FindingKind.LauncherEntry:
                        var root = JsonNode.Parse(File.ReadAllText(item.OriginalPath))!.AsObject();
                        root["InstallationList"]!.AsArray().Add(JsonNode.Parse(item.Data!));
                        File.WriteAllText(item.OriginalPath, root.ToJsonString(Json));
                        break;
                }
                item.Status = ItemStatus.Restored;
            }
            catch (Exception ex) { errors.Add($"{item.DisplayPath}: {ex.Message}"); }
        }
        s.Restored = s.Items.All(i => i.Status != ItemStatus.Done);
        SaveManifest(s);
        if (s.Restored) Purge(s);
        if (s.Items.Any(i => i.Kind == FindingKind.Service && i.Status == ItemStatus.Restored))
            errors.Add("Serviços restaurados voltam a funcionar após reiniciar o computador.");
        return errors;
    }

    private static void RestoreValue(QuarantineItem item)
    {
        using var k = (RegUtil.Open(item.OriginalPath, true) ?? CreateKey(item.OriginalPath)) ?? throw new IOException("Não foi possível abrir a chave");
        object data = item.RegKind switch
        {
            RegistryValueKind.MultiString => (item.Data ?? "").Split('\0'),
            RegistryValueKind.Binary => Convert.FromBase64String(item.Data ?? ""),
            RegistryValueKind.DWord => unchecked((int)long.Parse(item.Data ?? "0")),
            RegistryValueKind.QWord => long.Parse(item.Data ?? "0"),
            _ => item.Data ?? ""
        };
        k.SetValue(item.ValueName ?? "", data, item.RegKind == RegistryValueKind.Unknown ? RegistryValueKind.String : item.RegKind);
    }

    private static RegistryKey? CreateKey(string full)
    {
        var s = RegUtil.Split(full);
        if (s is null) return null;
        return RegistryKey.OpenBaseKey(s.Value.hive, RegistryView.Registry64).CreateSubKey(s.Value.sub, true);
    }

    /// <summary>Apaga de vez os arquivos guardados. Arquivos travados são agendados para a reinicialização.</summary>
    public static int Purge(QuarantineSession s)
    {
        int scheduled = 0;
        foreach (var folder in s.VolumeFolders.Append(s.Folder))
        {
            if (!Directory.Exists(folder)) continue;
            try { ForceDelete(folder); }
            catch { scheduled += Native.ScheduleDeleteOnReboot(folder); }
        }
        return scheduled;
    }

    public static void ForceDelete(string dir)
    {
        foreach (var f in Directory.EnumerateFiles(dir, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = 0 }))
            try { File.SetAttributes(f, FileAttributes.Normal); } catch { }
        Directory.Delete(dir, true);
    }

    public static int AutoPurge(int days)
    {
        if (days <= 0) return 0;
        int n = 0;
        foreach (var s in ListSessions().Where(s => s.CreatedUtc < DateTime.UtcNow.AddDays(-days)))
        {
            Purge(s);
            n++;
        }
        return n;
    }
}
