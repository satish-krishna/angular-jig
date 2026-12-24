using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace AppApi.Contracts.Generator;

/// <summary>
/// A small JSON reader. A Roslyn generator loads into the compiler's process, where shipping System.Text.Json
/// (and its dependencies) next to it is fragile, and a contract file only needs objects, arrays and scalars.
/// Objects keep their property order, which becomes the record's parameter order.
/// </summary>
internal static class MiniJson
{
    public static object? Parse(string text)
    {
        var reader = new Reader(text);
        reader.SkipWhitespace();
        var value = reader.ReadValue();
        reader.SkipWhitespace();
        if (!reader.AtEnd)
        {
            throw reader.Fail("unexpected content after the JSON value");
        }

        return value;
    }

    private sealed class Reader(string text)
    {
        private int _pos;

        public bool AtEnd => _pos >= text.Length;

        public FormatException Fail(string what) => new($"{what} at offset {_pos}");

        public void SkipWhitespace()
        {
            while (_pos < text.Length && char.IsWhiteSpace(text[_pos]))
            {
                _pos++;
            }
        }

        public object? ReadValue()
        {
            if (AtEnd)
            {
                throw Fail("unexpected end of input");
            }

            switch (text[_pos])
            {
                case '{': return ReadObject();
                case '[': return ReadArray();
                case '"': return ReadString();
                case 't': Expect("true"); return true;
                case 'f': Expect("false"); return false;
                case 'n': Expect("null"); return null;
                default: return ReadNumber();
            }
        }

        private void Expect(string literal)
        {
            if (string.CompareOrdinal(text, _pos, literal, 0, literal.Length) != 0)
            {
                throw Fail("invalid literal");
            }

            _pos += literal.Length;
        }

        private List<KeyValuePair<string, object?>> ReadObject()
        {
            var members = new List<KeyValuePair<string, object?>>();
            _pos++;
            SkipWhitespace();
            if (Peek() == '}')
            {
                _pos++;
                return members;
            }

            while (true)
            {
                SkipWhitespace();
                if (Peek() != '"')
                {
                    throw Fail("expected a property name");
                }

                var name = ReadString();
                SkipWhitespace();
                if (Peek() != ':')
                {
                    throw Fail("expected ':'");
                }

                _pos++;
                SkipWhitespace();
                members.Add(new KeyValuePair<string, object?>(name, ReadValue()));
                SkipWhitespace();
                var c = Peek();
                _pos++;
                if (c == '}')
                {
                    return members;
                }

                if (c != ',')
                {
                    throw Fail("expected ',' or '}'");
                }
            }
        }

        private List<object?> ReadArray()
        {
            var items = new List<object?>();
            _pos++;
            SkipWhitespace();
            if (Peek() == ']')
            {
                _pos++;
                return items;
            }

            while (true)
            {
                SkipWhitespace();
                items.Add(ReadValue());
                SkipWhitespace();
                var c = Peek();
                _pos++;
                if (c == ']')
                {
                    return items;
                }

                if (c != ',')
                {
                    throw Fail("expected ',' or ']'");
                }
            }
        }

        private string ReadString()
        {
            var sb = new StringBuilder();
            _pos++;
            while (true)
            {
                if (AtEnd)
                {
                    throw Fail("unterminated string");
                }

                var c = text[_pos++];
                if (c == '"')
                {
                    return sb.ToString();
                }

                if (c != '\\')
                {
                    sb.Append(c);
                    continue;
                }

                if (AtEnd)
                {
                    throw Fail("unterminated escape");
                }

                var e = text[_pos++];
                switch (e)
                {
                    case '"': sb.Append('"'); break;
                    case '\\': sb.Append('\\'); break;
                    case '/': sb.Append('/'); break;
                    case 'b': sb.Append('\b'); break;
                    case 'f': sb.Append('\f'); break;
                    case 'n': sb.Append('\n'); break;
                    case 'r': sb.Append('\r'); break;
                    case 't': sb.Append('\t'); break;
                    case 'u':
                        if (_pos + 4 > text.Length || !int.TryParse(text.Substring(_pos, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var code))
                        {
                            throw Fail("invalid \\u escape");
                        }

                        sb.Append((char)code);
                        _pos += 4;
                        break;
                    default: throw Fail("invalid escape");
                }
            }
        }

        private double ReadNumber()
        {
            var start = _pos;
            while (_pos < text.Length && "+-0123456789.eE".IndexOf(text[_pos]) >= 0)
            {
                _pos++;
            }

            if (start == _pos || !double.TryParse(text.Substring(start, _pos - start), NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
            {
                throw Fail("invalid value");
            }

            return number;
        }

        private char Peek() => AtEnd ? throw Fail("unexpected end of input") : text[_pos];
    }
}
