using System.Text.Json;
using System.Text.Json.Nodes;
using System.ServiceProcess;
using DeepUninstaller.Core.Models;
using DeepUninstaller.Core.Util;
using Microsoft.Win32;

namespace DeepUninstaller.Core.Actions;

/// <summary>Pending = gravado no manifesto ANTES de mexer no item (journal); se o programa cair no meio, a sessão é conferida ao reabrir.</summary>
public enum ItemStatus { Pending, Done, Failed, Restored, Simulated }

/// <summary>O que fazer ao restaurar quando o item original já existe (o programa foi reinstalado, por exemplo).</summary>
public enum RestoreConflict
{
    /// <summary>Não mexe: devolve um erro para este item.</summary>
    Stop,
    /// <summary>Junta as pastas; arquivo repetido: fica o atual e o da quarentena é salvo ao lado, com outro nome.</summary>
    MergeKeepCurrent,
    /// <summary>Junta as pastas; arquivo repetido: volta o da quarentena e o atual é salvo ao lado, com outro nome.</summary>
    MergePreferQuarantine,
}

public sealed class QuarantineItem
{
    /// <summary>Lido pelos leitores de tela.</summary>
    public override string ToString() => $"{StatusLabel}: {DisplayPath}";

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
        ItemStatus.Done => L.T("Na quarentena"),
        ItemStatus.Failed => L.T("Falhou"),
        ItemStatus.Restored => L.T("Restaurado"),
        ItemStatus.Simulated => L.T("Simulado"),
        _ => L.T("Pendente")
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
    /// <summary>O usuário pediu para guardar por mais tempo: a limpeza automática espera até esta data.</summary>
    public DateTime? KeepUntilUtc { get; set; }

    /// <summary>Tem saves de jogo guardados (prazo maior na limpeza automática).</summary>
    [System.Text.Json.Serialization.JsonIgnore] public bool HasSaves => Items.Any(i => i.Status == ItemStatus.Done && i.Category == FindingCategory.Saves);
    /// <summary>Pasta/arquivo que já existe de novo no lugar original.</summary>
    public static bool Conflicts(QuarantineItem i) => i.Status == ItemStatus.Done && i.Kind switch
    {
        FindingKind.Directory => Directory.Exists(i.OriginalPath),
        FindingKind.File => File.Exists(i.OriginalPath),
        _ => false,
    };

    [System.Text.Json.Serialization.JsonIgnore] public string Folder { get; set; } = "";
    public long TotalSize => Items.Where(i => i.Status == ItemStatus.Done).Sum(i => i.Size);
    public string CreatedLabel => CreatedUtc.ToLocalTime().ToString(L.DateTime);
    public string SizeLabel => Format.Bytes(TotalSize);
    public int DoneCount => Items.Count(i => i.Status == ItemStatus.Done);
    public int FailedCount => Items.Count(i => i.Status == ItemStatus.Failed);
    public string StateLabel => Restored ? L.T("Restaurada")
        : L.F($"{DoneCount} na quarentena") + (FailedCount > 0 ? L.F($", {FailedCount} falha(s)") : "") + (Recovered ? L.T(" (interrompida — conferida)") : "");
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
        FindingKind.File => 3, FindingKind.Directory => 4, FindingKind.PathEntry => 5, FindingKind.RegistryValue => 5, FindingKind.RegistryKey => 6, _ => 9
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
                        if (!Directory.Exists(f.Path)) throw new IOException(L.T("Já não existe"));
                        item.StoredPath = Path.Combine(store, PathUtil.Leaf(f.Path));
                        SaveManifest(s);
                        Directory.Move(f.Path, item.StoredPath);
                        break;
                    case FindingKind.File:
                        if (!File.Exists(f.Path)) throw new IOException(L.T("Já não existe"));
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
                    case FindingKind.PathEntry:
                        // Data = posição no PATH; gravada antes de mexer para a restauração voltar ao mesmo lugar.
                        item.Data = PathVariable.Entries(f.Path).FindIndex(p => p.Equals(f.ValueName, StringComparison.OrdinalIgnoreCase)).ToString();
                        SaveManifest(s);
                        PathVariable.Remove(f.Path, f.ValueName!);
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
        History(L.F($"Quarentena  “{appName}”: {s.DoneCount} item(ns), {s.SizeLabel}") + (s.FailedCount > 0 ? L.F($", {s.FailedCount} falha(s)") : "") + L.F($"  [sessão {s.Id}]"));
        return s;
    }

    private static string FriendlyIo(Exception ex) =>
        ex.HResult is unchecked((int)0x80070020) or unchecked((int)0x80070021) ? L.T("Arquivo em uso por outro programa (feche-o ou agende para a reinicialização)") : ex.Message;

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
        if (code != 0) throw new IOException(L.T("Falha ao exportar a chave: ") + outp.Trim());
    }

    private static void DeleteKey(string key)
    {
        var parent = RegUtil.Parent(key);
        using var pk = RegUtil.Open(parent, writable: true) ?? throw new IOException(L.T("Sem acesso à chave pai"));
        pk.DeleteSubKeyTree(PathUtil.Leaf(key), throwOnMissingSubKey: false);
    }

    private static void BackupValue(string key, string? name, QuarantineItem item)
    {
        using var k = RegUtil.Open(key) ?? throw new IOException(L.T("Sem acesso à chave"));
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
        using var k = RegUtil.Open(key, writable: true) ?? throw new IOException(L.T("Sem acesso à chave"));
        k.DeleteValue(name ?? "", throwOnMissingValue: false);
    }

    private static string ServiceKey(string name) => $@"HKLM\SYSTEM\CurrentControlSet\Services\{name}";

    private static ServiceSnapshot ReadService(string name)
    {
        using var k = RegUtil.Open(ServiceKey(name)) ?? throw new IOException(L.T("Serviço não encontrado no registro"));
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
                    ?? throw new IOException(L.T("Entrada não encontrada"));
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
                FindingKind.PathEntry => i.Data != null && !PathVariable.Entries(i.OriginalPath).Contains(i.ValueName ?? "", StringComparer.OrdinalIgnoreCase),
                _ => false
            };
            i.Status = moved ? ItemStatus.Done : ItemStatus.Failed;
            if (!moved) i.Error = L.T("Interrompido antes de remover (o item continua no lugar original)");
        }
        s.Completed = true;
        s.Recovered = true;
        try { SaveManifest(s); } catch (Exception ex) { Log.Swallowed(ex); }
        Log.Warn($"Sessão {s.Id} tinha sido interrompida: {s.DoneCount} item(ns) confirmados na quarentena.");
        History(L.F($"Sessão interrompida conferida  “{s.AppName}”: {s.DoneCount} item(ns) na quarentena  [sessão {s.Id}]"));
    }

    private static bool ValueExists(string key, string? name)
    {
        using var k = RegUtil.Open(key);
        return k?.GetValueNames().Contains(name ?? "", StringComparer.OrdinalIgnoreCase) == true;
    }

    /// <summary>
    /// Desfaz a sessão (na ordem inversa). <paramref name="only"/> = só estes itens (null = todos);
    /// <paramref name="conflict"/> = o que fazer quando a pasta/arquivo original já existe de novo.
    /// </summary>
    public static List<string> Restore(QuarantineSession s, IProgress<string>? progress = null, IReadOnlyCollection<QuarantineItem>? only = null,
        RestoreConflict conflict = RestoreConflict.Stop)
    {
        var errors = new List<string>();
        bool serviceNeedsReboot = false;
        foreach (var item in Enumerable.Reverse(s.Items).Where(i => i.Status == ItemStatus.Done && (only == null || only.Contains(i))).ToList())
        {
            progress?.Report(L.T("Restaurando ") + item.DisplayPath);
            try
            {
                switch (item.Kind)
                {
                    case FindingKind.Directory:
                        if (Directory.Exists(item.OriginalPath))
                        {
                            if (conflict == RestoreConflict.Stop) throw new IOException(L.T("Já existe uma pasta no local original"));
                            MergeInto(item.StoredPath!, item.OriginalPath, conflict);
                            break;
                        }
                        Directory.CreateDirectory(Path.GetDirectoryName(item.OriginalPath)!);
                        Directory.Move(item.StoredPath!, item.OriginalPath);
                        break;
                    case FindingKind.File:
                        Directory.CreateDirectory(Path.GetDirectoryName(item.OriginalPath)!);
                        if (File.Exists(item.OriginalPath) && conflict != RestoreConflict.Stop) MergeFile(item.StoredPath!, item.OriginalPath, conflict);
                        else File.Move(item.StoredPath!, item.OriginalPath, overwrite: false);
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
                    case FindingKind.PathEntry:
                        PathVariable.Add(item.OriginalPath, item.ValueName!, int.TryParse(item.Data, out var pos) ? pos : -1);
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
        History(L.F($"Restauração “{s.AppName}”: {s.Items.Count(i => i.Status == ItemStatus.Restored)} item(ns) de volta") + (errors.Count > 0 ? L.F($", {errors.Count} erro(s)") : "") + L.F($"  [sessão {s.Id}]"));
        if (s.Restored) Purge(s);
        if (serviceNeedsReboot)
            errors.Add(L.T("Algum serviço restaurado só volta a funcionar após reiniciar o computador."));
        return errors;
    }

    /// <summary>
    /// Junta a pasta guardada com a que já existe, arquivo por arquivo. Nenhum conteúdo se perde: quando os dois lados têm o mesmo
    /// arquivo com conteúdo diferente, um fica com o nome original e o outro é salvo ao lado. Se cair no meio, o que falta continua
    /// na quarentena e dá para repetir.
    /// </summary>
    internal static void MergeInto(string stored, string target, RestoreConflict conflict)
    {
        foreach (var entry in Directory.EnumerateFileSystemEntries(stored, "*", new EnumerationOptions { IgnoreInaccessible = false, AttributesToSkip = 0 }).ToList())
        {
            var dest = Path.Combine(target, Path.GetFileName(entry));
            var attrs = File.GetAttributes(entry);
            bool isDir = attrs.HasFlag(FileAttributes.Directory);
            if (!Directory.Exists(dest) && !File.Exists(dest))
            {
                if (isDir) Directory.Move(entry, dest); else File.Move(entry, dest);
                continue;
            }
            // Pastas de verdade dos dois lados: desce. Links nunca são seguidos.
            if (isDir && !attrs.HasFlag(FileAttributes.ReparsePoint) && Directory.Exists(dest) && !PathUtil.IsReparsePoint(dest)) MergeInto(entry, dest, conflict);
            else if (!isDir && File.Exists(dest)) MergeFile(entry, dest, conflict);
            else if (isDir) Directory.Move(entry, FreeName(dest, "quarentena"));
            else File.Move(entry, FreeName(dest, "quarentena"));
        }
        Directory.Delete(stored, recursive: false);   // só apaga se ficou mesmo vazia
    }

    private static void MergeFile(string stored, string dest, RestoreConflict conflict)
    {
        if (SameContent(stored, dest))
        {
            File.SetAttributes(stored, FileAttributes.Normal);
            File.Delete(stored);
        }
        else if (conflict == RestoreConflict.MergePreferQuarantine)
        {
            File.Move(dest, FreeName(dest, "atual"));
            File.Move(stored, dest);
        }
        else File.Move(stored, FreeName(dest, "quarentena"));
    }

    /// <summary>"save.dat" → "save (quarentena).dat", "save (quarentena 2).dat"...</summary>
    private static string FreeName(string path, string label)
    {
        var dir = Path.GetDirectoryName(path)!;
        var stem = Path.GetFileNameWithoutExtension(path);
        var ext = Path.GetExtension(path);
        for (int n = 1; ; n++)
        {
            var p = Path.Combine(dir, $"{stem} ({label}{(n > 1 ? " " + n : "")}){ext}");
            if (!File.Exists(p) && !Directory.Exists(p)) return p;
        }
    }

    private static bool SameContent(string a, string b)
    {
        if (new FileInfo(a).Length != new FileInfo(b).Length) return false;
        using var fa = File.OpenRead(a);
        using var fb = File.OpenRead(b);
        return System.Security.Cryptography.SHA256.HashData(fa).AsSpan().SequenceEqual(System.Security.Cryptography.SHA256.HashData(fb));
    }

    private static void RestoreValue(QuarantineItem item)
    {
        using var k = (RegUtil.Open(item.OriginalPath, true) ?? RegUtil.Create(item.OriginalPath)) ?? throw new IOException(L.T("Não foi possível abrir a chave"));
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
    public static int Purge(QuarantineSession s, IProgress<string>? progress = null)
    {
        int scheduled = 0;
        progress?.Report(L.F($"Excluindo {s.AppName}…"));
        foreach (var folder in s.VolumeFolders.Append(s.Folder))
        {
            if (!Directory.Exists(folder)) continue;
            try { ForceDelete(folder); }
            catch (Exception ex) { Log.Warn($"Não deu para apagar {folder} agora; agendado para a reinicialização", ex); scheduled += Native.ScheduleDeleteOnReboot(folder); }
            RemoveIfEmpty(Path.GetDirectoryName(folder));
        }
        if (!s.Restored) History(L.F($"Exclusão definitiva “{s.AppName}”: {s.SizeLabel} liberados  [sessão {s.Id}]"));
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

    /// <summary>
    /// Quando a sessão vence: <paramref name="days"/> depois da remoção, ou <paramref name="savesDays"/> se guarda saves de jogo.
    /// null = nunca (0 dias desliga a limpeza daquele tipo). "Manter por mais tempo" sempre vence o prazo normal.
    /// </summary>
    public static DateTime? ExpiresUtc(QuarantineSession s, int days, int savesDays)
    {
        // Saves nunca vencem ANTES do resto, mesmo que a configuração esteja trocada.
        var d = s.HasSaves ? (savesDays <= 0 ? 0 : Math.Max(days, savesDays)) : days;
        if (d <= 0 || days <= 0) return null;
        var due = s.CreatedUtc.AddDays(d);
        return s.KeepUntilUtc is { } keep && keep > due ? keep : due;
    }

    /// <summary>Sessões vencidas. Só LISTA: quem apaga é o usuário, depois do aviso.</summary>
    public static List<QuarantineSession> Expired(int days, int savesDays) =>
        ListSessions().Where(s => ExpiresUtc(s, days, savesDays) < DateTime.UtcNow).ToList();

    /// <summary>Adia a limpeza automática desta sessão.</summary>
    public static void KeepLonger(QuarantineSession s, int days)
    {
        s.KeepUntilUtc = DateTime.UtcNow.AddDays(days);
        SaveManifest(s);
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
