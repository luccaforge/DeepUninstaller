using System.Text.Json;
using System.Text.RegularExpressions;
using DeepUninstaller.Core.Util;

namespace DeepUninstaller.Core.Online;

public sealed record WikidataInfo(string Id, string Label, string? Description, string? Website, string? Developer, string? LogoFile);

/// <summary>Wikidata: confirma que o nome é de um programa/jogo conhecido e traz site oficial, desenvolvedora e logo. Envia só o nome do programa.</summary>
public static partial class WikidataSource
{
    private sealed record Cached(bool Found, WikidataInfo? Info);

    [GeneratedRegex(@"video game|\bgame\b|software|application|\bapp\b|program|utility|browser|editor|launcher|emulator|\btool\b|player|suite|client|\bos\b|driver", RegexOptions.IgnoreCase)]
    private static partial Regex SoftwareRx();

    private const string Api = "https://www.wikidata.org/w/api.php";

    /// <summary>null = não achou (ou sem internet). Respostas "não achei" ficam no cache por 30 dias; falhas de rede não.</summary>
    public static async Task<WikidataInfo?> LookupAsync(IOnlineClient client, OnlineCache cache, string appName, CancellationToken ct)
    {
        var keyName = TextNorm.Compact(appName);
        if (keyName.Length < 4) return null;
        var cacheKey = "wikidata:" + keyName;
        if (cache.TryGet<Cached>(cacheKey, out var hit) && hit != null) return hit.Info;

        var variants = TextNorm.NameVariants(appName).Where(v => v.Length >= 4).ToHashSet();
        var search = await client.GetStringAsync($"{Api}?action=wbsearchentities&search={Uri.EscapeDataString(Clean(appName))}&language=en&uselang=en&type=item&format=json&limit=6", ct);
        if (!search.Ok) return search.Reachable ? Remember(cache, cacheKey, null) : null;

        string? id = null, label = null, desc = null;
        try
        {
            using var doc = JsonDocument.Parse(search.Value!);
            if (doc.RootElement.TryGetProperty("search", out var arr))
                foreach (var e in arr.EnumerateArray())
                {
                    var l = e.TryGetProperty("label", out var lv) ? lv.GetString() : null;
                    var d = e.TryGetProperty("description", out var dv) ? dv.GetString() : null;
                    if (l is null || d is null) continue;
                    // O rótulo tem que ser (praticamente) o nome do programa e a descrição tem que ser de software/jogo.
                    if (!variants.Contains(TextNorm.Compact(l)) || !SoftwareRx().IsMatch(d)) continue;
                    id = e.GetProperty("id").GetString(); label = l; desc = d;
                    break;
                }
        }
        catch { return null; }
        if (id is null) return Remember(cache, cacheKey, null);

        var ent = await client.GetStringAsync($"{Api}?action=wbgetentities&ids={id}&props=claims&format=json", ct);
        if (!ent.Ok) return ent.Reachable ? null : null;

        string? website = null, logo = null, devId = null;
        try
        {
            using var doc = JsonDocument.Parse(ent.Value!);
            var claims = doc.RootElement.GetProperty("entities").GetProperty(id).GetProperty("claims");
            website = FirstString(claims, "P856");
            logo = FirstString(claims, "P154");
            devId = FirstEntityId(claims, "P178") ?? FirstEntityId(claims, "P123");
        }
        catch (Exception swallowed) { Log.Swallowed(swallowed); }

        string? developer = null;
        if (devId != null)
        {
            var dev = await client.GetStringAsync($"{Api}?action=wbgetentities&ids={devId}&props=labels&languages=en&format=json", ct);
            if (dev.Ok)
            {
                try
                {
                    using var doc = JsonDocument.Parse(dev.Value!);
                    developer = doc.RootElement.GetProperty("entities").GetProperty(devId).GetProperty("labels").GetProperty("en").GetProperty("value").GetString();
                }
                catch (Exception swallowed) { Log.Swallowed(swallowed); }
            }
        }

        var info = new WikidataInfo(id, label!, desc, SafeUrl(website), developer, logo);
        return Remember(cache, cacheKey, info);
    }

    private static WikidataInfo? Remember(OnlineCache cache, string key, WikidataInfo? info)
    {
        cache.Set(key, new Cached(info != null, info));
        return info;
    }

    /// <summary>Tira versão e texto entre parênteses para a busca.</summary>
    private static string Clean(string name)
    {
        var s = Regex.Replace(name, @"\([^)]*\)|\[[^\]]*\]", " ");
        s = Regex.Replace(s, @"\bv?\d+([.,_]\d+)+\b", " ");
        return Regex.Replace(s, @"\s+", " ").Trim();
    }

    private static string? SafeUrl(string? url) =>
        url != null && Uri.TryCreate(url, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttps || u.Scheme == Uri.UriSchemeHttp) ? u.ToString() : null;

    private static string? FirstString(JsonElement claims, string prop)
    {
        if (!claims.TryGetProperty(prop, out var arr)) return null;
        foreach (var c in arr.EnumerateArray())
            try { var v = c.GetProperty("mainsnak").GetProperty("datavalue").GetProperty("value"); if (v.ValueKind == JsonValueKind.String) return v.GetString(); } catch (Exception swallowed) { Log.Swallowed(swallowed); }
        return null;
    }

    private static string? FirstEntityId(JsonElement claims, string prop)
    {
        if (!claims.TryGetProperty(prop, out var arr)) return null;
        foreach (var c in arr.EnumerateArray())
            try { return c.GetProperty("mainsnak").GetProperty("datavalue").GetProperty("value").GetProperty("id").GetString(); } catch (Exception swallowed) { Log.Swallowed(swallowed); }
        return null;
    }
}
