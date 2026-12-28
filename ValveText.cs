using System.Text;

namespace QcModelMaker;

internal readonly record struct Token(string Value, int Start, int End, bool Quoted)
{
    public bool Is(string value) => !Quoted && Value.Equals(value, StringComparison.OrdinalIgnoreCase);
}

internal static class ValveText
{
    // Source uses literal backslashes in quoted paths, including before the closing quote.
    public static List<Token> Read(string text, bool escapedQuotes = false)
    {
        var tokens = new List<Token>();
        for (int i = 0; i < text.Length;)
        {
            if (char.IsWhiteSpace(text[i]) || text[i] == '\uFEFF') { i++; continue; }
            if (text.AsSpan(i).StartsWith("//"))
            {
                while (i < text.Length && text[i] != '\n') i++;
                continue;
            }
            if (text.AsSpan(i).StartsWith("/*"))
            {
                int end = text.IndexOf("*/", i + 2, StringComparison.Ordinal);
                i = end < 0 ? text.Length : end + 2;
                continue;
            }
            int start = i;
            if (text[i] == '"')
            {
                i++;
                var value = new StringBuilder();
                while (i < text.Length && text[i] != '"')
                {
                    if (escapedQuotes && text[i] == '\\' && i + 1 < text.Length &&
                        (text[i + 1] == '"' || text[i + 1] == '\\')) i++;
                    value.Append(text[i++]);
                }
                if (i == text.Length) throw new InvalidDataException("Unterminated quoted string.");
                tokens.Add(new(value.ToString(), start, ++i, true));
            }
            else if (text[i] is '{' or '}')
            {
                tokens.Add(new(text[i++].ToString(), start, i, false));
            }
            else
            {
                while (i < text.Length && !char.IsWhiteSpace(text[i]) && text[i] is not ('{' or '}' or '"'))
                    i++;
                tokens.Add(new(text[start..i], start, i, false));
            }
        }
        return tokens;
    }

    public static string Rewrite(string text, IEnumerable<(int Start, int End, string Text)> edits)
    {
        var result = new StringBuilder();
        int current = 0;
        foreach (var edit in edits.OrderBy(edit => edit.Start))
        {
            result.Append(text.AsSpan(current, edit.Start - current)).Append(edit.Text);
            current = edit.End;
        }
        return result.Append(text.AsSpan(current)).ToString();
    }
}

internal sealed class KeyValues
{
    private readonly Dictionary<string, KeyValues> children = new(StringComparer.OrdinalIgnoreCase);
    private KeyValues(string? value = null) => Value = value;
    public string? Value { get; }
    public KeyValues? this[string key] => children.GetValueOrDefault(key);
    public IEnumerable<KeyValuePair<string, KeyValues>> Children => children;
    public string? Get(string key) => this[key]?.Value;

    public static KeyValues Parse(string text)
    {
        var tokens = ValveText.Read(text, escapedQuotes: true);
        int index = 0;
        return ReadBlock(tokens, ref index, false);
    }

    private static KeyValues ReadBlock(List<Token> tokens, ref int index, bool nested)
    {
        var block = new KeyValues();
        while (index < tokens.Count)
        {
            Token key = tokens[index++];
            if (key.Is("}") && nested) return block;
            if (!key.Quoted && key.Value.StartsWith('[')) continue;
            if (index >= tokens.Count || key.Is("{") || key.Is("}"))
                throw new InvalidDataException("Invalid KeyValues block.");
            Token value = tokens[index++];
            block.children[key.Value] = value.Is("{") ? ReadBlock(tokens, ref index, true) : new KeyValues(value.Value);
        }
        if (nested) throw new InvalidDataException("Unclosed KeyValues block.");
        return block;
    }
}
