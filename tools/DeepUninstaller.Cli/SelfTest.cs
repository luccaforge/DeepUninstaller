using DeepUninstaller.Core.Actions;
using DeepUninstaller.Core.Inventory;
using DeepUninstaller.Core.Matching;
using DeepUninstaller.Core.Models;
using DeepUninstaller.Core.Orphans;
using DeepUninstaller.Core.Scanners;
using DeepUninstaller.Core.Util;
using Microsoft.Win32;

/// <summary>
/// Teste de ponta a ponta com um programa FALSO espalhado pelo sistema (só áreas do usuário/HKCU):
/// instala → varre → move para a quarentena DE VERDADE → confere → restaura → confere → limpa.
/// </summary>
public static class SelfTest
{
    const string Name = "DUTeste Fantasma";
    const string Pub = "DUTesteStudio";
    const string UninstKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\DUTesteFantasma";

    static string Install => Path.Combine(KnownDirs.LocalPrograms, Name);
    static string Exe => Path.Combine(Install, "DUTesteFantasma.exe");

    static readonly List<string> Fails = new();
    static void Check(bool ok, string what) { Console.WriteLine((ok ? "  OK   " : "  FALHA ") + what); if (!ok) Fails.Add(what); }

    public static async Task<int> Run()
    {
        var expectedPaths = new[]
        {
            Install,
            Path.Combine(KnownDirs.Roaming, Name),
            Path.Combine(KnownDirs.LocalLow, Pub),                // pasta do fabricante que fica vazia
            Path.Combine(KnownDirs.Documents, Name),
            Path.Combine(KnownDirs.StartMenuPrograms, Name),
        };
        var decoys = new[]
        {
            Path.Combine(KnownDirs.Roaming, "Fantasma"),          // nome parcial: NÃO pode ser achado
            Path.Combine(KnownDirs.Roaming, "DUTeste Fantasma Pro Outro"), // só "contém": pode aparecer, mas nunca pré-marcado
        };
        Cleanup(expectedPaths, decoys);
        try
        {
            Console.WriteLine("1) Criando programa falso...");
            Directory.CreateDirectory(Install);
            File.WriteAllBytes(Exe, new byte[] { 0x4D, 0x5A });
            File.WriteAllText(Path.Combine(Install, "unins000.exe"), "x");
            Directory.CreateDirectory(Path.Combine(Install, "data")); File.WriteAllText(Path.Combine(Install, "data", "a.pak"), "pak");
            Directory.CreateDirectory(Path.Combine(KnownDirs.Roaming, Name)); File.WriteAllText(Path.Combine(KnownDirs.Roaming, Name, "config.ini"), "x=1");
            Directory.CreateDirectory(Path.Combine(KnownDirs.LocalLow, Pub, Name)); File.WriteAllText(Path.Combine(KnownDirs.LocalLow, Pub, Name, "save.dat"), "save");
            Directory.CreateDirectory(Path.Combine(KnownDirs.Documents, Name)); File.WriteAllText(Path.Combine(KnownDirs.Documents, Name, "perfil.txt"), "p");
            foreach (var d in decoys) { Directory.CreateDirectory(d); File.WriteAllText(Path.Combine(d, "nao-apagar.txt"), "!"); }
            using (var k = Registry.CurrentUser.CreateSubKey(UninstKey))
            {
                k.SetValue("DisplayName", Name); k.SetValue("Publisher", Pub); k.SetValue("DisplayVersion", "1.2.3");
                k.SetValue("InstallLocation", Install); k.SetValue("UninstallString", $"\"{Path.Combine(Install, "unins000.exe")}\"");
                k.SetValue("DisplayIcon", Exe + ",0");
            }
            using (var k = Registry.CurrentUser.CreateSubKey(@"Software\" + Name)) k.SetValue("Volume", 7, RegistryValueKind.DWord);
            using (var k = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run")) k.SetValue("DUTesteFantasma", $"\"{Exe}\" --tray");
            using (var k = Registry.CurrentUser.CreateSubKey(@"Software\Classes\dutestefantasma\shell\open\command")) k.SetValue("", $"\"{Exe}\" \"%1\"");
            using (var k = Registry.CurrentUser.CreateSubKey(@"Software\Classes\dutestefantasma")) k.SetValue("URL Protocol", "");
            Directory.CreateDirectory(Path.Combine(KnownDirs.StartMenuPrograms, Name));
            dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!)!;
            var sc = shell.CreateShortcut(Path.Combine(KnownDirs.StartMenuPrograms, Name, Name + ".lnk"));
            sc.TargetPath = Exe; sc.Save();

            Console.WriteLine("2) Inventário e varredura...");
            var apps = InventoryService.LoadAll();
            var app = apps.FirstOrDefault(a => a.Name == Name);
            Check(app != null, "programa falso aparece no inventário");
            if (app == null) return 1;
            var ev = EvidenceBuilder.Build(app, apps);
            var findings = await ScanEngine.RunAsync(ev);
            foreach (var f in findings) Console.WriteLine("     " + (f.SuggestedSelected ? "[x] " : "[ ] ") + f);

            bool Found(string p) => findings.Any(f => f.Path.Equals(p, StringComparison.OrdinalIgnoreCase) && f.SuggestedSelected);
            foreach (var p in expectedPaths) Check(Found(p), "encontrado e pré-marcado: " + p);
            Check(findings.Any(f => f.Kind == FindingKind.RegistryKey && f.Path.EndsWith(@"\Software\" + Name) && f.SuggestedSelected), "chave HKCU\\Software\\" + Name);
            Check(findings.Any(f => f.Kind == FindingKind.RegistryKey && f.Path.EndsWith(UninstKey) && f.SuggestedSelected), "entrada de desinstalação");
            Check(findings.Any(f => f.Kind == FindingKind.RegistryValue && f.ValueName == "DUTesteFantasma" && f.SuggestedSelected), "valor Run (inicialização)");
            Check(findings.Any(f => f.Kind == FindingKind.RegistryKey && f.Path.EndsWith(@"Classes\dutestefantasma") && f.SuggestedSelected), "protocolo dutestefantasma://");
            // "Fantasma" é uma palavra do nome: pode aparecer como Atenção (como os saves "Zomboid"), mas nunca pré-marcada.
            Check(!findings.Any(f => f.Path.Equals(decoys[0], StringComparison.OrdinalIgnoreCase) && (f.SuggestedSelected || f.Risk == RiskLevel.Safe)),
                  "isca “Fantasma” não é pré-marcada nem marcada como Segura");
            Check(!findings.Any(f => f.Path.Equals(decoys[1], StringComparison.OrdinalIgnoreCase) && f.SuggestedSelected), "isca “... Pro Outro” não pré-marcada");
            Check(!findings.Any(f => f.SuggestedSelected && f.Risk != RiskLevel.Safe), "nada que não seja Seguro vem pré-marcado");

            Console.WriteLine("3) Quarentena REAL dos itens pré-marcados...");
            var selected = findings.Where(f => f.SuggestedSelected).ToList();
            var session = QuarantineManager.Execute(Name, selected, dryRun: false);
            foreach (var i in session.Items.Where(i => i.Status != ItemStatus.Done)) Console.WriteLine($"     {i.StatusLabel}: {i.DisplayPath} — {i.Error}");
            Check(session.Items.All(i => i.Status == ItemStatus.Done), $"todos os {session.Items.Count} itens foram para a quarentena");
            foreach (var p in expectedPaths) Check(!Directory.Exists(p), "sumiu: " + p);
            Check(!RegUtil.Exists(@"HKCU\" + UninstKey), "entrada de desinstalação sumiu");
            Check(RegUtil.GetString(@"HKCU\Software\Microsoft\Windows\CurrentVersion\Run", "DUTesteFantasma") == null, "valor Run sumiu");
            Check(Directory.Exists(decoys[0]) && Directory.Exists(decoys[1]), "iscas intactas");
            Check(!InventoryService.LoadAll().Any(a => a.Name == Name), "programa não aparece mais no inventário");

            Console.WriteLine("4) Restaurando...");
            var reloaded = QuarantineManager.ListSessions().First(s => s.Id == session.Id);
            var errors = QuarantineManager.Restore(reloaded);
            foreach (var e in errors) Console.WriteLine("     " + e);
            Check(errors.Count == 0, "restauração sem erros");
            Check(File.ReadAllText(Path.Combine(KnownDirs.LocalLow, Pub, Name, "save.dat")) == "save", "save voltou com o conteúdo");
            Check(File.Exists(Path.Combine(Install, "data", "a.pak")), "pasta de instalação voltou");
            Check(RegUtil.GetString(@"HKCU\Software\Microsoft\Windows\CurrentVersion\Run", "DUTesteFantasma")?.Contains("--tray") == true, "valor Run voltou");
            Check(Registry.CurrentUser.OpenSubKey(@"Software\" + Name)?.GetValue("Volume") is int v && v == 7, "valor DWORD voltou");
            Check(InventoryService.LoadAll().Any(a => a.Name == Name), "programa voltou ao inventário");
            Check(!Directory.Exists(reloaded.Folder), "sessão restaurada foi limpa da quarentena");
        }
        catch (Exception ex) { Check(false, "exceção: " + ex); }
        finally { Cleanup(expectedPaths, decoys); }

        await PortableSection();
        await GhostSection();

        Console.WriteLine(Fails.Count == 0 ? "\nAUTOTESTE: TUDO OK" : $"\nAUTOTESTE: {Fails.Count} FALHA(S)");
        return Fails.Count == 0 ? 0 : 1;
    }

    // ---------------- Programa SOLTO falso (pasta sem instalação) ----------------

    const string PName = "DUSolto Fantasminha";

    static async Task PortableSection()
    {
        Console.WriteLine("\n5) Programa solto falso (pasta sem instalação)...");
        var root = Path.Combine(Path.GetTempPath(), "DUSoltoRoot");
        var folder = Path.Combine(root, PName);
        var roaming = Path.Combine(KnownDirs.Roaming, PName);
        var regKey = @"Software\" + PName;
        void Clean()
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch (Exception swallowed) { Log.Swallowed(swallowed); }
            try { if (Directory.Exists(roaming)) Directory.Delete(roaming, true); } catch (Exception swallowed) { Log.Swallowed(swallowed); }
            try { Registry.CurrentUser.DeleteSubKeyTree(regKey, false); } catch (Exception swallowed) { Log.Swallowed(swallowed); }
        }
        Clean();
        try
        {
            Directory.CreateDirectory(folder);
            File.WriteAllBytes(Path.Combine(folder, "DUSoltoFantasminha.exe"), new byte[] { 0x4D, 0x5A, 0, 0 });
            File.WriteAllText(Path.Combine(folder, "dados.bin"), "x");
            Directory.CreateDirectory(roaming); File.WriteAllText(Path.Combine(roaming, "cfg.ini"), "a=1");
            using (var k = Registry.CurrentUser.CreateSubKey(regKey)) k.SetValue("Opcao", 3, RegistryValueKind.DWord);

            var apps = InventoryService.LoadAll();
            var portable = PortableInventory.Load(apps, new[] { root });
            var app = portable.FirstOrDefault(a => string.Equals(a.InstallLocation, folder, StringComparison.OrdinalIgnoreCase));
            Check(app != null, "programa solto é encontrado na pasta extra");
            if (app == null) return;
            Check(app.Source == AppSource.Portatil && app.Name == PName, $"nome e origem corretos (“{app.Name}”)");

            var ev = EvidenceBuilder.Build(app, apps.Concat(portable).ToList());
            var findings = await ScanEngine.RunAsync(ev);
            bool Sel(string p) => findings.Any(f => f.Path.Equals(p, StringComparison.OrdinalIgnoreCase) && f.SuggestedSelected);
            Check(Sel(folder), "pasta do programa solto vem pré-marcada");
            Check(Sel(roaming), "sobra em AppData\\Roaming vem pré-marcada");
            Check(findings.Any(f => f.Kind == FindingKind.RegistryKey && f.Path.EndsWith(@"Software\" + PName) && f.SuggestedSelected), "chave do registro vem pré-marcada");

            var selected = findings.Where(f => f.SuggestedSelected).ToList();
            var session = QuarantineManager.Execute(PName, selected, dryRun: false);
            Check(session.Items.All(i => i.Status == ItemStatus.Done), $"{session.Items.Count} itens para a quarentena");
            Check(!Directory.Exists(folder) && !Directory.Exists(roaming) && !RegUtil.Exists(@"HKCU\" + regKey), "pasta, sobra e chave sumiram");

            var errors = QuarantineManager.Restore(QuarantineManager.ListSessions().First(s => s.Id == session.Id));
            Check(errors.Count == 0, "restauração sem erros");
            Check(File.Exists(Path.Combine(folder, "DUSoltoFantasminha.exe")) && File.Exists(Path.Combine(roaming, "cfg.ini")), "arquivos voltaram");
            Check(Registry.CurrentUser.OpenSubKey(regKey)?.GetValue("Opcao") is int o && o == 3, "chave do registro voltou");
        }
        catch (Exception ex) { Check(false, "exceção (solto): " + ex); }
        finally { Clean(); }
    }

    // ---------------- Programa já REMOVIDO (fantasma) ----------------

    const string GName = "DUGhost Omega App";
    const string GUninstKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\DUGhostOmegaApp";

    static async Task GhostSection()
    {
        Console.WriteLine("\n6) Programa já removido (só sobras)...");
        var roaming = Path.Combine(KnownDirs.Roaming, GName);
        var regKey = @"Software\" + GName;
        void Clean()
        {
            try { if (Directory.Exists(roaming)) Directory.Delete(roaming, true); } catch (Exception swallowed) { Log.Swallowed(swallowed); }
            try { Registry.CurrentUser.DeleteSubKeyTree(regKey, false); } catch (Exception swallowed) { Log.Swallowed(swallowed); }
            try { Registry.CurrentUser.DeleteSubKeyTree(GUninstKey, false); } catch (Exception swallowed) { Log.Swallowed(swallowed); }
        }
        Clean();
        try
        {
            // O programa "foi desinstalado": a pasta dele não existe, mas a entrada de desinstalação e as sobras ficaram.
            using (var k = Registry.CurrentUser.CreateSubKey(GUninstKey))
            {
                k.SetValue("DisplayName", GName); k.SetValue("Publisher", "DUGhostStudio");
                k.SetValue("InstallLocation", @"C:\DUGhostOmegaNaoExiste\App");
                k.SetValue("UninstallString", "\"C:\\DUGhostOmegaNaoExiste\\App\\unins000.exe\"");
            }
            Directory.CreateDirectory(roaming); File.WriteAllText(Path.Combine(roaming, "save1.dat"), "progresso");
            using (var k = Registry.CurrentUser.CreateSubKey(regKey)) k.SetValue("Volume", 5, RegistryValueKind.DWord);

            var apps = InventoryService.LoadAll();
            // O Windows ainda lista a entrada quebrada como "instalada": o programa é reconhecido como removido (não vivo).
            Check(apps.Any(a => a.Name == GName && OrphanFinder.IsBrokenEntry(a)), "a entrada de desinstalação quebrada é reconhecida como programa que já sumiu");
            var results = await OrphanFinder.FindAsync(apps, new List<InstalledApp>());
            var r = results.FirstOrDefault(x => x.Name == GName);
            Check(r != null, "sobras do programa removido são encontradas");
            if (r == null) return;
            Check(r.Findings.Any(f => f.Kind == FindingKind.RegistryKey && f.Path.EndsWith("DUGhostOmegaApp")), "entrada de desinstalação quebrada listada");
            Check(r.Findings.Any(f => f.Path.Equals(roaming, StringComparison.OrdinalIgnoreCase)), "pasta de sobras em Roaming listada");
            Check(r.Findings.Any(f => f.Kind == FindingKind.RegistryKey && f.Path.EndsWith(@"Software\" + GName)), "chave de sobras listada");
            Check(!r.Findings.Any(f => f.SuggestedSelected), "NADA vem pré-marcado nas sobras de programa removido");
            Check(r.Findings.Where(f => f.Path.Equals(roaming, StringComparison.OrdinalIgnoreCase)).All(f => f.Risk != RiskLevel.Safe || f.Category == FindingCategory.Saves),
                  "pasta de dados do programa removido é tratada como possível save (Atenção)");

            // O usuário marca só o que é do fantasma e remove de verdade.
            var mine = r.Findings.Where(f => f.Path.Contains("DUGhost", StringComparison.OrdinalIgnoreCase) && !f.IsBlocked).ToList();
            var session = QuarantineManager.Execute(GName, mine, dryRun: false);
            Check(session.Items.All(i => i.Status == ItemStatus.Done), $"{session.Items.Count} itens para a quarentena");
            Check(!Directory.Exists(roaming) && !RegUtil.Exists(@"HKCU\" + GUninstKey) && !RegUtil.Exists(@"HKCU\" + regKey), "sobras sumiram");

            var errors = QuarantineManager.Restore(QuarantineManager.ListSessions().First(s => s.Id == session.Id));
            Check(errors.Count == 0, "restauração sem erros");
            Check(File.ReadAllText(Path.Combine(roaming, "save1.dat")) == "progresso", "o save voltou com o conteúdo");
            Check(RegUtil.Exists(@"HKCU\" + GUninstKey), "entrada de desinstalação voltou");
        }
        catch (Exception ex) { Check(false, "exceção (fantasma): " + ex); }
        finally { Clean(); }
    }

    static void Cleanup(string[] paths, string[] decoys)
    {
        foreach (var p in paths.Concat(decoys)) try { if (Directory.Exists(p)) Directory.Delete(p, true); } catch (Exception swallowed) { Log.Swallowed(swallowed); }
        foreach (var k in new[] { UninstKey, @"Software\" + Name, @"Software\Classes\dutestefantasma" })
            try { Registry.CurrentUser.DeleteSubKeyTree(k, false); } catch (Exception swallowed) { Log.Swallowed(swallowed); }
        try { using var r = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true); r?.DeleteValue("DUTesteFantasma", false); } catch (Exception swallowed) { Log.Swallowed(swallowed); }
    }
}
