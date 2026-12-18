using System.Text.RegularExpressions;

namespace Lazuli.UI.Editing;

public sealed record LuauIssue(int Line, string Message);
public sealed record LuauFunction(string Name, int Line, int Offset);
public sealed record LuauEditorReport(IReadOnlyList<LuauIssue> Issues, IReadOnlyList<LuauFunction> Functions);

/// <summary>
/// Fast structural checks for the editor. This is intentionally not a replacement for the Luau parser/analyzer.
/// It checks lexical closures and block/bracket balance without executing the document.
/// </summary>
public static class LuauEditorAnalysis
{
    private static readonly Regex FunctionName = new(@"^\s*([A-Za-z_][A-Za-z0-9_]*(?:[.:][A-Za-z_][A-Za-z0-9_]*)*)", RegexOptions.Compiled);

    public static LuauEditorReport Analyze(string source, CancellationToken cancellationToken = default)
    {
        source ??= "";
        var issues = new List<LuauIssue>();
        var functions = new List<LuauFunction>();
        var blockStack = new List<(string Kind, int Line)>();
        var bracketStack = new List<(string Kind, int Line)>();
        var tokens = LuaScan.Tokens(source, cancellationToken: cancellationToken);
        var lineCursor = 0;
        var currentLine = 1;

        foreach (var token in tokens)
        {
            cancellationToken.ThrowIfCancellationRequested();
            while (lineCursor < token.Start)
                if (source[lineCursor++] == '\n') currentLine++;
            var line = currentLine;
            if (token.IsWord)
            {
                if (token.Text == "function")
                {
                    var lineEnd = source.IndexOf('\n', token.Start);
                    if (lineEnd < 0) lineEnd = source.Length;
                    var restStart = Math.Min(token.Start + token.Text.Length, lineEnd);
                    var matchEnd = Math.Min(lineEnd, restStart + 256);
                    var match = FunctionName.Match(source[restStart..matchEnd]);
                    var name = match.Success ? match.Groups[1].Value : $"(anonymous, line {line})";
                    functions.Add(new(name, line, token.Start));
                }

                if (token.Text is "function" or "if" or "do" or "repeat") blockStack.Add((token.Text, line));
                else if (token.Text == "until")
                {
                    if (blockStack.Count > 0 && blockStack[^1].Kind == "repeat") blockStack.RemoveAt(blockStack.Count - 1);
                    else issues.Add(new(line, "`until` has no matching `repeat`."));
                }
                else if (token.Text == "end")
                {
                    if (blockStack.Count > 0 && blockStack[^1].Kind is "function" or "if" or "do") blockStack.RemoveAt(blockStack.Count - 1);
                    else issues.Add(new(line, "`end` has no matching `function`, `if` or `do`."));
                }
                else if ((token.Text is "else" or "elseif") && !blockStack.Any(x => x.Kind == "if"))
                    issues.Add(new(line, $"`{token.Text}` has no open `if`."));
                continue;
            }

            if (token.Text is "(" or "[" or "{") bracketStack.Add((token.Text, line));
            else if (token.Text is ")" or "]" or "}")
            {
                var expected = token.Text switch { ")" => "(", "]" => "[", _ => "{" };
                if (bracketStack.Count == 0 || bracketStack[^1].Kind != expected)
                    issues.Add(new(line, $"Unmatched closing `{token.Text}`."));
                else bracketStack.RemoveAt(bracketStack.Count - 1);
            }
        }

        var endState = LuaScan.StateAt(source, source.Length, cancellationToken);
        if (endState == LuaState.String) issues.Add(new(Math.Max(1, 1 + CountNewlines(source, source.Length, cancellationToken)), "String is not closed."));
        else if (endState == LuaState.Comment && HasUnclosedLongComment(source, cancellationToken))
            issues.Add(new(Math.Max(1, 1 + CountNewlines(source, source.Length, cancellationToken)), "Long comment is not closed."));

        foreach (var open in bracketStack)
        {
            cancellationToken.ThrowIfCancellationRequested();
            issues.Add(new(open.Line, $"`{open.Kind}` is not closed."));
        }
        foreach (var open in blockStack)
        {
            cancellationToken.ThrowIfCancellationRequested();
            issues.Add(new(open.Line, $"`{open.Kind}` block is not closed."));
        }

        return new(issues.OrderBy(x => x.Line).ToList(), functions);
    }

    private static int CountNewlines(string text, int offset, CancellationToken cancellationToken)
    {
        var count = 0;
        for (var i = 0; i < Math.Min(offset, text.Length); i++)
        {
            if ((i & 0x3fff) == 0) cancellationToken.ThrowIfCancellationRequested();
            if (text[i] == '\n') count++;
        }
        return count;
    }

    private static bool HasUnclosedLongComment(string source, CancellationToken cancellationToken)
    {
        for (var i = 0; i < source.Length;)
        {
            if ((i & 0x3fff) == 0) cancellationToken.ThrowIfCancellationRequested();
            if (source[i] is '\'' or '"')
            {
                var quote = source[i++];
                while (i < source.Length && source[i] != quote && source[i] != '\n')
                {
                    if (source[i] == '\\' && i + 1 < source.Length) i++;
                    i++;
                }
                if (i < source.Length && source[i] == quote) i++;
                continue;
            }
            if (source[i] == '-' && i + 1 < source.Length && source[i + 1] == '-')
            {
                i += 2;
                if (TryLongOpen(source, i, out var commentLevel, out var content))
                {
                    var close = source.IndexOf("]" + new string('=', commentLevel) + "]", content, StringComparison.Ordinal);
                    if (close < 0) return true;
                    i = close + commentLevel + 2;
                }
                else
                {
                    var end = source.IndexOf('\n', i);
                    i = end < 0 ? source.Length : end + 1;
                }
                continue;
            }
            if (TryLongOpen(source, i, out var stringLevel, out var stringContent))
            {
                var close = source.IndexOf("]" + new string('=', stringLevel) + "]", stringContent, StringComparison.Ordinal);
                if (close < 0) return false;
                i = close + stringLevel + 2;
                continue;
            }
            i++;
        }
        return false;
    }

    private static bool TryLongOpen(string source, int start, out int level, out int content)
    {
        level = 0; content = 0;
        if (start >= source.Length || source[start] != '[') return false;
        var i = start + 1;
        while (i < source.Length && source[i] == '=') { level++; i++; }
        if (i >= source.Length || source[i] != '[') return false;
        content = i + 1;
        return true;
    }
}
