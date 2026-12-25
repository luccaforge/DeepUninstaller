using DeepUninstaller.Core.Util;
using System.Diagnostics;
using System.Windows;
using DeepUninstaller.Core.Actions;
using Microsoft.Win32;

namespace DeepUninstaller.App;

/// <summary>"Exportar relatório": pergunta onde salvar (HTML ou CSV) e abre o arquivo.</summary>
static class ReportExport
{
    public static void Save(Window owner, IReadOnlyList<QuarantineSession> sessions)
    {
        var dlg = new SaveFileDialog
        {
            Title = L.T("Salvar o relatório da remoção"), FileName = RemovalReport.DefaultFileName(sessions, DateTime.Now),
            Filter = L.T("Página HTML (*.html)|*.html|Planilha CSV (*.csv)|*.csv"), AddExtension = true, DefaultExt = ".html",
        };
        if (dlg.ShowDialog(owner) != true) return;
        try
        {
            RemovalReport.Save(dlg.FileName, sessions);
            // Pelo Explorer, para o navegador ou a planilha não abrirem como administrador.
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dlg.FileName}\"") { UseShellExecute = true });
        }
        catch (Exception ex) { App.LogCrash(ex); Dialog.Info(owner, L.T("Não consegui salvar"), ex.Message, DialogKind.Warning); }
    }
}
