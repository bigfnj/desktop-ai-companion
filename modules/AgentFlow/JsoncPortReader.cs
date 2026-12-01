using System;
using System.Globalization;
using System.Text;

namespace DesktopAICompanion.AgentFlow
{
    /// <summary>
    /// The SAFETY reading of a VS Code argv.json, for CdpGuard's test-port allowance: the whole document is parsed as JSONC
    /// (JSON with // and /* */ comments and trailing commas), and only a COMPLETE document whose root is an object says
    /// anything. Codex B's review of the guard: the text scanner this replaces found a "{" and then the key or its
    /// absence, so an interrupted save ("{ "enable-crash-reporter": false," and nothing after) read as "names no port",
    /// the same answer a complete file gives. Here an incomplete document, an unterminated string or comment, an unbalanced
    /// brace, or anything after the root object is UNKNOWN, and unknown refuses the allowance.
    ///
    /// Top-level property names are compared DECODED, so "remote\u002ddebugging-port" is the key it spells. A nested
    /// object's keys are not top-level and are not the setting.
    /// </summary>
    internal static class JsoncPortReader
    {
        private const int MaxDepth = 64;
        private static readonly char[] LineEnds = { '\r', '\n' };

        /// <summary>
        /// True with 0: a complete document whose root object has no top-level property <paramref name="key"/>. True with a
        /// port: exactly one such property, its value a string of digits or a bare integer, 1-65535. False for everything
        /// else: not JSONC, incomplete, the key twice, or a value that is not such a port.
        /// </summary>
        internal static bool TryReadPort(string text, string key, out int port)
        {
            port = 0;
            if (text == null || key == null) return false;
            var reader = new Reader(text);
            int found = 0;
            string value = null;
            try
            {
                reader.SkipBom();
                reader.SkipTrivia();
                if (!reader.Consume('{')) return false;
                while (true)
                {
                    reader.SkipTrivia();
                    if (reader.AtEnd) return false;   // an interrupted save: the root object never closed
                    if (reader.Consume('}')) break;    // the end, or after a trailing comma
                    string name = reader.ReadString();
                    reader.SkipTrivia();
                    if (!reader.Consume(':')) return false;
                    reader.SkipTrivia();
                    if (string.Equals(name, key, StringComparison.Ordinal))
                    {
                        found++;
                        value = reader.ReadScalarText();   // null for anything but a string or a number
                    }
                    else reader.SkipValue(1);
                    reader.SkipTrivia();
                    if (reader.Consume(',')) continue;
                    if (reader.Consume('}')) break;
                    return false;
                }
                reader.SkipTrivia();
                if (!reader.AtEnd) return false;   // something after the root object
            }
            catch (FormatException) { return false; }
            if (found == 0) return true;
            if (found > 1 || value == null) return false;
            if (value.Length < 1 || value.Length > 5) return false;
            foreach (char c in value) if (c < '0' || c > '9') return false;
            int parsed = int.Parse(value, NumberStyles.None, CultureInfo.InvariantCulture);
            if (parsed < 1 || parsed > 65535) return false;
            port = parsed;
            return true;
        }

        /// <summary>A forward-only JSONC reader. Every malformed or incomplete construct throws FormatException.</summary>
        private sealed class Reader
        {
            private readonly string _text;
            private int _at;

            internal Reader(string text) { _text = text; }

            internal bool AtEnd { get { return _at >= _text.Length; } }

            internal void SkipBom()
            {
                if (_at < _text.Length && _text[_at] == '\uFEFF') _at++;
            }

            internal bool Consume(char expected)
            {
                if (_at < _text.Length && _text[_at] == expected) { _at++; return true; }
                return false;
            }

            /// <summary>Whitespace and comments. A line comment may end the document; a block comment must close.</summary>
            internal void SkipTrivia()
            {
                while (_at < _text.Length)
                {
                    char c = _text[_at];
                    if (c == ' ' || c == '\t' || c == '\r' || c == '\n') { _at++; continue; }
                    if (c == '/' && _at + 1 < _text.Length && _text[_at + 1] == '/')
                    {
                        // At CR or LF, as System.Text.Json and VS Code's own config parser end it (Codex B's review of
                        // 6d6dd9cb): ending only at LF read a CR-only file's comment to the end of the document, so the port
                        // after it went unread and anything after the root object went unchecked. The line end itself is
                        // whitespace, taken by the next turn of this loop.
                        int end = _text.IndexOfAny(LineEnds, _at + 2);
                        _at = end < 0 ? _text.Length : end;
                        continue;
                    }
                    if (c == '/' && _at + 1 < _text.Length && _text[_at + 1] == '*')
                    {
                        int close = _text.IndexOf("*/", _at + 2, StringComparison.Ordinal);
                        if (close < 0) throw new FormatException("an unterminated block comment");
                        _at = close + 2;
                        continue;
                    }
                    return;
                }
            }

            /// <summary>A JSON string, its escapes decoded.</summary>
            internal string ReadString()
            {
                if (!Consume('"')) throw new FormatException("a string was expected");
                var decoded = new StringBuilder();
                while (true)
                {
                    if (_at >= _text.Length) throw new FormatException("an unterminated string");
                    char c = _text[_at++];
                    if (c == '"') return decoded.ToString();
                    if (c < ' ') throw new FormatException("a control character inside a string");
                    if (c != '\\') { decoded.Append(c); continue; }
                    if (_at >= _text.Length) throw new FormatException("an unterminated escape");
                    char e = _text[_at++];
                    switch (e)
                    {
                        case '"': decoded.Append('"'); break;
                        case '\\': decoded.Append('\\'); break;
                        case '/': decoded.Append('/'); break;
                        case 'b': decoded.Append('\b'); break;
                        case 'f': decoded.Append('\f'); break;
                        case 'n': decoded.Append('\n'); break;
                        case 'r': decoded.Append('\r'); break;
                        case 't': decoded.Append('\t'); break;
                        case 'u':
                            if (_at + 4 > _text.Length) throw new FormatException("an unterminated \\u escape");
                            int code;
                            if (!int.TryParse(_text.Substring(_at, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out code))
                                throw new FormatException("a bad \\u escape");
                            decoded.Append((char)code);
                            _at += 4;
                            break;
                        default: throw new FormatException("an unknown escape");
                    }
                }
            }

            /// <summary>The setting's own value: a string's decoded text or a number's literal text; null for any other
            /// value, which is still read through so the rest of the document is validated.</summary>
            internal string ReadScalarText()
            {
                if (_at < _text.Length && _text[_at] == '"') return ReadString();
                if (_at < _text.Length && (_text[_at] == '-' || (_text[_at] >= '0' && _text[_at] <= '9'))) return ReadNumber();
                SkipValue(1);
                return null;
            }

            internal void SkipValue(int depth)
            {
                if (depth > MaxDepth) throw new FormatException("nested too deeply");
                if (_at >= _text.Length) throw new FormatException("a value was expected");
                char c = _text[_at];
                if (c == '"') { ReadString(); return; }
                if (c == '{') { SkipContainer('}', depth, true); return; }
                if (c == '[') { SkipContainer(']', depth, false); return; }
                if (c == '-' || (c >= '0' && c <= '9')) { ReadNumber(); return; }
                foreach (string literal in new[] { "true", "false", "null" })
                    if (string.CompareOrdinal(_text, _at, literal, 0, literal.Length) == 0) { _at += literal.Length; return; }
                throw new FormatException("a value was expected");
            }

            private void SkipContainer(char close, int depth, bool members)
            {
                _at++;   // the opening bracket
                while (true)
                {
                    SkipTrivia();
                    if (_at >= _text.Length) throw new FormatException("an unclosed object or array");
                    if (Consume(close)) return;
                    if (members)
                    {
                        ReadString();
                        SkipTrivia();
                        if (!Consume(':')) throw new FormatException("a colon was expected");
                        SkipTrivia();
                    }
                    SkipValue(depth + 1);
                    SkipTrivia();
                    if (Consume(',')) continue;
                    if (Consume(close)) return;
                    throw new FormatException("a comma or a close was expected");
                }
            }

            /// <summary>A JSON number's literal text: -?(0|[1-9][0-9]*)(.[0-9]+)?([eE][+-]?[0-9]+)?</summary>
            private string ReadNumber()
            {
                int start = _at;
                if (Consume('-')) { }
                if (_at >= _text.Length || _text[_at] < '0' || _text[_at] > '9') throw new FormatException("a digit was expected");
                if (_text[_at] == '0') _at++;
                else while (_at < _text.Length && _text[_at] >= '0' && _text[_at] <= '9') _at++;
                if (Consume('.'))
                {
                    int digits = _at;
                    while (_at < _text.Length && _text[_at] >= '0' && _text[_at] <= '9') _at++;
                    if (_at == digits) throw new FormatException("a digit was expected after the point");
                }
                if (_at < _text.Length && (_text[_at] == 'e' || _text[_at] == 'E'))
                {
                    _at++;
                    if (_at < _text.Length && (_text[_at] == '+' || _text[_at] == '-')) _at++;
                    int digits = _at;
                    while (_at < _text.Length && _text[_at] >= '0' && _text[_at] <= '9') _at++;
                    if (_at == digits) throw new FormatException("a digit was expected in the exponent");
                }
                return _text.Substring(start, _at - start);
            }
        }
    }
}
