using System.Text;

namespace DeepUninstaller.Core.Util;

/// <summary>Nó de um arquivo KeyValues/VDF da Valve (appmanifest, libraryfolders).</summary>
public sealed class VdfNode
{
    public Dictionary<string, string> Values { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, VdfNode> Children { get; } = new(StringComparer.OrdinalIgnoreCase);

    public string? Get(string key) => Values.TryGetValue(key, out var v) ? v : null;
    public VdfNode? Node(string key) => Children.TryGetValue(key, out var n) ? n : null;
}

public static class Vdf
{
    public static VdfNode Parse(string text)
    {
        var tokens = Tokenize(text).ToList();
        int i = 0;
        var root = new VdfNode();
        ParseBody(tokens, ref i, root, topLevel: true);
        return root;
    }

    public static VdfNode? TryParseFile(string path)
    {
        try { return Parse(File.ReadAllText(path)); } catch { return null; }
    }

    private static void ParseBody(List<(bool brace, string text)> t, ref int i, VdfNode node, bool topLevel)
    {
        while (i < t.Count)
        {
            var tok = t[i];
            if (tok.brace && tok.text == "}") { i++; if (!topLevel) return; continue; }
            if (tok.brace) { i++; continue; }
            var key = tok.text;
            i++;
            if (i >= t.Count) break;
            var next = t[i];
            if (next.brace && next.text == "{")
            {
                i++;
                var child = new VdfNode();
                ParseBody(t, ref i, child, topLevel: false);
                node.Children[key] = child;
            }
            else if (!next.brace)
            {
                node.Values[key] = next.text;
                i++;
                // condicional opcional: "key" "value" [$WIN32]
                if (i < t.Count && !t[i].brace && t[i].text.StartsWith("[$")) i++;
            }
        }
    }

    private static IEnumerable<(bool brace, string text)> Tokenize(string s)
    {
        int i = 0;
        while (i < s.Length)
        {
            char c = s[i];
            if (char.IsWhiteSpace(c)) { i++; continue; }
            if (c == '/' && i + 1 < s.Length && s[i + 1] == '/')
            {
                while (i < s.Length && s[i] != '\n') i++;
                continue;
            }
            if (c is '{' or '}') { yield return (true, c.ToString()); i++; continue; }
            if (c == '"')
            {
                i++;
                var sb = new StringBuilder();
                while (i < s.Length && s[i] != '"')
                {
                    if (s[i] == '\\' && i + 1 < s.Length)
                    {
                        var n = s[i + 1];
                        sb.Append(n switch { 'n' => '\n', 't' => '\t', '\\' => '\\', '"' => '"', _ => n });
                        i += 2;
                        continue;
                    }
                    sb.Append(s[i++]);
                }
                i++; // fecha aspas
                yield return (false, sb.ToString());
                continue;
            }
            var start = i;
            while (i < s.Length && !char.IsWhiteSpace(s[i]) && s[i] is not ('{' or '}' or '"')) i++;
            yield return (false, s[start..i]);
        }
    }
}
