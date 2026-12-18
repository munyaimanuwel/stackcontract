using System.Text.RegularExpressions;

namespace StackContract.Env;

public static class EnvParser
{
    private static readonly Regex ValidKeyPattern = new(
        "^[A-Za-z_][A-Za-z0-9_.-]*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static EnvFile ParseFile(string path)
    {
        if (!File.Exists(path)) return new EnvFile();
        return Parse(File.ReadAllText(path));
    }

    public static EnvFile Parse(string content)
    {
        var file = new EnvFile();
        if (string.IsNullOrEmpty(content)) return file;

        if (content[0] == '\uFEFF')
            content = content[1..];

        using var reader = new StringReader(content);
        var openQuote = '\0';
        string? rawLine;
        while ((rawLine = reader.ReadLine()) is not null)
        {
            if (openQuote != '\0')
            {
                if (HasClosingQuote(rawLine, 0, openQuote))
                    openQuote = '\0';
                continue;
            }

            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;

            if (line.Length > 6 &&
                line.StartsWith("export", StringComparison.OrdinalIgnoreCase) &&
                char.IsWhiteSpace(line[6]))
            {
                line = line[6..].TrimStart();
            }

            var eq = line.IndexOf('=');
            var key = (eq >= 0 ? line[..eq] : line).Trim();
            if (!ValidKeyPattern.IsMatch(key)) continue;

            file.Keys.Add(key);

            if (eq >= 0)
            {
                var valuePart = line[(eq + 1)..].TrimStart();
                if (valuePart.Length > 0 && (valuePart[0] == '"' || valuePart[0] == '\''))
                {
                    var quote = valuePart[0];
                    if (!HasClosingQuote(valuePart, 1, quote))
                        openQuote = quote;
                }
            }
        }

        return file;
    }

    private static bool HasClosingQuote(string text, int startIndex, char quote)
    {
        var allowEscape = quote == '"';
        for (var i = startIndex; i < text.Length; i++)
        {
            var c = text[i];
            if (allowEscape && c == '\\')
            {
                i++;
                continue;
            }

            if (c == quote)
                return true;
        }

        return false;
    }
}
