using DeepUninstaller.Core.Inventory;
using DeepUninstaller.Core.Matching;
using DeepUninstaller.Core.Models;
using DeepUninstaller.Core.Util;

namespace DeepUninstaller.Core.Online;

/// <summary>
/// Junta as fontes da internet. Só o NOME do programa (e o id da loja) é usado; nada do seu PC é enviado.
/// Tudo o que volta é tratado como não confiável: caminhos passam por PathTemplate e depois por ProtectionList/RiskClassifier.
/// </summary>
public sealed class OnlineEnricher
{
    private readonly IOnlineClient _client;
    public OnlineCache Cache { get; }

    public OnlineEnricher(IOnlineClient? client = null, OnlineCache? cache = null)
    {
        _client = client ?? new HttpOnlineClient();
        Cache = cache ?? new OnlineCache();
    }

    /// <summary>Acrescenta evidências ao <paramref name="ev"/> e devolve linhas para o cartão de evidências. Nunca lança exceção (exceto cancelamento).</summary>
    public async Task<List<string>> EnrichAsync(InstalledApp app, Evidence ev, IProgress<string>? progress, CancellationToken ct)
    {
        var lines = new List<string>();
        if (app.IsGhost || TextNorm.Compact(app.Name).Length < 4) return lines;
        try
        {
            // 1) Lista pública de saves/configs de jogos (baixada uma vez; a consulta é local).
            if (app.IsGame || app.IsPortable)
            {
                bool ready = LudusaviSource.HasAnyIndex(Cache);
                if (!LudusaviSource.HasFreshIndex(Cache))
                {
                    using var dl = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    dl.CancelAfter(TimeSpan.FromSeconds(120));
                    try { ready = await LudusaviSource.EnsureIndexAsync(_client, Cache, progress, dl.Token); }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested) { ready = LudusaviSource.HasAnyIndex(Cache); }
                }
                if (ready)
                {
                    var game = await Task.Run(() => LudusaviSource.Find(Cache, app), ct);
                    if (game != null)
                    {
                        var paths = LudusaviSource.ToPaths(game, app);
                        ev.OnlinePaths.AddRange(paths);
                        if (paths.Count > 0)
                        {
                            lines.Add(L.F($"Lista pública de saves (PCGamingWiki): {paths.Count} local(is) conhecido(s) de “{game.Name}”"));
                            ev.OnlineSources.Add("PCGamingWiki");
                        }
                    }
                }
            }

            // 2) Wikidata: identidade, site oficial, desenvolvedora e logo.
            using var q = CancellationTokenSource.CreateLinkedTokenSource(ct);
            q.CancelAfter(TimeSpan.FromSeconds(10));
            WikidataInfo? wd = null;
            try { wd = await WikidataSource.LookupAsync(_client, Cache, app.Name, q.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            if (wd != null)
            {
                app.WebsiteUrl ??= wd.Website;
                if (!string.IsNullOrWhiteSpace(wd.Developer))
                {
                    foreach (var t in TextNorm.PublisherVariants(wd.Developer)) ev.OnlineDeveloperTokens.Add(t);
                    // Sem fabricante conhecido localmente: a desenvolvedora vira o fabricante (para achar a pasta "Estúdio\Jogo").
                    if (string.IsNullOrWhiteSpace(app.Publisher)) foreach (var t in ev.OnlineDeveloperTokens) ev.PublisherTokens.Add(t);
                }
                lines.Add($"Wikidata: {wd.Label}{(wd.Developer != null ? " — " + wd.Developer : "")}");
                ev.OnlineSources.Add("Wikidata");
                if (app.OnlineIconPath is null && Cache.FindIcon(app.Name) is { } icon) app.OnlineIconPath = icon;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception swallowed) { Log.Swallowed(swallowed); }
        return lines;
    }

    /// <summary>Busca um ícone para um programa que não tem. Devolve o caminho do arquivo em cache ou null.</summary>
    public async Task<string?> GetIconAsync(InstalledApp app, CancellationToken ct)
    {
        try
        {
            var cached = Cache.FindIcon(app.Name);
            if (cached != null) return cached;
            if (TextNorm.Compact(app.Name).Length < 4 || app.IsGhost) return null;
            var wd = await WikidataSource.LookupAsync(_client, Cache, app.Name, ct);
            if (wd is null) return null;
            app.WebsiteUrl ??= wd.Website;
            return await IconSource.FetchAsync(_client, Cache, app.Name, wd.Website, wd.LogoFile, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { return null; }
    }
}
