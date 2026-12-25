using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32;

namespace DeepUninstaller.Core.Util;

/// <summary>
/// Quem está de fato usando o PC. Quando uma conta padrão abre o DeepUninstaller e digita a senha de OUTRA conta
/// (administrador) no UAC, o processo roda como o administrador: o HKCU e o %AppData% dele não são os de quem está
/// sentado na frente do PC. Aqui descobrimos o usuário da sessão e o perfil dele, para varrer o lugar certo.
/// </summary>
public static class UserContext
{
    public sealed record Info(string Sid, string UserName, string ProfilePath, bool IsOtherUser);

    private static Info? _override;
    private static readonly Lazy<Info?> Detected = new(Detect);

    /// <summary>O usuário da sessão, ou null se não deu para descobrir (aí vale o usuário do processo).</summary>
    public static Info? Current => _override ?? Detected.Value;

    /// <summary>True quando o usuário da sessão é diferente do usuário do processo (UAC com a senha de outra conta).</summary>
    public static bool IsOtherUser => Current?.IsOtherUser == true;

    /// <summary>Só para testes.</summary>
    internal static void OverrideForTests(Info? info) => _override = info;

    private static Info? Detect()
    {
        try
        {
            var processSid = WindowsIdentity.GetCurrent().User?.Value;
            var sessionId = Process.GetCurrentProcess().SessionId;
            var user = QuerySession(sessionId, WtsInfoClass.WTSUserName);
            var domain = QuerySession(sessionId, WtsInfoClass.WTSDomainName);
            if (string.IsNullOrEmpty(user) || processSid is null) return null;

            var account = string.IsNullOrEmpty(domain) ? user : $"{domain}\\{user}";
            var sid = ((SecurityIdentifier)new NTAccount(account).Translate(typeof(SecurityIdentifier))).Value;
            if (sid.Equals(processSid, StringComparison.OrdinalIgnoreCase))
                return new Info(sid, account, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), false);

            // Usuário diferente: só vale se o perfil e o registro dele estiverem carregados (ele está logado).
            using var profKey = Registry.LocalMachine.OpenSubKey($@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\{sid}");
            var profile = profKey?.GetValue("ProfileImagePath") as string;
            profile = profile is null ? null : Environment.ExpandEnvironmentVariables(profile);
            using var hive = Registry.Users.OpenSubKey(sid);
            if (profile is null || !Directory.Exists(profile) || hive is null)
            {
                Log.Warn($"Usuário da sessão ({account}) é diferente do processo, mas o perfil/registro dele não está acessível — usando o do processo.");
                return null;
            }
            Log.Info($"Sessão de {account} ({sid}) com o DeepUninstaller elevado por outra conta: varrendo o perfil {profile}.");
            return new Info(sid, account, profile, true);
        }
        catch (Exception ex)
        {
            Log.Warn("Não foi possível descobrir o usuário da sessão", ex);
            return null;
        }
    }

    /// <summary>Pasta especial do usuário da sessão, lida de "User Shell Folders" do registro dele.</summary>
    internal static string? ShellFolder(string valueName)
    {
        var info = Current;
        if (info is null || !info.IsOtherUser) return null;
        try
        {
            using var k = Registry.Users.OpenSubKey($@"{info.Sid}\Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders");
            var raw = k?.GetValue(valueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
            return raw is null ? null : ExpandForUser(raw);
        }
        catch (Exception ex) { Log.Swallowed(ex); return null; }
    }

    /// <summary>Variável de ambiente do usuário da sessão (HKU\SID\Environment).</summary>
    internal static string? UserEnvironment(string name)
    {
        var info = Current;
        if (info is null || !info.IsOtherUser) return null;
        try
        {
            using var k = Registry.Users.OpenSubKey($@"{info.Sid}\Environment");
            var raw = k?.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
            return raw is null ? null : ExpandForUser(raw);
        }
        catch (Exception ex) { Log.Swallowed(ex); return null; }
    }

    /// <summary>Expande %USERPROFILE%, %APPDATA% e %LOCALAPPDATA% com o perfil do usuário da sessão (não o do processo).</summary>
    public static string ExpandForUser(string s)
    {
        var info = Current;
        if (info is { IsOtherUser: true })
        {
            s = ReplaceVar(s, "USERPROFILE", info.ProfilePath);
            s = ReplaceVar(s, "APPDATA", Path.Combine(info.ProfilePath, "AppData", "Roaming"));
            s = ReplaceVar(s, "LOCALAPPDATA", Path.Combine(info.ProfilePath, "AppData", "Local"));
            s = ReplaceVar(s, "HOMEPATH", info.ProfilePath[2..]);
            s = ReplaceVar(s, "USERNAME", info.UserName.Split('\\')[^1]);
        }
        return Environment.ExpandEnvironmentVariables(s);
    }

    private static string ReplaceVar(string s, string name, string value) =>
        s.Replace($"%{name}%", value, StringComparison.OrdinalIgnoreCase);

    // ───────────── WTS ─────────────
    private enum WtsInfoClass { WTSUserName = 5, WTSDomainName = 7 }

    [DllImport("wtsapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool WTSQuerySessionInformationW(IntPtr server, int sessionId, WtsInfoClass cls, out IntPtr buffer, out int bytes);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr memory);

    private static string? QuerySession(int sessionId, WtsInfoClass cls)
    {
        if (!WTSQuerySessionInformationW(IntPtr.Zero, sessionId, cls, out var buf, out _)) return null;
        try { return Marshal.PtrToStringUni(buf); }
        finally { WTSFreeMemory(buf); }
    }
}

/// <summary>
/// Abre um programa SEM privilégio de administrador, como o usuário da sessão. Usado para os desinstaladores
/// registrados em HKCU: qualquer programa sem privilégio consegue gravar ali, então o comando nunca pode
/// herdar o administrador do DeepUninstaller. O truque é criar o processo como "filho" do explorer.exe da
/// sessão — ele herda o token do Explorer (usuário comum, sem elevação).
/// </summary>
public static class UnelevatedLauncher
{
    /// <summary>Inicia a linha de comando como o usuário da sessão. Devolve o processo (para esperar terminar), ou null se ele já terminou.</summary>
    public static Process? Start(string commandLine, string? workingDirectory)
    {
        var explorer = FindShellProcess() ?? throw new InvalidOperationException(L.T("O Explorer (área de trabalho) não está aberto — não dá para rodar o desinstalador sem privilégio de administrador."));
        EnableDebugPrivilege();
        var hParent = OpenProcess(PROCESS_CREATE_PROCESS | PROCESS_QUERY_INFORMATION, false, explorer.Id);
        if (hParent == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error(), L.T("Sem acesso ao Explorer"));
        var attrList = IntPtr.Zero;
        var parentBuf = IntPtr.Zero;
        var env = IntPtr.Zero;
        try
        {
            // Variáveis de ambiente do usuário da sessão (não as do administrador que elevou o DeepUninstaller).
            if (OpenProcessToken(hParent, TOKEN_QUERY | TOKEN_DUPLICATE, out var tok))
            {
                try { if (!CreateEnvironmentBlock(out env, tok, false)) env = IntPtr.Zero; }
                finally { CloseHandle(tok); }
            }

            var size = IntPtr.Zero;
            InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size);
            attrList = Marshal.AllocHGlobal(size);
            if (!InitializeProcThreadAttributeList(attrList, 1, 0, ref size)) throw new Win32Exception(Marshal.GetLastWin32Error());
            parentBuf = Marshal.AllocHGlobal(IntPtr.Size);
            Marshal.WriteIntPtr(parentBuf, hParent);
            if (!UpdateProcThreadAttribute(attrList, 0, (IntPtr)PROC_THREAD_ATTRIBUTE_PARENT_PROCESS, parentBuf, (IntPtr)IntPtr.Size, IntPtr.Zero, IntPtr.Zero))
                throw new Win32Exception(Marshal.GetLastWin32Error());

            var si = new STARTUPINFOEX();
            si.StartupInfo.cb = Marshal.SizeOf<STARTUPINFOEX>();
            si.lpAttributeList = attrList;
            var cwd = !string.IsNullOrEmpty(workingDirectory) && Directory.Exists(workingDirectory) ? workingDirectory : null;
            if (!CreateProcessW(null, new System.Text.StringBuilder(commandLine), IntPtr.Zero, IntPtr.Zero, false,
                    EXTENDED_STARTUPINFO_PRESENT | CREATE_UNICODE_ENVIRONMENT, env, cwd, ref si, out var pi))
                throw new Win32Exception(Marshal.GetLastWin32Error(), L.T("Falha ao iniciar o desinstalador sem privilégio"));
            CloseHandle(pi.hThread);
            try { return Process.GetProcessById(pi.dwProcessId); }
            catch (ArgumentException) { return null; } // já terminou
            finally { CloseHandle(pi.hProcess); }
        }
        finally
        {
            if (attrList != IntPtr.Zero) { DeleteProcThreadAttributeList(attrList); Marshal.FreeHGlobal(attrList); }
            if (parentBuf != IntPtr.Zero) Marshal.FreeHGlobal(parentBuf);
            if (env != IntPtr.Zero) DestroyEnvironmentBlock(env);
            CloseHandle(hParent);
        }
    }

    /// <summary>O explorer.exe da sessão atual (a área de trabalho do usuário).</summary>
    private static Process? FindShellProcess()
    {
        var session = Process.GetCurrentProcess().SessionId;
        var shellWnd = GetShellWindow();
        if (shellWnd != IntPtr.Zero && GetWindowThreadProcessId(shellWnd, out var pid) != 0)
        {
            try { var p = Process.GetProcessById((int)pid); if (p.SessionId == session) return p; }
            catch (Exception ex) { Log.Swallowed(ex); }
        }
        return Process.GetProcessesByName("explorer").FirstOrDefault(p => { try { return p.SessionId == session; } catch { return false; } });
    }

    private static void EnableDebugPrivilege()
    {
        // Necessário para abrir o Explorer de OUTRA conta (UAC com a senha de outro administrador).
        try { Process.EnterDebugMode(); } catch (Exception ex) { Log.Swallowed(ex); }
    }

    private const int PROCESS_CREATE_PROCESS = 0x0080;
    private const int PROCESS_QUERY_INFORMATION = 0x0400;
    private const uint TOKEN_QUERY = 0x0008, TOKEN_DUPLICATE = 0x0002;
    private const int PROC_THREAD_ATTRIBUTE_PARENT_PROCESS = 0x00020000;
    private const uint EXTENDED_STARTUPINFO_PRESENT = 0x00080000;
    private const uint CREATE_UNICODE_ENVIRONMENT = 0x00000400;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFO
    {
        public int cb; public string? lpReserved; public string? lpDesktop; public string? lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2; public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct STARTUPINFOEX { public STARTUPINFO StartupInfo; public IntPtr lpAttributeList; }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION { public IntPtr hProcess, hThread; public int dwProcessId, dwThreadId; }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(int access, bool inherit, int pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr h);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, int flags, ref IntPtr size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool UpdateProcThreadAttribute(IntPtr list, uint flags, IntPtr attr, IntPtr value, IntPtr size, IntPtr prev, IntPtr retSize);

    [DllImport("kernel32.dll")]
    private static extern void DeleteProcThreadAttributeList(IntPtr list);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcessW(string? app, System.Text.StringBuilder cmd, IntPtr pa, IntPtr ta, bool inherit, uint flags,
        IntPtr env, string? cwd, ref STARTUPINFOEX si, out PROCESS_INFORMATION pi);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

    [DllImport("userenv.dll", SetLastError = true)]
    private static extern bool CreateEnvironmentBlock(out IntPtr env, IntPtr token, bool inherit);

    [DllImport("userenv.dll")]
    private static extern bool DestroyEnvironmentBlock(IntPtr env);

    [DllImport("user32.dll")]
    private static extern IntPtr GetShellWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
}
