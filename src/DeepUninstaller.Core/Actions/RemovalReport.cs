using System.Net;
using System.Text;
using DeepUninstaller.Core.Models;
using DeepUninstaller.Core.Util;

namespace DeepUninstaller.Core.Actions;

/// <summary>Relatório de uma ou mais remoções, para guardar ou enviar: HTML (para ler) ou CSV (para planilha).</summary>
public static class RemovalReport
{
    public static string DefaultFileName(IReadOnlyList<QuarantineSession> sessions, DateTime now)
    {
        var name = sessions.Count == 1 ? sessions[0].AppName : L.F($"{sessions.Count} programas");
        name = string.Concat(name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c)).Trim();
        if (name.Length > 60) name = name[..60].Trim();
        return $"DeepUninstaller - {name} - {now:yyyy-MM-dd HHmm}";
    }

    /// <summary>Grava no formato da extensão (.csv ou .html).</summary>
    public static void Save(string file, IReadOnlyList<QuarantineSession> sessions)
    {
        var csv = Path.GetExtension(file).Equals(".csv", StringComparison.OrdinalIgnoreCase);
        // BOM: sem ele o Excel abre os acentos errados.
        File.WriteAllText(file, csv ? Csv(sessions) : Html(sessions, DateTime.Now), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
    }

    public static string Csv(IReadOnlyList<QuarantineSession> sessions)
    {
        var sb = new StringBuilder();
        void Row(params string?[] cells) => sb.AppendJoin(';', cells.Select(Cell)).Append("\r\n");
        Row(L.T("Programa"), L.T("Data"), L.T("Tipo"), L.T("Categoria"), L.T("Item"), L.T("Tamanho (bytes)"), L.T("Situação"), L.T("Erro"));
        foreach (var s in sessions)
            foreach (var i in s.Items)
                Row(s.AppName, s.CreatedLabel, i.KindLabel, Labels.Of(i.Category), i.DisplayPath, i.Size.ToString(), i.StatusLabel, i.Error);
        return sb.ToString();
    }

    /// <summary>Aspas quando precisa; células que o Excel leria como fórmula (=, +, -, @) ganham um apóstrofo.</summary>
    internal static string Cell(string? v)
    {
        v ??= "";
        if (v.Length > 0 && "=+-@\t\r".Contains(v[0])) v = "'" + v;
        return v.IndexOfAny(new[] { ';', '"', '\n', '\r' }) >= 0 ? "\"" + v.Replace("\"", "\"\"") + "\"" : v;
    }

    public static string Html(IReadOnlyList<QuarantineSession> sessions, DateTime now)
    {
        static string E(string? s) => WebUtility.HtmlEncode(s ?? "");
        var title = sessions.Count == 1 ? L.F($"Remoção de {sessions[0].AppName}") : L.F($"Remoção de {sessions.Count} programas");
        var sb = new StringBuilder();
        sb.Append("<!DOCTYPE html><html><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width,initial-scale=1\"><title>").Append(E(title)).Append("</title><style>")
          .Append("body{font:15px/1.5 'Segoe UI',system-ui,sans-serif;max-width:1100px;margin:32px auto;padding:0 20px;color:#1c2330;background:#fff}h1{font-size:26px;margin:0 0 4px}h2{font-size:19px;margin:32px 0 4px}")
          .Append(".m{color:#5b6577}table{border-collapse:collapse;width:100%;margin-top:12px}th,td{text-align:left;padding:7px 10px;border-bottom:1px solid #e3e7ee;vertical-align:top}th{font-size:12px;color:#5b6577}")
          .Append("td.p{font-family:Consolas,monospace;font-size:13px;word-break:break-all}td.n{white-space:nowrap}.f{color:#b42318}@media(prefers-color-scheme:dark){body{background:#0f1420;color:#e6e9ef}th,td{border-color:#263042}.m,th{color:#98a2b3}.f{color:#ff8a80}}</style></head><body>");
        sb.Append("<h1>").Append(E(title)).Append("</h1><p class=\"m\">").Append(E(L.F($"Relatório do DeepUninstaller gerado em {now:dd/MM/yyyy HH:mm}"))).Append("</p>");
        foreach (var s in sessions)
        {
            if (sessions.Count > 1) sb.Append("<h2>").Append(E(s.AppName)).Append("</h2>");
            var simulated = s.Items.Count(i => i.Status == ItemStatus.Simulated);
            var restored = s.Items.Count(i => i.Status == ItemStatus.Restored);
            var facts = new List<string> { s.CreatedLabel };
            if (s.DryRun) facts.Add(L.F($"SIMULAÇÃO: nada foi alterado ({simulated} itens)"));
            else
            {
                facts.Add(L.F($"{s.DoneCount} item(ns) na quarentena"));
                facts.Add(s.SizeLabel);
                if (restored > 0) facts.Add(L.F($"{restored} restaurado(s)"));
                if (s.FailedCount > 0) facts.Add($"{s.FailedCount} falha(s)");
            }
            sb.Append("<p class=\"m\">").Append(E(string.Join("  •  ", facts))).Append("</p>");
            if (s.Items.Count == 0) { sb.Append("<p>").Append(E(L.T("Nenhum item foi removido."))).Append("</p>"); continue; }
            sb.Append("<table><thead><tr>");
            foreach (var h in new[] { L.T("Tipo"), L.T("Item"), L.T("Tamanho"), L.T("Situação") }) sb.Append("<th>").Append(E(h)).Append("</th>");
            sb.Append("</tr></thead><tbody>");
            foreach (var i in s.Items)
            {
                sb.Append("<tr><td class=\"n\">").Append(E(i.KindLabel)).Append("</td><td class=\"p\">").Append(E(i.DisplayPath)).Append("</td><td class=\"n\">")
                  .Append(E(i.Size > 0 ? Format.Bytes(i.Size) : "")).Append("</td><td").Append(i.Status == ItemStatus.Failed ? " class=\"f\"" : "").Append('>')
                  .Append(E(i.StatusLabel + (i.Error != null ? ": " + i.Error : ""))).Append("</td></tr>");
            }
            sb.Append("</tbody></table>");
        }
        return sb.Append("</body></html>").ToString();
    }
}
