using DeepUninstaller.Core.Util;

namespace DeepUninstaller.Core.Online;

/// <summary>Ícone para programas que não têm um: favicon do site oficial, depois logo do Wikidata. Fica em cache em disco.</summary>
public static class IconSource
{
    private const int MaxBytes = 400_000;

    public static async Task<string?> FetchAsync(IOnlineClient client, OnlineCache cache, string appName, string? website, string? logoFile, CancellationToken ct)
    {
        var existing = cache.FindIcon(appName);
        if (existing != null) return existing;
        var missKey = "icon-miss:" + TextNorm.Compact(appName);
        if (cache.TryGet<bool>(missKey, out _)) return null;

        var urls = new List<string>();
        if (website != null && Uri.TryCreate(website, UriKind.Absolute, out var u))
            urls.Add($"https://t2.gstatic.com/faviconV2?client=SOCIAL&type=FAVICON&fallback_opts=TYPE,SIZE,URL&url={Uri.EscapeDataString(u.Scheme + "://" + u.Host)}&size=128");
        if (!string.IsNullOrWhiteSpace(logoFile))
            urls.Add($"https://commons.wikimedia.org/wiki/Special:FilePath/{Uri.EscapeDataString(logoFile)}?width=128");

        bool anyReachable = false;
        foreach (var url in urls)
        {
            var r = await client.GetBytesAsync(url, MaxBytes, ct);
            anyReachable |= r.Reachable;
            if (!r.Ok) continue;
            var ext = Sniff(r.Value!);
            if (ext is null) continue;
            try
            {
                Directory.CreateDirectory(cache.IconsFolder);
                var path = Path.Combine(cache.IconsFolder, OnlineCache.IconStem(appName) + ext);
                File.WriteAllBytes(path, r.Value!);
                return path;
            }
            catch (Exception swallowed) { Log.Swallowed(swallowed); }
        }
        if (anyReachable) cache.Set(missKey, true, TimeSpan.FromDays(7));
        return null;
    }

    /// <summary>Só aceita PNG, JPEG ou ICO de verdade (o conteúdo vem da internet: nada de HTML/SVG/scripts).</summary>
    public static string? Sniff(byte[] b)
    {
        if (b.Length < 16) return null;
        if (b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47) return ".png";
        if (b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF) return ".jpg";
        if (b[0] == 0 && b[1] == 0 && b[2] == 1 && b[3] == 0) return ".ico";
        return null;
    }
}
