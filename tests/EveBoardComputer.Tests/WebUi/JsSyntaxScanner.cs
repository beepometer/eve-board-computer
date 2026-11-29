namespace EveBoardComputer.Tests.WebUi;

/// <summary>
/// A cheap structural check of the web page's JavaScript, for machines without node: brackets,
/// strings, comments, regex literals and template literals (with nested <c>${...}</c>) must all
/// open and close in order. It is not a parser: it catches the typo that stops the whole script
/// (one bracket too many or too few, an unclosed string), not wrong code. CI runs
/// <c>node --check</c> for the rest.
/// </summary>
internal static class JsSyntaxScanner
{
    private static readonly HashSet<string> KeywordsBeforeExpression =
        ["return", "typeof", "instanceof", "in", "of", "new", "delete", "void", "throw", "case", "do", "else", "yield", "await"];

    /// <summary>Null when the source is well formed, otherwise the first problem with its line and column.</summary>
    public static string? FindError(string src)
    {
        // Open brackets; '`' is template text and '$' is a ${ ... } inside one
        var stack = new Stack<(char Kind, int At)>();
        var regexAllowed = true;
        var i = 0;

        string Where(int at)
        {
            int line = 1, col = 1;
            for (var k = 0; k < at && k < src.Length; k++)
                if (src[k] == '\n') { line++; col = 1; } else col++;
            return $"line {line}, column {col}";
        }

        while (i < src.Length)
        {
            var c = src[i];

            if (stack.Count > 0 && stack.Peek().Kind == '`')
            {
                if (c == '\\') i += 2;
                else if (c == '`') { stack.Pop(); regexAllowed = false; i++; }
                else if (c == '$' && i + 1 < src.Length && src[i + 1] == '{') { stack.Push(('$', i)); regexAllowed = true; i += 2; }
                else i++;
                continue;
            }

            if (char.IsWhiteSpace(c)) { i++; continue; }

            if (c == '/' && i + 1 < src.Length && src[i + 1] == '/')
            {
                while (i < src.Length && src[i] != '\n') i++;
                continue;
            }
            if (c == '/' && i + 1 < src.Length && src[i + 1] == '*')
            {
                var end = src.IndexOf("*/", i + 2, StringComparison.Ordinal);
                if (end < 0) return $"unclosed comment at {Where(i)}";
                i = end + 2;
                continue;
            }

            if (c is '"' or '\'')
            {
                var start = i++;
                while (true)
                {
                    if (i >= src.Length || src[i] == '\n') return $"unclosed string at {Where(start)}";
                    if (src[i] == '\\') { i += 2; continue; }
                    if (src[i++] == c) break;
                }
                regexAllowed = false;
                continue;
            }

            if (c == '`') { stack.Push(('`', i)); i++; continue; }

            if (c == '/' && regexAllowed)
            {
                var start = i++;
                var inClass = false;
                while (true)
                {
                    if (i >= src.Length || src[i] == '\n') return $"unclosed regular expression at {Where(start)}";
                    var r = src[i];
                    if (r == '\\') { i += 2; continue; }
                    i++;
                    if (r == '[') inClass = true;
                    else if (r == ']') inClass = false;
                    else if (r == '/' && !inClass) break;
                }
                while (i < src.Length && char.IsAsciiLetter(src[i])) i++;
                regexAllowed = false;
                continue;
            }

            if (c is '(' or '[' or '{') { stack.Push((c, i)); regexAllowed = true; i++; continue; }

            if (c is ')' or ']' or '}')
            {
                var want = c switch { ')' => '(', ']' => '[', _ => '{' };
                if (stack.Count == 0) return $"unexpected '{c}' at {Where(i)}: nothing is open";
                var (kind, at) = stack.Pop();
                if (kind != want && !(c == '}' && kind == '$'))
                    return $"unexpected '{c}' at {Where(i)}: '{(kind == '$' ? "${" : kind.ToString())}' from {Where(at)} is still open";
                if (kind == '$') { i++; continue; }   // back in the template text
                regexAllowed = false;
                i++;
                continue;
            }

            if (char.IsLetterOrDigit(c) || c is '_' or '$')
            {
                var start = i;
                var number = char.IsDigit(c);
                while (i < src.Length && (char.IsLetterOrDigit(src[i]) || src[i] is '_' or '$' || number && src[i] == '.')) i++;
                regexAllowed = KeywordsBeforeExpression.Contains(src[start..i]);
                continue;
            }

            // Any other punctuator: an operand comes next, so a '/' starts a regex
            regexAllowed = true;
            i++;
        }

        if (stack.Count > 0)
        {
            var (kind, at) = stack.Peek();
            return kind == '`' ? $"unclosed template literal at {Where(at)}" : $"unclosed '{(kind == '$' ? "${" : kind.ToString())}' at {Where(at)}";
        }
        return null;
    }
}
