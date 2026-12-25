using System.Management;
using DeepUninstaller.Core.Util;
using Microsoft.Win32;

namespace DeepUninstaller.Core.Actions;

/// <summary>Cria um ponto de restauração do Windows antes de remover (precisa de administrador e da Proteção do Sistema ligada).</summary>
public static class RestorePoint
{
    private const string FrequencyKey = @"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\SystemRestore";
    private const string FrequencyValue = "SystemRestorePointCreationFrequency";
    private static readonly SemaphoreSlim Gate = new(1, 1);

    /// <summary>null = criado; senão, por que não deu.</summary>
    public static async Task<string?> CreateAsync(string description, CancellationToken ct = default)
    {
        await Gate.WaitAsync(ct);
        try { return await Task.Run(() => Create(description), CancellationToken.None); }
        finally { Gate.Release(); }
    }

    private static string? Create(string description)
    {
        // O Windows ignora em silêncio um segundo ponto em menos de 24 h; o ajuste vale só durante a criação.
        object? before = null;
        bool changed = false;
        try
        {
            using (var k = RegUtil.Open(FrequencyKey, writable: true))
                if (k != null) { before = k.GetValue(FrequencyValue); k.SetValue(FrequencyValue, 0, RegistryValueKind.DWord); changed = true; }

            var last = LastSequence();
            using var cls = new ManagementClass(new ManagementScope(@"\\.\root\default"), new ManagementPath("SystemRestore"), null);
            using var args = cls.GetMethodParameters("CreateRestorePoint");
            args["Description"] = description.Length > 200 ? description[..200] : description;
            args["RestorePointType"] = 1;    // APPLICATION_UNINSTALL
            args["EventType"] = 100;         // BEGIN_SYSTEM_CHANGE
            using var result = cls.InvokeMethod("CreateRestorePoint", args, new InvokeMethodOptions { Timeout = TimeSpan.FromMinutes(4) });
            var code = Convert.ToUInt32(result["ReturnValue"]);
            if (code == 1058) return L.T("A Proteção do Sistema está desligada neste PC");
            if (code != 0) return L.F($"O Windows recusou (código {code})");
            // "0" também é devolvido quando o Windows pula a criação: confere se apareceu mesmo.
            if (LastSequence() <= last) return L.T("O Windows não criou o ponto (a Proteção do Sistema pode estar desligada)");
            Log.Info($"Ponto de restauração criado: {description}");
            return null;
        }
        catch (Exception ex)
        {
            Log.Warn("Não foi possível criar o ponto de restauração", ex);
            return ex is UnauthorizedAccessException ? L.T("Precisa de administrador") : ex.Message;
        }
        finally
        {
            if (changed)
                try
                {
                    using var k = RegUtil.Open(FrequencyKey, writable: true);
                    if (before is int old) k?.SetValue(FrequencyValue, old, RegistryValueKind.DWord); else k?.DeleteValue(FrequencyValue, false);
                }
                catch (Exception ex) { Log.Swallowed(ex); }
        }
    }

    private static long LastSequence()
    {
        long max = 0;
        using var s = new ManagementObjectSearcher(@"\\.\root\default", "SELECT SequenceNumber FROM SystemRestore");
        foreach (var o in s.Get()) using (o) max = Math.Max(max, Convert.ToInt64(o["SequenceNumber"]));
        return max;
    }
}
