using System.Globalization;
using System.Text;

namespace WindowsAppClassifier;

internal sealed class SteamKeyValues : Dictionary<string, object>
{
    internal SteamKeyValues() : base(StringComparer.OrdinalIgnoreCase)
    {
    }

    internal string? Text(string key) =>
        TryGetValue(key, out var value) ? value as string : null;

    internal SteamKeyValues? Section(string key) =>
        TryGetValue(key, out var value) ? value as SteamKeyValues : null;

    internal static bool TryId(string? text, out uint value) =>
        uint.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value) && value != 0;

    internal static SteamKeyValues ParseText(string text)
    {
        using var input = new StringReader(text);
        return ReadObject(input, nested: false, depth: 0);
    }

    private static SteamKeyValues ReadObject(StringReader input, bool nested, int depth)
    {
        if (depth > 32)
        {
            throw new InvalidDataException("Steam text KeyValues nesting is too deep.");
        }

        var result = new SteamKeyValues();
        while (true)
        {
            var token = NextToken(input);
            if (token == (nested ? '}' : -1))
            {
                return result;
            }
            if (token != '"')
            {
                throw new InvalidDataException("Expected a quoted Steam KeyValues key.");
            }

            var name = ReadQuoted(input);
            result[name] = NextToken(input) switch
            {
                '{' => ReadObject(input, nested: true, depth + 1),
                '"' => ReadQuoted(input),
                _ => throw new InvalidDataException("Expected a Steam KeyValues value.")
            };
        }
    }

    private static int NextToken(StringReader input)
    {
        var token = input.Read();
        while (token >= 0)
        {
            if (token == '/' && input.Peek() == '/')
            {
                input.ReadLine();
            }
            else if (!char.IsWhiteSpace((char)token) && token != '\uFEFF')
            {
                break;
            }

            token = input.Read();
        }
        return token;
    }

    private static string ReadQuoted(StringReader input)
    {
        var text = new StringBuilder();
        for (var character = input.Read(); character >= 0; character = input.Read())
        {
            if (character == '"')
            {
                return text.ToString();
            }
            if (character == '\\' && input.Peek() is '\\' or '"')
            {
                character = input.Read();
            }
            text.Append((char)character);
        }

        throw new InvalidDataException("Unterminated Steam KeyValues string.");
    }
}
