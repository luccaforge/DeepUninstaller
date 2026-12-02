using System.Diagnostics;
using System.Windows;
using DeepUninstaller.Core.Online;
using DeepUninstaller.Core.Util;

namespace DeepUninstaller.App;

/// <summary>Atualização automática: ao abrir, procura uma versão nova no GitHub e pergunta se o usuário quer atualizar.</summary>
public partial class MainWindow
{
    private bool _loadingUpdateSwitch;
    private bool _updating;

    private static System.Version CurrentVersion =>
        typeof(MainWindow).Assembly.GetName().Version is { } v ? new System.Version(v.Major, v.Minor, Math.Max(v.Build, 0)) : new System.Version(1, 0, 0);

    private void InitUpdateSwitch()
    {
        _loadingUpdateSwitch = true;
        UpdateBox.IsChecked = !App.Settings.UpdatePromptDisabled;
        _loadingUpdateSwitch = false;
    }

    private void Update_Changed(object sender, RoutedEventArgs e)
    {
        if (_loadingUpdateSwitch) return;
        App.Settings.UpdatePromptDisabled = UpdateBox.IsChecked != true;
        App.Settings.Save();
    }

    /// <summary>Chamado uma vez ao abrir. Falha de rede nunca atrapalha: só não avisa.</summary>
    private async Task CheckForUpdateAsync()
    {
        if (App.Settings.UpdatePromptDisabled || _updating) return;
        try
        {
            var client = new HttpOnlineClient();
            var info = await UpdateChecker.CheckAsync(client, CurrentVersion, CancellationToken.None);
            if (info == null || App.Settings.UpdatePromptDisabled) return;

            var notes = info.Notes.Trim();
            if (notes.Length > 600) notes = notes[..600].TrimEnd() + "…";
            var msg = $"Está disponível o DeepUninstaller {info.Version.ToString(3)} (você usa a {CurrentVersion.ToString(3)}).";
            if (notes.Length > 0) msg += "\n\n" + notes;
            msg += "\n\nAtualizar agora? O programa fecha e o instalador abre para concluir.";

            var yes = Dialog.ConfirmWithOption(this, "Atualização disponível", msg, "Não mostrar novamente", out var dontShow,
                "Atualizar agora", "Continuar na versão atual");
            if (dontShow)
            {
                App.Settings.UpdatePromptDisabled = true;
                App.Settings.Save();
                InitUpdateSwitch();   // a chave "Avisar de atualizações" mostra o que foi salvo; dá para religar lá
            }
            if (yes) await InstallUpdateAsync(info, client);
        }
        catch (Exception ex) { Log.Warn("Verificação de atualização falhou", ex); }
    }

    private async Task InstallUpdateAsync(UpdateInfo info, IOnlineClient client)
    {
        _updating = true;
        var old = Title;
        try
        {
            Title = "Baixando a atualização…";
            var file = await UpdateChecker.DownloadAsync(client, info, CancellationToken.None);
            if (file == null)
            {
                Dialog.Info(this, "Não consegui atualizar",
                    "O download falhou ou o arquivo não passou na verificação de integridade. Nada foi alterado. Tente de novo mais tarde ou baixe a versão nova em " + info.PageUrl,
                    DialogKind.Warning);
                return;
            }
            Process.Start(new ProcessStartInfo(file) { UseShellExecute = true });
            Application.Current.Shutdown();   // o instalador também fecha o programa, mas assim a atualização não espera por ele
        }
        catch (Exception ex)
        {
            Log.Warn("Atualização falhou", ex);
            Dialog.Info(this, "Não consegui atualizar", ex.Message, DialogKind.Warning);
        }
        finally { Title = old; _updating = false; }
    }
}
