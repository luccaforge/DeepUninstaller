using System.Text.Json;
using System.Text.Json.Nodes;
using System.ServiceProcess;
using DeepUninstaller.Core.Models;
using DeepUninstaller.Core.Util;
using Microsoft.Win32;

namespace DeepUninstaller.Core.Actions;

/// <summary>Pending = gravado no manifesto ANTES de mexer no item (journal); se o programa cair no meio, a sessão é conferida ao reabrir.</summary>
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

/// <summary>Configuração de um serviço guardada antes de removê-lo (para recriá-lo sem precisar reiniciar).</summary>
public sealed class ServiceSnapshot
{
    public string? ImagePath { get; set; }
    public string? DisplayName { get; set; }
    public string? ObjectName { get; set; }
    public int Type { get; set; }
    public int Start { get; set; }
    public bool DelayedAutostart { get; set; }
    public bool WasRunning { get; set; }
}

public sealed class QuarantineSession
{
    public string Id { get; set; } = "";
    public string AppName { get; set; } = "";
    public DateTime CreatedUtc { get; set; }
    public bool DryRun { get; set; }
    public bool Restored { get; set; }
    /// <summary>False enquanto a remoção está em andamento. Se ficar false, o programa caiu no meio.</summary>
    public bool Completed { get; set; }
    /// <summary>A sessão foi interrompida e conferida ao reabrir o programa.</summary>
    public bool Recovered { get; set; }
    public List<string> VolumeFolders { get; set; } = new();
    public List<QuarantineItem> Items { get; set; } = new();

    [System.Text.Json.Serialization.JsonIgnore] public string Folder { get; set; } = "";
    public long TotalSize => Items.Where(i => i.Status == ItemStatus.Done).Sum(i => i.Size);
    public string CreatedLabel => CreatedUtc.ToLocalTime().ToString("dd/MM/yyyy HH:mm");
    public string SizeLabel => Format.Bytes(TotalSize);
    public int DoneCount => Items.Count(i => i.Status == ItemStatus.Done);
    public int FailedCount => Items.Count(i => i.Status == ItemStatus.Failed);
    public string StateLabel => Restored ? "Restaurada"
        : $"{DoneCount} na quarentena" + (FailedCount > 0 ? $", {FailedCount} falha(s)" : "") + (Recovered ? " (interrompida — conferida)" : "");
}

public static class QuarantineManager
{
    public const string VolumeFolderName = "DeepUninstaller.Quarantine";
    public static string Root => KnownDirs.Ensure(Path.Combine(KnownDirs.DataRoot, "Quarantine"));
    public static string HistoryFile => Path.Combine(KnownDirs.DataRoot, "historico.log");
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

        if (dryRun)
        {
            foreach (var f in ordered)
                s.Items.Add(new QuarantineItem { Kind = f.Kind, Category = f.Category, OriginalPath = f.Path, ValueName = f.ValueName, Size = f.SizeBytes ?? 0, Status = ItemStatus.Simulated });
            s.Completed = true;
            return s;
        }

        // Journal: o manifesto existe antes do primeiro item ser tocado e é regravado antes e depois de cada um.
        Directory.CreateDirectory(s.Folder);
        SaveManifest(s);
        Log.Info($"Quarentena {s.Id}: {ordered.Count} item(ns) de “{appName}”.");

        int n = 0;
        foreach (var f in ordered)
        {
            var item = new QuarantineItem { Kind = f.Kind, Category = f.Category, OriginalPath = f.Path, ValueName = f.ValueName, Size = f.SizeBytes ?? 0, Status = ItemStatus.Pending };
            s.Items.Add(item);
            n++;
            progress?.Report($"[{n}/{ordered.Count}] {f.DisplayPath}");
            try
            {
                var store = Path.Combine(StoreFolder(s, f.Path), n.ToString("D4"));
                Directory.CreateDirectory(store);
                switch (f.Kind)
                {
                    case FindingKind.Directory:
                        if (!Directory.Exists(f.Path)) throw new IOException("Já não existe");
                        item.StoredPath = Path.Combine(store, PathUtil.Leaf(f.Path));
                        SaveManifest(s);
                        Directory.Move(f.Path, item.StoredPath);
                        break;
                    case FindingKind.File:
                        if (!File.Exists(f.Path)) throw new IOException("Já não existe");
                        item.StoredPath = Path.Combine(store, Path.GetFileName(f.Path));
                        SaveManifest(s);
                        File.Move(f.Path, item.StoredPath);
                        break;
                    case FindingKind.RegistryKey:
                        item.StoredPath = Path.Combine(store, "key.reg");
                        ExportKey(f.Path, item.StoredPath);
                        SaveManifest(s);
                        DeleteKey(f.Path);
                        break;
                    case FindingKind.RegistryValue:
                        BackupValue(f.Path, f.ValueName, item);
                        SaveManifest(s);
                        DeleteValue(f.Path, f.ValueName);
                        break;
                    case FindingKind.Service:
                        item.StoredPath = Path.Combine(store, "service.reg");
                        item.Data = JsonSerializer.Serialize(ReadService(f.Path));
                        ExportKey(ServiceKey(f.Path), item.StoredPath);
                        SaveManifest(s);
                        RemoveService(f.Path);
                        break;
                    case FindingKind.ScheduledTask:
                        item.StoredPath = Path.Combine(store, "task.xml");
                        File.Copy(KnownDirs.TasksDir + f.Path, item.StoredPath, true);
                        SaveManifest(s);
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
                Log.Warn($"Quarentena {s.Id}: falhou {item.DisplayPath}: {ex.Message}");
            }
            SaveManifest(s);
        }
        s.Completed = true;
        SaveManifest(s);
        History($"Quarentena  “{appName}”: {s.DoneCount} item(ns), {s.SizeLabel}" + (s.FailedCount > 0 ? $", {s.FailedCount} falha(s)" : "") + $"  [sessão {s.Id}]");
        return s;
    }

    private static string FriendlyIo(Exception ex) =>
        ex.HResult is unchecked((int)0x80070020) or unchecked((int)0x80070021) ? "Arquivo em uso por outro programa (feche-o ou agende para a reinicialização)" : ex.Message;

    /// <summary>Guarda na mesma unidade do item, para que mover seja instantâneo mesmo em jogos de 100 GB.</summary>
    private static string StoreFolder(QuarantineSession s, string original)
    {
        var sysRoot = Path.GetPathRoot(Root)!;
        var root = Path.GetPathRoot(original);
        if (string.IsNullOrEmpty(root) || original.StartsWith("HK", StringComparison.OrdinalIgnoreCase) || root.Equals(sysRoot, StringComparison.OrdinalIgnoreCase) || !original.Contains(':'))
            return s.Folder;
        var vol = Path.Combine(root, VolumeFolderName);
        if (!Directory.Exists(vol))
        {
            var di = Directory.CreateDirectory(vol);
            di.Attributes |= FileAttributes.Hidden;
        }
        var folder = Path.Combine(vol, s.Id);
        if (!s.VolumeFolders.Contains(folder, StringComparer.OrdinalIgnoreCase))
        {
            s.VolumeFolders.Add(folder);
            SaveManifest(s); // a pasta da outra unidade fica registrada antes de qualquer coisa ir para lá
        }
        return folder;
    }

    private static void ExportKey(string key, string file)
    {
        var (code, outp) = ProcUtil.Run("reg.exe", $"export \"{RegUtil.ToNative(key)}\" \"{file}\" /y /reg:64");
        if (code != 0) throw new IOException("Falha ao exportar a chave: " + outp.Trim());
    }

    private static void DeleteKey(string key)
    {
        var parent = RegUtil.Parent(key);
        using var pk = RegUtil.Open(parent, writable: true) ?? throw new IOException("Sem acesso à chave pai");
        pk.DeleteSubKeyTree(PathUtil.Leaf(key), throwOnMissingSubKey: false);
    }

    private static void BackupValue(string key, string? name, QuarantineItem item)
    {
        using var k = RegUtil.Open(key) ?? throw new IOException("Sem acesso à chave");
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
    }

    private static void DeleteValue(string key, string? name)
    {
        using var k = RegUtil.Open(key, writable: true) ?? throw new IOException("Sem acesso à chave");
        k.DeleteValue(name ?? "", throwOnMissingValue: false);
    }

    private static string ServiceKey(string name) => $@"HKLM\SYSTEM\CurrentControlSet\Services\{name}";

    private static ServiceSnapshot ReadService(string name)
    {
        using var k = RegUtil.Open(ServiceKey(name)) ?? throw new IOException("Serviço não encontrado no registro");
        var snap = new ServiceSnapshot
        {
            ImagePath = k.GetValue("ImagePath", null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string,
            DisplayName = k.GetValue("DisplayName") as string,
            ObjectName = k.GetValue("ObjectName") as string,
            Type = k.GetValue("Type") is int t ? t : 16,
            Start = k.GetValue("Start") is int st ? st : 3,
            DelayedAutostart = k.GetValue("DelayedAutostart") is int d && d == 1,
        };
        try { using var sc = new ServiceController(name); snap.WasRunning = sc.Status == ServiceControllerStatus.Running; }
        catch (Exception ex) { Log.Swallowed(ex); }
        return snap;
    }

    private static void RemoveService(string name)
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
        catch (Exception ex) { Log.Swallowed(ex); }
        var (code, outp) = ProcUtil.Run("sc.exe", $"delete \"{name}\"");
        if (code != 0) throw new IOException(outp.Trim());
    }

    /// <summary>Recria o serviço pelo Gerenciador de Serviços (funciona na hora) e depois devolve a configuração completa pelo .reg.</summary>
    private static bool RecreateService(QuarantineItem item)
    {
        var name = item.OriginalPath;
        bool exists;
        try { exists = ServiceController.GetServices().Concat(ServiceController.GetDevices()).Any(s => s.ServiceName.Equals(name, StringComparison.OrdinalIgnoreCase)); }
        catch { exists = false; }

        ServiceSnapshot? snap = null;
        try { if (item.Data != null) snap = JsonSerializer.Deserialize<ServiceSnapshot>(item.Data); } catch (Exception ex) { Log.Swallowed(ex); }

        bool live = exists;
        if (!exists && snap?.ImagePath is { Length: > 0 } image)
        {
            var type = snap.Type switch { 1 => "kernel", 2 => "filesys", 32 => "share", _ => "own" };
            var start = snap.Start switch { 0 => "boot", 1 => "system", 2 => snap.DelayedAutostart ? "delayed-auto" : "auto", 4 => "disabled", _ => "demand" };
            var args = $"create \"{name}\" binPath= \"{image.Replace("\"", "\\\"")}\" type= {type} start= {start}";
            if (!string.IsNullOrEmpty(snap.DisplayName)) args += $" DisplayName= \"{snap.DisplayName.Replace("\"", "'")}\"";
            // Contas de sistema não precisam de senha; contas de usuário precisariam — ficam para o .reg + reinício.
            if (snap.ObjectName is { } obj && (obj.Equals("LocalSystem", StringComparison.OrdinalIgnoreCase) || obj.StartsWith(@"NT AUTHORITY\", StringComparison.OrdinalIgnoreCase)))
                args += $" obj= \"{obj}\"";
            var (code, outp) = ProcUtil.Run("sc.exe", args);
            live = code == 0;
            if (!live) Log.Warn($"sc create {name} falhou: {outp.Trim()}");
        }

        var (c2, o2) = ProcUtil.Run("reg.exe", $"import \"{item.StoredPath}\" /reg:64");
        if (c2 != 0) throw new IOException(o2.Trim());

        if (live && snap is { WasRunning: true })
        {
            try { using var sc = new ServiceController(name); sc.Start(); }
            catch (Exception ex) { Log.Swallowed(ex); }
        }
        return live;
    }

    private static string RemoveEpicEntry(string datFile, string appName)
    {
        var root = JsonNode.Parse(File.ReadAllText(datFile))!.AsObject();
        var list = root["InstallationList"]!.AsArray();
        var entry = list.FirstOrDefault(e => string.Equals(e?["AppName"]?.GetValue<string>(), appName, StringComparison.OrdinalIgnoreCase))
                    ?? throw new IOException("Entrada não encontrada");
        var json = entry.ToJsonString();
        list.Remove(entry);
        // Atômico e com cópia .bak: uma falha no meio nunca corrompe a biblioteca da Epic.
        AtomicFile.WriteAllText(datFile, root.ToJsonString(Json), keepBackup: true);
        return json;
    }

    private static bool EpicEntryPresent(string datFile, string? entryJson)
    {
        try
        {
            var name = entryJson is null ? null : JsonNode.Parse(entryJson)?["AppName"]?.GetValue<string>();
            var list = JsonNode.Parse(File.ReadAllText(datFile))?["InstallationList"]?.AsArray();
            return list?.Any(e => string.Equals(e?["AppName"]?.GetValue<string>(), name, StringComparison.OrdinalIgnoreCase)) == true;
        }
        catch { return true; }
    }

    private static readonly object ManifestGate = new();

    private static void SaveManifest(QuarantineSession s)
    {
        lock (ManifestGate)
            AtomicFile.WriteAllText(Path.Combine(s.Folder, "manifest.json"), JsonSerializer.Serialize(s, Json));
    }

    public static List<QuarantineSession> ListSessions()
    {
        var list = new List<QuarantineSession>();
        foreach (var d in PathUtil.Dirs(Root))
        {
            try
            {
                var file = Path.Combine(d, "manifest.json");
                if (!File.Exists(file)) continue;
                var s = JsonSerializer.Deserialize<QuarantineSession>(File.ReadAllText(file));
                if (s is null) continue;
                s.Folder = d;
                if (!s.DryRun && !s.Completed) Reconcile(s);
                list.Add(s);
            }
            catch (Exception ex) { Log.Warn($"Manifesto inválido em {d}", ex); }
        }
        return list.OrderByDescending(s => s.CreatedUtc).ToList();
    }

    /// <summary>
    /// Sessão interrompida (queda de energia, travamento): descobre, item por item, o que de fato foi feito,
    /// para que tudo o que saiu do lugar continue restaurável.
    /// </summary>
    internal static void Reconcile(QuarantineSession s)
    {
        foreach (var i in s.Items.Where(i => i.Status == ItemStatus.Pending))
        {
            bool moved = i.Kind switch
            {
                FindingKind.Directory => i.StoredPath != null && Directory.Exists(i.StoredPath) && !Directory.Exists(i.OriginalPath),
                FindingKind.File => i.StoredPath != null && File.Exists(i.StoredPath) && !File.Exists(i.OriginalPath),
                FindingKind.RegistryKey => i.StoredPath != null && File.Exists(i.StoredPath) && !RegUtil.Exists(i.OriginalPath),
                FindingKind.Service => i.StoredPath != null && File.Exists(i.StoredPath) && !RegUtil.Exists(ServiceKey(i.OriginalPath)),
                FindingKind.RegistryValue => i.Data != null && !ValueExists(i.OriginalPath, i.ValueName),
                FindingKind.ScheduledTask => i.StoredPath != null && File.Exists(i.StoredPath) && !File.Exists(KnownDirs.TasksDir + i.OriginalPath),
                FindingKind.LauncherEntry => i.Data != null && !EpicEntryPresent(i.OriginalPath, i.Data),
                _ => false
            };
            i.Status = moved ? ItemStatus.Done : ItemStatus.Failed;
            if (!moved) i.Error = "Interrompido antes de remover (o item continua no lugar original)";
        }
        s.Completed = true;
        s.Recovered = true;
        try { SaveManifest(s); } catch (Exception ex) { Log.Swallowed(ex); }
        Log.Warn($"Sessão {s.Id} tinha sido interrompida: {s.DoneCount} item(ns) confirmados na quarentena.");
        History($"Sessão interrompida conferida  “{s.AppName}”: {s.DoneCount} item(ns) na quarentena  [sessão {s.Id}]");
    }

    private static bool ValueExists(string key, string? name)
    {
        using var k = RegUtil.Open(key);
        return k?.GetValueNames().Contains(name ?? "", StringComparer.OrdinalIgnoreCase) == true;
    }

    /// <summary>Desfaz a sessão (na ordem inversa).</summary>
    public static List<string> Restore(QuarantineSession s, IProgress<string>? progress = null)
    {
        var errors = new List<string>();
        bool serviceNeedsReboot = false;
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
                        var (code, outp) = ProcUtil.Run("reg.exe", $"import \"{item.StoredPath}\" /reg:64");
                        if (code != 0) throw new IOException(outp.Trim());
                        break;
                    case FindingKind.Service:
                        if (!RecreateService(item)) serviceNeedsReboot = true;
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
                        AtomicFile.WriteAllText(item.OriginalPath, root.ToJsonString(Json), keepBackup: true);
                        break;
                }
                item.Status = ItemStatus.Restored;
                SaveManifest(s);
            }
            catch (Exception ex)
            {
                errors.Add($"{item.DisplayPath}: {ex.Message}");
                Log.Warn($"Restaurar {item.DisplayPath} falhou", ex);
            }
        }
        s.Restored = s.Items.All(i => i.Status != ItemStatus.Done);
        SaveManifest(s);
        History($"Restauração “{s.AppName}”: {s.Items.Count(i => i.Status == ItemStatus.Restored)} item(ns) de volta" + (errors.Count > 0 ? $", {errors.Count} erro(s)" : "") + $"  [sessão {s.Id}]");
        if (s.Restored) Purge(s);
        if (serviceNeedsReboot)
            errors.Add("Algum serviço restaurado só volta a funcionar após reiniciar o computador.");
        return errors;
    }

    private static void RestoreValue(QuarantineItem item)
    {
        using var k = (RegUtil.Open(item.OriginalPath, true) ?? RegUtil.Create(item.OriginalPath)) ?? throw new IOException("Não foi possível abrir a chave");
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

    /// <summary>Apaga de vez os arquivos guardados. Arquivos travados são agendados para a reinicialização.</summary>
    public static int Purge(QuarantineSession s)
    {
        int scheduled = 0;
        foreach (var folder in s.VolumeFolders.Append(s.Folder))
        {
            if (!Directory.Exists(folder)) continue;
            try { ForceDelete(folder); }
            catch (Exception ex) { Log.Warn($"Não deu para apagar {folder} agora; agendado para a reinicialização", ex); scheduled += Native.ScheduleDeleteOnReboot(folder); }
            RemoveIfEmpty(Path.GetDirectoryName(folder));
        }
        if (!s.Restored) History($"Exclusão definitiva “{s.AppName}”: {s.SizeLabel} liberados  [sessão {s.Id}]");
        return scheduled;
    }

    private static void RemoveIfEmpty(string? dir)
    {
        try
        {
            if (dir != null && PathUtil.Leaf(dir).Equals(VolumeFolderName, StringComparison.OrdinalIgnoreCase)
                && Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any())
                Directory.Delete(dir);
        }
        catch (Exception ex) { Log.Swallowed(ex); }
    }

    /// <summary>
    /// Apaga a pasta e tudo dentro dela, SEM nunca entrar em junções/links simbólicos: o link é removido, o destino
    /// (que pode ser uma pasta de verdade em outro lugar) fica intacto, inclusive os atributos dos arquivos.
    /// </summary>
    public static void ForceDelete(string dir)
    {
        var attrs = File.GetAttributes(dir);
        if (attrs.HasFlag(FileAttributes.ReparsePoint)) { RemoveLink(dir); return; }
        foreach (var entry in Directory.EnumerateFileSystemEntries(dir, "*", new EnumerationOptions { IgnoreInaccessible = false, AttributesToSkip = 0 }))
        {
            var a = File.GetAttributes(entry);
            if (a.HasFlag(FileAttributes.Directory))
            {
                if (a.HasFlag(FileAttributes.ReparsePoint)) RemoveLink(entry);
                else ForceDelete(entry);
            }
            else
            {
                if ((a & (FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System)) != 0 && !a.HasFlag(FileAttributes.ReparsePoint))
                    File.SetAttributes(entry, FileAttributes.Normal);
                File.Delete(entry); // um link simbólico para arquivo é apagado como link
            }
        }
        if ((attrs & (FileAttributes.ReadOnly | FileAttributes.System)) != 0) File.SetAttributes(dir, FileAttributes.Directory);
        Directory.Delete(dir, recursive: false);
    }

    /// <summary>Remove só a junção/link (RemoveDirectory não segue o destino e não exige administrador).</summary>
    private static void RemoveLink(string path)
    {
        var a = File.GetAttributes(path);
        if (a.HasFlag(FileAttributes.ReadOnly)) File.SetAttributes(path, a & ~FileAttributes.ReadOnly);
        Directory.Delete(path, recursive: false);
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

    /// <summary>
    /// Apaga TODA a quarentena: todas as sessões e as pastas DeepUninstaller.Quarantine de todas as unidades
    /// (inclusive sobras de sessões cujo manifesto se perdeu). Usado ao desinstalar o DeepUninstaller.
    /// </summary>
    public static int PurgeEverything()
    {
        int scheduled = 0;
        foreach (var s in ListSessions()) scheduled += Purge(s);
        foreach (var d in DriveInfo.GetDrives())
        {
            try
            {
                if (!d.IsReady || d.DriveType is not (DriveType.Fixed or DriveType.Removable)) continue;
                var vol = Path.Combine(d.RootDirectory.FullName, VolumeFolderName);
                if (!Directory.Exists(vol)) continue;
                try { ForceDelete(vol); }
                catch (Exception ex) { Log.Warn($"Não deu para apagar {vol}", ex); scheduled += Native.ScheduleDeleteOnReboot(vol); }
            }
            catch (Exception ex) { Log.Swallowed(ex); }
        }
        return scheduled;
    }

    /// <summary>Histórico legível (o que foi removido, restaurado ou excluído e quando).</summary>
    public static void History(string line)
    {
        try { File.AppendAllText(HistoryFile, $"{DateTime.Now:dd/MM/yyyy HH:mm}  {line}{Environment.NewLine}"); }
        catch (Exception ex) { Log.Swallowed(ex); }
    }
}
