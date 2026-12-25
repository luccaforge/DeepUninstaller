using System.Diagnostics;
using System.Windows;
using DeepUninstaller.Core.Online;
using DeepUninstaller.Core.Util;

namespace DeepUninstaller.App;

/// <summary>Atualização automática: ao abrir, procura uma versão nova no GitHub e pergunta se o usuário quer atualizar.</summary>
public partial class MainWindow
{
    private bool _updating;

    private static System.Version CurrentVersion =>
        typeof(MainWindow).Assembly.GetName().Version is { } v ? new System.Version(v.Major, v.Minor, Math.Max(v.Build, 0)) : new System.Version(1, 0, 0);

    private void Update_Changed(object sender, RoutedEventArgs e)
    {
        if (_loadingSettings) return;
        App.Settings.UpdatePromptDisabled = UpdateBox.IsChecked != true;
        App.Settings.Save();
    }

    /// <summary>Chamado uma vez ao abrir, e só com "Consultar a internet" ligado. Falha de rede nunca atrapalha: só não avisa.</summary>
    private async Task CheckForUpdateAsync()
    {
        if (!App.Settings.OnlineEnabled || App.Settings.UpdatePromptDisabled || _updating) return;
        try
        {
            var client = new HttpOnlineClient();
            var info = await UpdateChecker.CheckAsync(client, CurrentVersion, CancellationToken.None);
            if (info == null || App.Settings.UpdatePromptDisabled) return;

            var notes = info.Notes.Trim();
            if (notes.Length > 600) notes = notes[..600].TrimEnd() + "…";
            var msg = L.F($"Está disponível o DeepUninstaller {info.Version.ToString(3)} (você usa a {CurrentVersion.ToString(3)}).");
            if (notes.Length > 0) msg += "\n\n" + notes;
            msg += L.T("\n\nAtualizar agora? O programa fecha e o instalador abre para concluir.");

            var yes = Dialog.ConfirmWithOption(this, L.T("Atualização disponível"), msg, L.T("Não mostrar novamente"), out var dontShow,
                L.T("Atualizar agora"), L.T("Continuar na versão atual"));
            if (dontShow)
            {
                App.Settings.UpdatePromptDisabled = true;
                App.Settings.Save();
                LoadSettingsPage();   // a chave "Avisar de atualizações" mostra o que foi salvo; dá para religar lá
            }
            if (!yes) return;
            if (info.Sha256 is null)
            {
                // Sem a impressão digital do arquivo não dá para saber se ele chegou íntegro: não instala sozinho.
                if (Dialog.Confirm(this, L.T("Baixe pela página oficial"), L.T("O GitHub não informou como conferir este arquivo, então não vou instalá-lo sozinho. Quer abrir a página da versão nova?"), L.T("Abrir a página")))
                    Process.Start(new ProcessStartInfo("explorer.exe", $"\"{info.PageUrl}\"") { UseShellExecute = true });
                return;
            }
            await InstallUpdateAsync(info, client);
        }
        catch (Exception ex) { Log.Warn("Verificação de atualização falhou", ex); }
    }

    private async Task InstallUpdateAsync(UpdateInfo info, IOnlineClient client)
    {
        _updating = true;
        var old = Title;
        try
        {
            Title = L.T("Baixando a atualização…");
            var file = await UpdateChecker.DownloadAsync(client, info, CancellationToken.None);
            if (file == null)
            {
                Dialog.Info(this, L.T("Não consegui atualizar"),
                    L.T("O download falhou ou o arquivo não passou na verificação de integridade. Nada foi alterado. Tente de novo mais tarde ou baixe a versão nova em ") + info.PageUrl,
                    DialogKind.Warning);
                return;
            }
            // Travado contra troca desde a conferência até o instalador estar rodando.
            using (var locked = UpdateChecker.OpenVerified(file, info.Sha256!))
            {
                if (locked is null) throw new System.IO.IOException(L.T("O instalador baixado foi alterado antes de abrir."));
                using var started = Process.Start(new ProcessStartInfo(file) { UseShellExecute = true });
            }
            _exiting = true;
            Application.Current.Shutdown();   // o instalador também fecha o programa, mas assim a atualização não espera por ele
        }
        catch (Exception ex)
        {
            Log.Warn("Atualização falhou", ex);
            Dialog.Info(this, L.T("Não consegui atualizar"), ex.Message, DialogKind.Warning);
        }
        finally { Title = old; _updating = false; }
    }
}
