using System.Globalization;
using System.Text;

namespace DeployAI.Infrastructure.Detection;

/// <summary>
/// One TOML table as <see cref="TomlLite"/> reads it. Values are <see cref="string"/>,
/// <see cref="bool"/>, <see cref="TomlRaw"/> (numbers and dates, kept as written),
/// <see cref="IReadOnlyList{T}"/> of values, and nested <see cref="TomlTable"/>s.
/// </summary>
internal sealed class TomlTable
{
    private readonly Dictionary<string, object> _entries = new(StringComparer.Ordinal);

    /// <summary>The keys, in the order they were first written.</summary>
    public IReadOnlyList<string> Keys => _order;

    private readonly List<string> _order = [];

    /// <summary>The value at <paramref name="key"/> (one key, not a dotted path), or null.</summary>
    public object? Get(string key) => _entries.GetValueOrDefault(key);

    /// <summary>Whether <paramref name="key"/> is set in this table.</summary>
    public bool Has(string key) => _entries.ContainsKey(key);

    /// <summary>
    /// The table at <paramref name="dottedPath"/> below this one (<c>tool.uv.workspace</c>), or null when
    /// any part of the path is missing or is not a table.
    /// </summary>
    public TomlTable? Table(string dottedPath)
    {
        var current = this;
        foreach (var part in dottedPath.Split('.'))
        {
            if (current.Get(part) is not TomlTable next)
                return null;
            current = next;
        }

        return current;
    }

    /// <summary>The string at <paramref name="key"/>, or null when it is absent or not a string.</summary>
    public string? String(string key) => Get(key) as string;

    /// <summary>The boolean at <paramref name="key"/>, or null.</summary>
    public bool? Bool(string key) => Get(key) is bool b ? b : null;

    /// <summary>
    /// The array at <paramref name="key"/> when every element is a string, or null when it is absent, not
    /// an array, or holds anything else.
    /// </summary>
    public IReadOnlyList<string>? StringArray(string key) =>
        Get(key) is IReadOnlyList<object> items && items.All(i => i is string)
            ? items.Cast<string>().ToList()
            : null;

    /// <summary>The <c>[[key]]</c> array of tables at <paramref name="key"/>, or null.</summary>
    public IReadOnlyList<TomlTable>? TableArray(string key) =>
        Get(key) is IReadOnlyList<object> items && items.All(i => i is TomlTable)
            ? items.Cast<TomlTable>().ToList()
            : null;

    internal bool TryAdd(string key, object value)
    {
        if (!_entries.TryAdd(key, value))
            return false;
        _order.Add(key);
        return true;
    }

    internal void Replace(string key, object value) => _entries[key] = value;
}

/// <summary>A TOML number, date or time, kept as written: no detector needs its value.</summary>
internal sealed record TomlRaw(string Text);

/// <summary>
/// Reads the TOML subset the Python detectors need: <c>[table]</c> and <c>[a.b]</c> headers,
/// <c>[[array.of.tables]]</c>, bare, quoted and dotted keys, basic and literal strings (single- and
/// multi-line), arrays (including multi-line ones with trailing commas), inline tables
/// (<c>core = { workspace = true }</c>), booleans, and numbers or dates kept as raw text. Comments
/// are skipped. Pure.
/// </summary>
/// <remarks>
/// Malformed input returns null and never throws: a <c>pyproject.toml</c> DeployAI cannot parse is
/// "could not look", and the caller says so, rather than a crash that loses every other unit's answer
/// or a half-read table that reads as "declares nothing".
/// </remarks>
internal static class TomlLite
{
    /// <summary>The document's root table, or null when <paramref name="text"/> is not TOML this reader understands.</summary>
    public static TomlTable? Parse(string? text)
    {
        if (text is null)
            return null;
        try
        {
            return new Parser(text).ParseDocument();
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private sealed class Parser(string text)
    {
        private int _pos;

        public TomlTable ParseDocument()
        {
            var root = new TomlTable();
            var current = root;
            // Tables created implicitly by a header path ([a.b] creates a) may still be declared later.
            var explicitTables = new HashSet<TomlTable>(ReferenceEqualityComparer.Instance);

            while (true)
            {
                SkipWhitespaceCommentsAndNewlines();
                if (AtEnd)
                    return root;

                if (Peek == '[')
                {
                    var isArray = PeekAt(1) == '[';
                    _pos += isArray ? 2 : 1;
                    SkipInlineWhitespace();
                    var path = ParseKeyPath();
                    SkipInlineWhitespace();
                    Expect(']');
                    if (isArray)
                        Expect(']');
                    ExpectEndOfLine();
                    current = isArray ? AppendTableArray(root, path) : DeclareTable(root, path, explicitTables);
                    continue;
                }

                var keyPath = ParseKeyPath();
                SkipInlineWhitespace();
                Expect('=');
                SkipInlineWhitespace();
                var value = ParseValue();
                Assign(current, keyPath, value);
                ExpectEndOfLine();
            }
        }

        private static TomlTable DeclareTable(TomlTable root, IReadOnlyList<string> path, HashSet<TomlTable> explicitTables)
        {
            var table = root;
            foreach (var part in path)
                table = Descend(table, part);
            if (!explicitTables.Add(table))
                throw new FormatException($"table [{string.Join('.', path)}] is declared twice");
            return table;
        }

        private static TomlTable AppendTableArray(TomlTable root, IReadOnlyList<string> path)
        {
            var parent = root;
            foreach (var part in path.Take(path.Count - 1))
                parent = Descend(parent, part);

            var last = path[^1];
            var item = new TomlTable();
            switch (parent.Get(last))
            {
                case null:
                    parent.TryAdd(last, new List<object> { item });
                    break;
                case List<object> list when list.All(i => i is TomlTable):
                    list.Add(item);
                    break;
                default:
                    throw new FormatException($"[[{string.Join('.', path)}]] redefines a value");
            }

            return item;
        }

        /// <summary>The table at <paramref name="key"/> under <paramref name="table"/>, created when absent; the last element of an array of tables.</summary>
        private static TomlTable Descend(TomlTable table, string key)
        {
            switch (table.Get(key))
            {
                case null:
                    var created = new TomlTable();
                    table.TryAdd(key, created);
                    return created;
                case TomlTable existing:
                    return existing;
                case List<object> { Count: > 0 } list when list[^1] is TomlTable last:
                    return last;
                default:
                    throw new FormatException($"'{key}' is a value, not a table");
            }
        }

        private static void Assign(TomlTable table, IReadOnlyList<string> keyPath, object value)
        {
            foreach (var part in keyPath.Take(keyPath.Count - 1))
                table = Descend(table, part);
            if (!table.TryAdd(keyPath[^1], value))
                throw new FormatException($"'{string.Join('.', keyPath)}' is set twice");
        }

        // ---- Keys ---------------------------------------------------------------------------------

        private List<string> ParseKeyPath()
        {
            var parts = new List<string> { ParseKey() };
            while (true)
            {
                SkipInlineWhitespace();
                if (AtEnd || Peek != '.')
                    return parts;
                _pos++;
                SkipInlineWhitespace();
                parts.Add(ParseKey());
            }
        }

        private string ParseKey()
        {
            if (AtEnd)
                throw new FormatException("expected a key");
            if (Peek == '"')
                return ParseBasicString();
            if (Peek == '\'')
                return ParseLiteralString();

            var start = _pos;
            while (!AtEnd && (char.IsAsciiLetterOrDigit(Peek) || Peek is '_' or '-'))
                _pos++;
            if (_pos == start)
                throw new FormatException($"expected a key at offset {_pos}");
            return text[start.._pos];
        }

        // ---- Values -------------------------------------------------------------------------------

        private object ParseValue()
        {
            if (AtEnd)
                throw new FormatException("expected a value");

            switch (Peek)
            {
                case '"':
                    return StartsWith("\"\"\"") ? ParseMultilineBasicString() : ParseBasicString();
                case '\'':
                    return StartsWith("'''") ? ParseMultilineLiteralString() : ParseLiteralString();
                case '[':
                    return ParseArray();
                case '{':
                    return ParseInlineTable();
            }

            if (StartsWithWord("true"))
            {
                _pos += 4;
                return true;
            }

            if (StartsWithWord("false"))
            {
                _pos += 5;
                return false;
            }

            // A number, date or time: kept as written.
            var start = _pos;
            while (!AtEnd && (char.IsAsciiLetterOrDigit(Peek) || Peek is '+' or '-' or '.' or ':' or '_'
                       || (Peek == ' ' && IsDateTimeSpace())))
                _pos++;
            if (_pos == start)
                throw new FormatException($"unexpected '{Peek}' at offset {_pos}");
            return new TomlRaw(text[start.._pos]);
        }

        /// <summary>A space between a date and a time (<c>1979-05-27 07:32:00</c>).</summary>
        private bool IsDateTimeSpace() =>
            _pos > 0 && char.IsAsciiDigit(text[_pos - 1]) && _pos + 1 < text.Length && char.IsAsciiDigit(text[_pos + 1])
            && text.LastIndexOf('-', _pos - 1) > text.LastIndexOf('\n', _pos - 1);

        private List<object> ParseArray()
        {
            Expect('[');
            var items = new List<object>();
            while (true)
            {
                SkipWhitespaceCommentsAndNewlines();
                if (AtEnd)
                    throw new FormatException("unterminated array");
                if (Peek == ']')
                {
                    _pos++;
                    return items;
                }

                items.Add(ParseValue());
                SkipWhitespaceCommentsAndNewlines();
                if (AtEnd)
                    throw new FormatException("unterminated array");
                if (Peek == ',')
                {
                    _pos++;
                    continue;
                }

                if (Peek != ']')
                    throw new FormatException($"expected ',' or ']' at offset {_pos}");
            }
        }

        private TomlTable ParseInlineTable()
        {
            Expect('{');
            var table = new TomlTable();
            SkipInlineWhitespace();
            if (!AtEnd && Peek == '}')
            {
                _pos++;
                return table;
            }

            while (true)
            {
                SkipInlineWhitespace();
                var keyPath = ParseKeyPath();
                SkipInlineWhitespace();
                Expect('=');
                SkipInlineWhitespace();
                Assign(table, keyPath, ParseValue());
                SkipInlineWhitespace();
                if (AtEnd)
                    throw new FormatException("unterminated inline table");
                if (Peek == ',')
                {
                    _pos++;
                    continue;
                }

                Expect('}');
                return table;
            }
        }

        private string ParseBasicString()
        {
            Expect('"');
            var sb = new StringBuilder();
            while (true)
            {
                if (AtEnd || Peek == '\n')
                    throw new FormatException("unterminated string");
                var c = text[_pos++];
                if (c == '"')
                    return sb.ToString();
                if (c == '\\')
                    sb.Append(ParseEscape());
                else
                    sb.Append(c);
            }
        }

        private string ParseMultilineBasicString()
        {
            _pos += 3;
            SkipOneNewline();
            var sb = new StringBuilder();
            while (true)
            {
                if (AtEnd)
                    throw new FormatException("unterminated string");
                if (StartsWith("\"\"\""))
                {
                    // Up to two quotes may sit right before the closing delimiter: """a""""" is a"".
                    var run = 0;
                    while (_pos + run < text.Length && text[_pos + run] == '"')
                        run++;
                    if (run > 5)
                        throw new FormatException("too many quotes closing a string");
                    sb.Append('"', run - 3);
                    _pos += run;
                    return sb.ToString();
                }

                var c = text[_pos++];
                if (c != '\\')
                {
                    sb.Append(c);
                    continue;
                }

                // A line-ending backslash trims the newline and the whitespace that follows it.
                var save = _pos;
                while (!AtEnd && Peek is ' ' or '\t')
                    _pos++;
                if (!AtEnd && Peek is '\n' or '\r')
                {
                    while (!AtEnd && char.IsWhiteSpace(Peek))
                        _pos++;
                    continue;
                }

                _pos = save;
                sb.Append(ParseEscape());
            }
        }

        private string ParseLiteralString()
        {
            Expect('\'');
            var end = text.IndexOf('\'', _pos);
            var newline = text.IndexOf('\n', _pos);
            if (end < 0 || (newline >= 0 && newline < end))
                throw new FormatException("unterminated literal string");
            var value = text[_pos..end];
            _pos = end + 1;
            return value;
        }

        private string ParseMultilineLiteralString()
        {
            _pos += 3;
            SkipOneNewline();
            var end = text.IndexOf("'''", _pos, StringComparison.Ordinal);
            if (end < 0)
                throw new FormatException("unterminated literal string");
            var value = text[_pos..end];
            _pos = end + 3;
            return value;
        }

        private string ParseEscape()
        {
            if (AtEnd)
                throw new FormatException("unterminated escape");
            var c = text[_pos++];
            switch (c)
            {
                case 'b': return "\b";
                case 't': return "\t";
                case 'n': return "\n";
                case 'f': return "\f";
                case 'r': return "\r";
                case 'e': return "\u001b";
                case '"': return "\"";
                case '\\': return "\\";
                case 'u':
                case 'U':
                    var length = c == 'u' ? 4 : 8;
                    if (_pos + length > text.Length
                        || !int.TryParse(text.AsSpan(_pos, length), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var code)
                        || code is < 0 or > 0x10FFFF)
                        throw new FormatException("bad unicode escape");
                    _pos += length;
                    return char.ConvertFromUtf32(code);
                default:
                    throw new FormatException($"unknown escape '\\{c}'");
            }
        }

        // ---- Whitespace ---------------------------------------------------------------------------

        private bool AtEnd => _pos >= text.Length;

        private char Peek => text[_pos];

        private char? PeekAt(int offset) => _pos + offset < text.Length ? text[_pos + offset] : null;

        private bool StartsWith(string s) => string.CompareOrdinal(text, _pos, s, 0, s.Length) == 0;

        private bool StartsWithWord(string word) =>
            StartsWith(word) && (_pos + word.Length >= text.Length || !char.IsAsciiLetterOrDigit(text[_pos + word.Length]));

        private void Expect(char c)
        {
            if (AtEnd || Peek != c)
                throw new FormatException($"expected '{c}' at offset {_pos}");
            _pos++;
        }

        private void SkipInlineWhitespace()
        {
            while (!AtEnd && Peek is ' ' or '\t')
                _pos++;
        }

        private void SkipComment()
        {
            if (!AtEnd && Peek == '#')
            {
                while (!AtEnd && Peek != '\n')
                    _pos++;
            }
        }

        private void SkipOneNewline()
        {
            if (StartsWith("\r\n"))
                _pos += 2;
            else if (!AtEnd && Peek == '\n')
                _pos++;
        }

        private void SkipWhitespaceCommentsAndNewlines()
        {
            while (!AtEnd)
            {
                if (Peek is ' ' or '\t' or '\r' or '\n')
                    _pos++;
                else if (Peek == '#')
                    SkipComment();
                else
                    return;
            }
        }

        /// <summary>After a key/value pair or a header, only a comment may follow on the line.</summary>
        private void ExpectEndOfLine()
        {
            SkipInlineWhitespace();
            SkipComment();
            if (AtEnd)
                return;
            if (Peek == '\r')
                _pos++;
            if (AtEnd || Peek != '\n')
                throw new FormatException($"expected the end of the line at offset {_pos}");
            _pos++;
        }
    }
}
