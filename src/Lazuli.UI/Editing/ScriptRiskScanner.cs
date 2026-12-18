using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Lazuli.UI.Editing;

public sealed record ScriptRiskFinding(string Category, string Indicator, string Lines, string Detail);
public sealed record ScriptInspection(string Sha256, IReadOnlyList<ScriptRiskFinding> Findings);

/// <summary>Read-only lexical scan. It never evaluates Lua and deliberately reports indicators, not verdicts.</summary>
public static class ScriptRiskScanner
{
    private static readonly Regex UrlPattern = new("https?://[^\\s\\\"'<>]+", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Dictionary<string, (string Category, string Detail)> Indicators = new(StringComparer.OrdinalIgnoreCase)
    {
        ["loadstring"] = ("Remote/dynamic code", "Can compile source text at runtime."),
        ["load"] = ("Dynamic code", "Can compile source text at runtime."),
        ["HttpGet"] = ("Network", "Requests data over HTTP."),
        ["HttpPost"] = ("Network", "Sends data over HTTP."),
        ["GetAsync"] = ("Network", "Requests data over HTTP."),
        ["PostAsync"] = ("Network", "Sends data over HTTP."),
        ["RequestAsync"] = ("Network", "Makes an HTTP request."),
        ["request"] = ("Network", "May make an executor HTTP request."),
        ["http_request"] = ("Network", "May make an executor HTTP request."),
        ["readfile"] = ("File access", "Reads a local file through an executor API."),
        ["writefile"] = ("File access", "Writes a local file through an executor API."),
        ["appendfile"] = ("File access", "Appends to a local file through an executor API."),
        ["delfile"] = ("File access", "Deletes a local file through an executor API."),
        ["makefolder"] = ("File access", "Creates a local folder through an executor API."),
        ["listfiles"] = ("File access", "Lists local files through an executor API."),
        ["isfile"] = ("File access", "Checks whether a local file exists through an executor API."),
        ["isfolder"] = ("File access", "Checks whether a local folder exists through an executor API."),
        ["delfolder"] = ("File access", "Deletes a local folder through an executor API."),
        ["loadfile"] = ("Dynamic code", "Loads and may execute source from a local file."),
        ["dofile"] = ("Dynamic code", "Loads and executes source from a local file."),
        ["FireServer"] = ("Remote calls", "Invokes a Roblox remote from the client."),
        ["InvokeServer"] = ("Remote calls", "Invokes a Roblox remote from the client."),
        ["getgenv"] = ("Executor environment", "Accesses an executor-specific environment."),
        ["getfenv"] = ("Executor environment", "Reads a function environment."),
        ["getrenv"] = ("Executor environment", "Accesses the Roblox environment through an executor API."),
        ["getsenv"] = ("Executor environment", "Reads a script environment through an executor API."),
        ["gethui"] = ("Executor environment", "Accesses an executor-provided UI container."),
        ["getgc"] = ("Executor environment", "Enumerates runtime objects through an executor API."),
        ["hookfunction"] = ("Executor environment", "Replaces or intercepts a function through an executor API."),
        ["newcclosure"] = ("Executor environment", "Creates an executor-specific function wrapper."),
        ["identifyexecutor"] = ("Executor environment", "Queries the executor identity."),
        ["queue_on_teleport"] = ("Executor environment", "Queues code for a later teleport session."),
        ["setclipboard"] = ("Executor environment", "Writes to the system clipboard."),
    };

    public static ScriptInspection Analyze(string source)
    {
        source ??= "";
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(source)));
        var linesByIndicator = new Dictionary<string, SortedSet<int>>(StringComparer.OrdinalIgnoreCase);
        var urlLines = new Dictionary<string, SortedSet<int>>(StringComparer.OrdinalIgnoreCase);
        var line = 1;
        for (var i = 0; i < source.Length;)
        {
            if (source[i] == '\n') { line++; i++; continue; }
            if (char.IsWhiteSpace(source[i])) { i++; continue; }

            if (source[i] == '-' && i + 1 < source.Length && source[i + 1] == '-')
            {
                i += 2;
                if (TryLongOpen(source, i, out var level, out var content))
                    i = SkipLong(source, content, level, ref line);
                else
                    while (i < source.Length && source[i] != '\n') i++;
                continue;
            }

            if (source[i] is '\'' or '"')
            {
                var quote = source[i++];
                var startLine = line;
                var value = new StringBuilder();
                while (i < source.Length && source[i] != quote)
                {
                    if (source[i] == '\\' && i + 1 < source.Length) { value.Append(source[i + 1]); i += 2; continue; }
                    if (source[i] == '\n') line++;
                    value.Append(source[i++]);
                }
                if (i < source.Length) i++;
                AddUrls(value.ToString(), startLine, urlLines);
                continue;
            }

            if (source[i] == '[' && TryLongOpen(source, i, out var stringLevel, out var stringContent))
            {
                var startLine = line;
                var end = FindLongClose(source, stringContent, stringLevel);
                var text = end < 0 ? source[stringContent..] : source[stringContent..(end - stringLevel - 2)];
                AddUrls(text, startLine, urlLines);
                i = end < 0 ? source.Length : SkipLong(source, stringContent, stringLevel, ref line);
                continue;
            }

            if (char.IsLetter(source[i]) || source[i] == '_')
            {
                var start = i++;
                while (i < source.Length && (char.IsLetterOrDigit(source[i]) || source[i] == '_')) i++;
                var word = source[start..i];
                if (Indicators.ContainsKey(word))
                {
                    if (!linesByIndicator.TryGetValue(word, out var set)) linesByIndicator[word] = set = [];
                    set.Add(line);
                }
                continue;
            }

            i++;
        }

        var findings = new List<ScriptRiskFinding>();
        foreach (var (indicator, lines) in linesByIndicator.OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase))
        {
            var meta = Indicators[indicator];
            findings.Add(new(meta.Category, indicator, FormatLines(lines), meta.Detail));
        }
        foreach (var (host, lines) in urlLines.OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase))
            findings.Add(new("External address", host, FormatLines(lines), "Found in a string literal. The scanner did not contact this address."));

        return new(hash, findings);
    }

    private static string FormatLines(SortedSet<int> lines) => string.Join(", ", lines.Take(12)) + (lines.Count > 12 ? ", …" : "");

    private static void AddUrls(string value, int line, Dictionary<string, SortedSet<int>> results)
    {
        var cursor = 0;
        var currentLine = line;
        foreach (Match match in UrlPattern.Matches(value))
        {
            while (cursor < match.Index)
                if (value[cursor++] == '\n') currentLine++;
            var candidate = match.Value.TrimEnd('.', ',', ';', ')', ']', '}');
            if (Uri.TryCreate(candidate, UriKind.Absolute, out var uri))
            {
                if (!results.TryGetValue(uri.Host, out var lines)) results[uri.Host] = lines = [];
                lines.Add(currentLine);
            }
            cursor = match.Index + match.Length;
        }
    }

    private static bool TryLongOpen(string text, int start, out int level, out int contentStart)
    {
        level = 0; contentStart = 0;
        if (start >= text.Length || text[start] != '[') return false;
        var i = start + 1;
        while (i < text.Length && text[i] == '=') { level++; i++; }
        if (i >= text.Length || text[i] != '[') return false;
        contentStart = i + 1;
        return true;
    }

    private static int FindLongClose(string text, int from, int level) =>
        text.IndexOf("]" + new string('=', level) + "]", from, StringComparison.Ordinal);

    private static int SkipLong(string text, int contentStart, int level, ref int line)
    {
        var close = FindLongClose(text, contentStart, level);
        var end = close < 0 ? text.Length : close + level + 2;
        for (var i = contentStart; i < end; i++) if (text[i] == '\n') line++;
        return end;
    }
}
