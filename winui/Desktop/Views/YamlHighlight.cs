using System.Text.RegularExpressions;

namespace Client.Views;

internal enum YamlToken { Key, String, Number, Constant, Anchor, Punctuation, Comment }

// A line-local YAML colorizer ported from the Tauri editor (src/shared/yaml-outline.ts).
// It never parses the document: an unfinished edit only changes the colors of its own line.
internal static class YamlHighlight
{
    internal readonly record struct Span(int Start, int Length, YamlToken Kind);

    private const RegexOptions Options = RegexOptions.CultureInvariant;
    private static readonly Regex Marker = new(@"^(?:---|\.\.\.)\s*$", Options);
    private static readonly Regex Constant = new(@"^(?:true|false|yes|no|on|off|null|~)$", Options | RegexOptions.IgnoreCase);
    private static readonly Regex Number = new(@"^[-+]?(?:\d[\d_]*(?:\.\d+)?(?:e[-+]?\d+)?|0x[\da-f]+|\.inf|\.nan)$", Options | RegexOptions.IgnoreCase);
    private static readonly Regex Anchor = new(@"^(?:[&*]\S+|!\S*)$", Options);
    private static readonly Regex Block = new(@"^[|>][-+0-9]*$", Options);
    private static readonly Regex KeyColon = new(@":(?=\s|$)", Options);
    private static readonly Regex FlowToken = new(@"""(?:[^""\\]|\\.)*""?|'(?:[^']|'')*'?|[\[\]{},]|[^""'\[\]{},]+", Options);
    private static readonly Regex FlowPair = new(@"^(\s*)([^:]+?)(\s*:)(?=\s|$)(.*)$", Options);

    /// <summary>Colored spans of <paramref name="line"/>, offset by <paramref name="origin"/>.</summary>
    internal static void Line(string line, int origin, List<Span> spans)
    {
        void Add(int start, int length, YamlToken kind)
        {
            if (length > 0) spans.Add(new(origin + start, length, kind));
        }
        if (Marker.IsMatch(line)) { Add(0, line.Length, YamlToken.Punctuation); return; }
        if (line.StartsWith('%')) { Add(0, line.Length, YamlToken.Comment); return; }
        int hash = CommentStart(line);
        int code = hash >= 0 ? hash : line.Length;
        int pos = 0;
        while (pos < code && char.IsWhiteSpace(line[pos])) pos++;
        // Sequence dashes, possibly nested ("- - a").
        while (pos < code && line[pos] == '-' && (pos + 1 == code || char.IsWhiteSpace(line[pos + 1])))
        {
            Add(pos, 1, YamlToken.Punctuation);
            pos++;
            while (pos < code && char.IsWhiteSpace(line[pos])) pos++;
        }
        int end = KeyEnd(line, pos, code);
        if (end >= 0)
        {
            Add(pos, end - pos, YamlToken.Key);
            Add(end, 1, YamlToken.Punctuation);
            pos = end + 1;
        }
        Value(line, pos, code, Add);
        if (hash >= 0) Add(hash, line.Length - hash, YamlToken.Comment);
    }

    /// <summary>Index of a <c>#</c> that starts a comment (outside quotes, after whitespace or at start).</summary>
    private static int CommentStart(string line)
    {
        char quote = '\0';
        for (int i = 0; i < line.Length; i++)
        {
            char ch = line[i];
            if (quote != '\0')
            {
                if (ch == '\\' && quote == '"') i++;
                else if (ch == quote) quote = '\0';
            }
            else if (ch is '"' or '\'')
            {
                // Quotes only open a string at a token boundary.
                if (i == 0 || char.IsWhiteSpace(line[i - 1]) || line[i - 1] is ':' or ',' or '[' or '{' or '-') quote = ch;
            }
            else if (ch == '#' && (i == 0 || char.IsWhiteSpace(line[i - 1])))
                return i;
        }
        return -1;
    }

    /// <summary>Index of the <c>:</c> that ends a mapping key in [from, to), or -1.</summary>
    private static int KeyEnd(string line, int from, int to)
    {
        if (from >= to) return -1;
        char first = line[from];
        if (first is '"' or '\'')
        {
            int i = from + 1;
            while (i < to && line[i] != first) i += line[i] == '\\' && first == '"' ? 2 : 1;
            return i + 1 < to && line[i + 1] == ':' && (i + 2 == to || char.IsWhiteSpace(line[i + 2])) ? i + 1 : -1;
        }
        if (first is '[' or '{') return -1;
        var match = KeyColon.Match(line[from..to]);
        return match.Success ? from + match.Index : -1;
    }

    private static void Value(string line, int from, int to, Action<int, int, YamlToken> add)
    {
        while (from < to && char.IsWhiteSpace(line[from])) from++;
        while (to > from && char.IsWhiteSpace(line[to - 1])) to--;
        if (from >= to) return;
        var value = line[from..to];
        if (value[0] is '[' or '{') { Flow(line, from, value, add); return; }
        var kind = Constant.IsMatch(value) ? YamlToken.Constant
            : Number.IsMatch(value) ? YamlToken.Number
            : Anchor.IsMatch(value) ? YamlToken.Anchor
            : Block.IsMatch(value) ? YamlToken.Punctuation
            : YamlToken.String;
        add(from, to - from, kind);
    }

    // Flow collections: color punctuation, quoted strings and inline keys.
    private static void Flow(string line, int origin, string text, Action<int, int, YamlToken> add)
    {
        foreach (Match token in FlowToken.Matches(text))
        {
            int at = origin + token.Index;
            char first = token.Value[0];
            if (first is '"' or '\'') add(at, token.Length, YamlToken.String);
            else if (token.Length == 1 && first is '[' or ']' or '{' or '}' or ',') add(at, 1, YamlToken.Punctuation);
            else if (FlowPair.Match(token.Value) is { Success: true } pair)
            {
                add(at + pair.Groups[2].Index, pair.Groups[2].Length, YamlToken.Key);
                add(at + pair.Groups[3].Index, pair.Groups[3].Length, YamlToken.Punctuation);
                Value(line, at + pair.Groups[4].Index, at + pair.Groups[4].Index + pair.Groups[4].Length, add);
            }
            else Value(line, at, at + token.Length, add);
        }
    }

    internal static void Check()
    {
        static string Render(string line)
        {
            var spans = new List<Span>();
            Line(line, 0, spans);
            return string.Join(" ", spans.Select(s => $"{s.Kind}:{line.Substring(s.Start, s.Length)}"));
        }
        var cases = new (string Line, string Expected)[]
        {
            ("mixed-port: 7890", "Key:mixed-port Punctuation:: Number:7890"),
            ("  enable: true # on", "Key:enable Punctuation:: Constant:true Comment:# on"),
            ("  - DOMAIN-SUFFIX,example.com,DIRECT", "Punctuation:- String:DOMAIN-SUFFIX,example.com,DIRECT"),
            ("url: \"https://a.test/#x\"", "Key:url Punctuation:: String:\"https://a.test/#x\""),
            ("- {name: a, port: 443}", "Punctuation:- Punctuation:{ Key:name Punctuation:: String:a Punctuation:, Key:port Punctuation:: Number:443 Punctuation:}"),
            ("base: &defaults", "Key:base Punctuation:: Anchor:&defaults"),
            ("'quoted: key': ~", "Key:'quoted: key' Punctuation:: Constant:~"),
            ("# only a comment", "Comment:# only a comment"),
            ("script: |", "Key:script Punctuation:: Punctuation:|"),
            ("---", "Punctuation:---"),
        };
        foreach (var (line, expected) in cases)
            if (Render(line) is var actual && actual != expected)
                throw new InvalidOperationException($"YAML highlight of '{line}' was '{actual}', expected '{expected}'.");
    }
}
