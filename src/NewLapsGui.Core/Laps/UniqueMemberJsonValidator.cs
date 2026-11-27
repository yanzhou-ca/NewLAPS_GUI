using System.Collections.Generic;

namespace NewLapsGui.Core.Laps;

/// <summary>
/// Rejects duplicate JSON object members before JavaScriptSerializer can silently retain the last
/// value. This is a structural scan, not a second deserializer: member names are compared after
/// JSON escape decoding, and objects nested inside arrays are checked recursively.
/// </summary>
internal static class UniqueMemberJsonValidator
{
    private const int MaxDepth = 64;

    public static void Validate(string json)
    {
        int position = 0;
        ValidateValue(json, ref position, 0);
        SkipWhitespace(json, ref position);
        if (position != json.Length)
        {
            throw DuplicateMemberException();
        }
    }

    private static void ValidateValue(string json, ref int position, int depth)
    {
        SkipWhitespace(json, ref position);
        if (position >= json.Length || depth > MaxDepth)
        {
            throw MalformedJsonException();
        }

        switch (json[position])
        {
            case '{':
                if (depth >= MaxDepth)
                {
                    throw MalformedJsonException();
                }

                ValidateObject(json, ref position, depth + 1);
                return;
            case '[':
                if (depth >= MaxDepth)
                {
                    throw MalformedJsonException();
                }

                ValidateArray(json, ref position, depth + 1);
                return;
            case '"':
                SkipString(json, ref position);
                return;
            case 't':
                ValidateLiteral(json, ref position, "true");
                return;
            case 'f':
                ValidateLiteral(json, ref position, "false");
                return;
            case 'n':
                ValidateLiteral(json, ref position, "null");
                return;
            default:
                if (json[position] == '-' || char.IsDigit(json[position]))
                {
                    SkipNumber(json, ref position);
                    return;
                }

                throw MalformedJsonException();
        }
    }

    private static void ValidateObject(string json, ref int position, int depth)
    {
        position++;
        var members = new HashSet<string>(StringComparer.Ordinal);
        SkipWhitespace(json, ref position);
        if (Take(json, ref position, '}'))
        {
            return;
        }

        while (true)
        {
            SkipWhitespace(json, ref position);
            if (position >= json.Length || json[position] != '"')
            {
                throw MalformedJsonException();
            }

            string member = ReadString(json, ref position);
            if (!members.Add(member))
            {
                throw DuplicateMemberException();
            }

            SkipWhitespace(json, ref position);
            if (!Take(json, ref position, ':'))
            {
                throw MalformedJsonException();
            }

            ValidateValue(json, ref position, depth);
            SkipWhitespace(json, ref position);
            if (Take(json, ref position, '}'))
            {
                return;
            }

            if (!Take(json, ref position, ','))
            {
                throw MalformedJsonException();
            }
        }
    }

    private static void ValidateArray(string json, ref int position, int depth)
    {
        position++;
        SkipWhitespace(json, ref position);
        if (Take(json, ref position, ']'))
        {
            return;
        }

        while (true)
        {
            ValidateValue(json, ref position, depth);
            SkipWhitespace(json, ref position);
            if (Take(json, ref position, ']'))
            {
                return;
            }

            if (!Take(json, ref position, ','))
            {
                throw MalformedJsonException();
            }
        }
    }

    private static string ReadString(string json, ref int position)
    {
        int start = ++position;
        while (position < json.Length)
        {
            char character = json[position++];
            if (character == '"')
            {
                return DecodeMemberName(json.Substring(start, position - start - 1));
            }

            if (character < ' ')
            {
                throw MalformedJsonException();
            }

            if (character != '\\')
            {
                continue;
            }

            if (position >= json.Length)
            {
                throw MalformedJsonException();
            }

            char escape = json[position++];
            if (escape == 'u')
            {
                if (json.Length - position < 4 || !IsHexQuartet(json, position))
                {
                    throw MalformedJsonException();
                }

                position += 4;
            }
            else if (escape is not ('"' or '\\' or '/' or 'b' or 'f' or 'n' or 'r' or 't'))
            {
                throw MalformedJsonException();
            }
        }

        throw MalformedJsonException();
    }

    private static string DecodeMemberName(string encoded)
    {
        if (encoded.IndexOf('\\') < 0)
        {
            return encoded;
        }

        var decoded = new System.Text.StringBuilder(encoded.Length);
        for (int position = 0; position < encoded.Length; position++)
        {
            char character = encoded[position];
            if (character != '\\')
            {
                decoded.Append(character);
                continue;
            }

            char escape = encoded[++position];
            decoded.Append(escape switch
            {
                '"' => '"',
                '\\' => '\\',
                '/' => '/',
                'b' => '\b',
                'f' => '\f',
                'n' => '\n',
                'r' => '\r',
                't' => '\t',
                'u' => (char)Convert.ToInt32(encoded.Substring(position + 1, 4), 16),
                _ => throw MalformedJsonException(),
            });

            if (escape == 'u')
            {
                position += 4;
            }
        }

        return decoded.ToString();
    }

    private static void SkipString(string json, ref int position)
    {
        position++;
        while (position < json.Length)
        {
            char character = json[position++];
            if (character == '"')
            {
                return;
            }

            if (character < ' ')
            {
                throw MalformedJsonException();
            }

            if (character == '\\')
            {
                if (position >= json.Length)
                {
                    throw MalformedJsonException();
                }

                char escape = json[position++];
                if (escape == 'u')
                {
                    if (json.Length - position < 4 || !IsHexQuartet(json, position))
                    {
                        throw MalformedJsonException();
                    }

                    position += 4;
                }
                else if (escape is not ('"' or '\\' or '/' or 'b' or 'f' or 'n' or 'r' or 't'))
                {
                    throw MalformedJsonException();
                }
            }
        }

        throw MalformedJsonException();
    }

    private static void SkipNumber(string json, ref int position)
    {
        Take(json, ref position, '-');
        if (!Take(json, ref position, '0'))
        {
            SkipDigits(json, ref position, requireOne: true);
        }

        if (Take(json, ref position, '.'))
        {
            SkipDigits(json, ref position, requireOne: true);
        }

        if (position < json.Length && (json[position] == 'e' || json[position] == 'E'))
        {
            position++;
            if (position < json.Length && (json[position] == '+' || json[position] == '-'))
            {
                position++;
            }

            SkipDigits(json, ref position, requireOne: true);
        }
    }

    private static void SkipDigits(string json, ref int position, bool requireOne)
    {
        int start = position;
        while (position < json.Length && char.IsDigit(json[position]))
        {
            position++;
        }

        if (requireOne && position == start)
        {
            throw MalformedJsonException();
        }
    }

    private static void ValidateLiteral(string json, ref int position, string literal)
    {
        if (json.Length - position < literal.Length
            || string.CompareOrdinal(json, position, literal, 0, literal.Length) != 0)
        {
            throw MalformedJsonException();
        }

        position += literal.Length;
    }

    private static bool IsHexQuartet(string json, int position)
    {
        for (int offset = 0; offset < 4; offset++)
        {
            char character = json[position + offset];
            if (!char.IsDigit(character) && character is not (
                'a' or 'b' or 'c' or 'd' or 'e' or 'f' or 'A' or 'B' or 'C' or 'D' or 'E' or 'F'))
            {
                return false;
            }
        }

        return true;
    }

    private static void SkipWhitespace(string json, ref int position)
    {
        while (position < json.Length && json[position] is ' ' or '\t' or '\r' or '\n')
        {
            position++;
        }
    }

    private static bool Take(string json, ref int position, char expected)
    {
        if (position < json.Length && json[position] == expected)
        {
            position++;
            return true;
        }

        return false;
    }

    private static ArgumentException DuplicateMemberException()
        => new("Windows LAPS JSON contains duplicate object members.");

    private static ArgumentException MalformedJsonException()
        => new("Windows LAPS JSON is malformed.");
}
