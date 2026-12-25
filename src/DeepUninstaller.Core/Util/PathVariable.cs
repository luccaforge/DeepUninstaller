using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace DeepUninstaller.Core.Util;

/// <summary>
/// A variável PATH do sistema e do usuário. Tira e devolve UMA pasta por vez, sem mexer nas outras e preservando o tipo do valor
/// (REG_EXPAND_SZ) e as variáveis ainda não expandidas (%SystemRoot%...).
/// </summary>
public static class PathVariable
{
    public const string MachineKey = @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Environment";
    public const string UserKey = @"HKCU\Environment";

    /// <summary>As entradas exatamente como estão gravadas.</summary>
    public static List<string> Entries(string key)
    {
        using var k = RegUtil.Open(key);
        return k?.GetValue("Path", null, RegistryValueOptions.DoNotExpandEnvironmentNames) is string s
            ? s.Split(';').Where(e => e.Trim().Length > 0).ToList() : new();
    }

    /// <summary>Tira a entrada. Devolve a posição em que ela estava (para restaurar no mesmo lugar).</summary>
    public static int Remove(string key, string entry)
    {
        var index = -1;
        Edit(key, parts =>
        {
            index = parts.FindIndex(p => p.Equals(entry, StringComparison.OrdinalIgnoreCase));
            if (index < 0) throw new IOException(L.T("Já não está no PATH"));
            parts.RemoveAll(p => p.Equals(entry, StringComparison.OrdinalIgnoreCase));
        });
        return index;
    }

    /// <summary>Devolve a entrada à posição original (ou ao fim, se o PATH encolheu). Se ela já voltou, não duplica.</summary>
    public static void Add(string key, string entry, int index)
    {
        if (Entries(key).Contains(entry, StringComparer.OrdinalIgnoreCase)) return;
        Edit(key, parts => parts.Insert(index < 0 ? parts.Count : Math.Min(index, parts.Count), entry));
    }

    private static void Edit(string key, Action<List<string>> change)
    {
        using (var k = RegUtil.Open(key, writable: true) ?? throw new IOException(L.T("Sem acesso às variáveis de ambiente")))
        {
            // Nunca regravar o PATH a partir de uma leitura que falhou ou de um tipo inesperado.
            var raw = k.GetValue("Path", null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            if (raw is not (string or null)) throw new IOException(L.T("O PATH está num formato inesperado"));
            var kind = raw is null ? RegistryValueKind.ExpandString : k.GetValueKind("Path");
            var parts = ((string?)raw ?? "").Split(';').Where(p => p.Trim().Length > 0).ToList();
            change(parts);
            k.SetValue("Path", string.Join(';', parts), kind);
        }
        // Avisa o Explorer: os próximos programas abertos já veem o PATH novo.
        SendMessageTimeout(new IntPtr(0xffff), 0x001A, IntPtr.Zero, "Environment", 2, 3000, out _);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint msg, IntPtr wParam, string lParam, uint flags, uint timeout, out IntPtr result);
}
