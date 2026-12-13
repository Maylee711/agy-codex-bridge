using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace AgyCodexBridge
{
    /// <summary>
    /// 轻量级、零外部依赖的 RFC 8259 JSON 节点与解析/序列化器。
    /// 彻底规避 .NET Framework JavaScriptSerializer 长度限制与动态字典转换陷阱。
    /// </summary>
    public enum JsonKind
    {
        Null,
        Boolean,
        Number,
        String,
        Array,
        Object
    }

    public sealed class JsonNode
    {
        public JsonKind Kind { get; private set; }
        private bool _boolVal;
        private double _numVal;
        private string _rawNum;
        private string _strVal;
        private List<JsonNode> _arrVal;
        private List<KeyValuePair<string, JsonNode>> _objPairs;
        private Dictionary<string, JsonNode> _objMap;

        private JsonNode(JsonKind kind)
        {
            Kind = kind;
        }

        public static JsonNode Null()
        {
            return new JsonNode(JsonKind.Null);
        }

        public static JsonNode Bool(bool value)
        {
            var n = new JsonNode(JsonKind.Boolean);
            n._boolVal = value;
            return n;
        }

        public static JsonNode Number(long value)
        {
            var n = new JsonNode(JsonKind.Number);
            n._numVal = value;
            n._rawNum = value.ToString(CultureInfo.InvariantCulture);
            return n;
        }

        public static JsonNode Number(double value, string raw = null)
        {
            var n = new JsonNode(JsonKind.Number);
            n._numVal = value;
            n._rawNum = raw ?? value.ToString("G17", CultureInfo.InvariantCulture);
            return n;
        }

        public static JsonNode Str(string value)
        {
            if (value == null) return Null();
            var n = new JsonNode(JsonKind.String);
            n._strVal = value;
            return n;
        }

        public static implicit operator JsonNode(string value)
        {
            return Str(value);
        }

        public static JsonNode Arr(params JsonNode[] items)
        {
            var n = new JsonNode(JsonKind.Array);
            n._arrVal = new List<JsonNode>();
            if (items != null)
            {
                for (int i = 0; i < items.Length; i++)
                {
                    n._arrVal.Add(items[i] ?? Null());
                }
            }
            return n;
        }

        public static JsonNode Obj()
        {
            var n = new JsonNode(JsonKind.Object);
            n._objPairs = new List<KeyValuePair<string, JsonNode>>();
            n._objMap = new Dictionary<string, JsonNode>(StringComparer.Ordinal);
            return n;
        }

        public JsonNode Add(JsonNode item)
        {
            if (Kind != JsonKind.Array) throw new InvalidOperationException("当前节点不是 JSON Array");
            _arrVal.Add(item ?? Null());
            return this;
        }

        public JsonNode Add(string item)
        {
            return Add(Str(item));
        }

        public JsonNode Set(string key, JsonNode val)
        {
            if (Kind != JsonKind.Object) throw new InvalidOperationException("当前节点不是 JSON Object");
            var safeVal = val ?? Null();
            if (_objMap.ContainsKey(key))
            {
                _objMap[key] = safeVal;
                for (int i = 0; i < _objPairs.Count; i++)
                {
                    if (_objPairs[i].Key == key)
                    {
                        _objPairs[i] = new KeyValuePair<string, JsonNode>(key, safeVal);
                        break;
                    }
                }
            }
            else
            {
                _objMap[key] = safeVal;
                _objPairs.Add(new KeyValuePair<string, JsonNode>(key, safeVal));
            }
            return this;
        }

        public JsonNode Set(string key, string val) { return Set(key, Str(val)); }
        public JsonNode Set(string key, bool val) { return Set(key, Bool(val)); }
        public JsonNode Set(string key, long val) { return Set(key, Number(val)); }
        public JsonNode Set(string key, double val) { return Set(key, Number(val)); }

        public bool Has(string key)
        {
            return Kind == JsonKind.Object && _objMap != null && _objMap.ContainsKey(key) && _objMap[key].Kind != JsonKind.Null;
        }

        public JsonNode this[string key]
        {
            get
            {
                JsonNode val;
                if (Kind == JsonKind.Object && _objMap != null && _objMap.TryGetValue(key, out val))
                    return val;
                return null;
            }
        }

        public List<JsonNode> AsArray()
        {
            return Kind == JsonKind.Array ? _arrVal : new List<JsonNode>();
        }

        public IEnumerable<KeyValuePair<string, JsonNode>> AsObjectPairs()
        {
            return Kind == JsonKind.Object ? (IEnumerable<KeyValuePair<string, JsonNode>>)_objPairs : new KeyValuePair<string, JsonNode>[0];
        }

        public string AsString(string fallback = "")
        {
            if (Kind == JsonKind.String) return _strVal ?? fallback;
            if (Kind == JsonKind.Number) return _rawNum ?? fallback;
            if (Kind == JsonKind.Boolean) return _boolVal ? "true" : "false";
            return fallback;
        }

        public int AsInt(int fallback = 0)
        {
            if (Kind == JsonKind.Number) return (int)Math.Round(_numVal);
            int v;
            if (Kind == JsonKind.String && int.TryParse(_strVal, NumberStyles.Integer, CultureInfo.InvariantCulture, out v)) return v;
            return fallback;
        }

        public double AsDouble(double fallback = 0.0)
        {
            if (Kind == JsonKind.Number) return _numVal;
            double v;
            if (Kind == JsonKind.String && double.TryParse(_strVal, NumberStyles.Float, CultureInfo.InvariantCulture, out v)) return v;
            return fallback;
        }

        public bool AsBool(bool fallback = false)
        {
            if (Kind == JsonKind.Boolean) return _boolVal;
            bool b;
            if (Kind == JsonKind.String && bool.TryParse(_strVal, out b)) return b;
            return fallback;
        }

        public string GetString(string key, string fallback = "")
        {
            var n = this[key];
            return n != null ? n.AsString(fallback) : fallback;
        }

        public int GetInt(string key, int fallback = 0)
        {
            var n = this[key];
            return n != null ? n.AsInt(fallback) : fallback;
        }

        public bool GetBool(string key, bool fallback = false)
        {
            var n = this[key];
            return n != null ? n.AsBool(fallback) : fallback;
        }

        public string ToJson(bool pretty = false)
        {
            var sb = new StringBuilder(256);
            WriteTo(sb, pretty, 0);
            return sb.ToString();
        }

        private void WriteTo(StringBuilder sb, bool pretty, int indent)
        {
            switch (Kind)
            {
                case JsonKind.Null:
                    sb.Append("null");
                    break;
                case JsonKind.Boolean:
                    sb.Append(_boolVal ? "true" : "false");
                    break;
                case JsonKind.Number:
                    if (double.IsNaN(_numVal) || double.IsInfinity(_numVal))
                        sb.Append("0");
                    else
                        sb.Append(_rawNum ?? _numVal.ToString("G17", CultureInfo.InvariantCulture));
                    break;
                case JsonKind.String:
                    WriteEscapedString(sb, _strVal ?? "");
                    break;
                case JsonKind.Array:
                    if (_arrVal == null || _arrVal.Count == 0)
                    {
                        sb.Append("[]");
                        break;
                    }
                    sb.Append('[');
                    for (int i = 0; i < _arrVal.Count; i++)
                    {
                        if (i > 0) sb.Append(',');
                        if (pretty)
                        {
                            sb.Append('\n');
                            sb.Append(' ', (indent + 1) * 2);
                        }
                        (_arrVal[i] ?? Null()).WriteTo(sb, pretty, indent + 1);
                    }
                    if (pretty)
                    {
                        sb.Append('\n');
                        sb.Append(' ', indent * 2);
                    }
                    sb.Append(']');
                    break;
                case JsonKind.Object:
                    if (_objPairs == null || _objPairs.Count == 0)
                    {
                        sb.Append("{}");
                        break;
                    }
                    sb.Append('{');
                    for (int i = 0; i < _objPairs.Count; i++)
                    {
                        if (i > 0) sb.Append(',');
                        if (pretty)
                        {
                            sb.Append('\n');
                            sb.Append(' ', (indent + 1) * 2);
                        }
                        WriteEscapedString(sb, _objPairs[i].Key);
                        sb.Append(pretty ? ": " : ":");
                        (_objPairs[i].Value ?? Null()).WriteTo(sb, pretty, indent + 1);
                    }
                    if (pretty)
                    {
                        sb.Append('\n');
                        sb.Append(' ', indent * 2);
                    }
                    sb.Append('}');
                    break;
            }
        }

        public static void WriteEscapedString(StringBuilder sb, string s)
        {
            sb.Append('"');
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\b': sb.Append("\\b"); break;
                    case '\f': sb.Append("\\f"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20)
                        {
                            sb.Append("\\u");
                            sb.Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        }
                        else if (char.IsHighSurrogate(c))
                        {
                            if (i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]))
                            {
                                sb.Append(c);
                                sb.Append(s[++i]);
                            }
                            else
                            {
                                sb.Append("\\u");
                                sb.Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                            }
                        }
                        else if (char.IsLowSurrogate(c))
                        {
                            sb.Append("\\u");
                            sb.Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        }
                        else
                        {
                            sb.Append(c);
                        }
                        break;
                }
            }
            sb.Append('"');
        }

        public static JsonNode Parse(string json)
        {
            if (string.IsNullOrWhiteSpace(json))
                throw new FormatException("空 JSON 字符串");
            int pos = 0;
            var node = ParseValue(json, ref pos);
            SkipWhitespace(json, ref pos);
            if (pos != json.Length)
                throw new FormatException("JSON 末尾存在多余字符，位置: " + pos);
            return node;
        }

        public static bool TryParse(string json, out JsonNode node)
        {
            node = null;
            if (string.IsNullOrWhiteSpace(json)) return false;
            try
            {
                node = Parse(json);
                return true;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// 从可能带有 Markdown 代码围栏或说明文字的文本中提取最后一个合法的 JSON Object。
        /// </summary>
        public static JsonNode ExtractLastJsonObject(string text, Func<JsonNode, bool> predicate = null)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;

            string trimmed = text.Trim();
            JsonNode direct;
            if (TryParse(trimmed, out direct) && direct.Kind == JsonKind.Object)
            {
                if (predicate == null || predicate(direct)) return direct;
            }

            // 扫描所有可能的 '{' 起点并尝试解析出一个合法的 Object
            JsonNode best = null;
            for (int i = 0; i < text.Length; i++)
            {
                if (text[i] == '{')
                {
                    int pos = i;
                    try
                    {
                        var candidate = ParseValue(text, ref pos);
                        if (candidate != null && candidate.Kind == JsonKind.Object)
                        {
                            if (predicate == null || predicate(candidate))
                            {
                                best = candidate;
                            }
                        }
                    }
                    catch
                    {
                        // 忽略非 JSON 片段
                    }
                }
            }
            return best;
        }

        private static void SkipWhitespace(string s, ref int pos)
        {
            while (pos < s.Length)
            {
                char c = s[pos];
                if (c == ' ' || c == '\t' || c == '\r' || c == '\n' || c == '\uFEFF')
                    pos++;
                else
                    break;
            }
        }

        [ThreadStatic] private static int depth;
        private static JsonNode ParseValue(string s, ref int pos)
        {
            if(depth>=80) throw new FormatException("JSON too deep");
            depth++; try {return ParseItem(s,ref pos);} finally {depth--;}
        }
        private static JsonNode ParseItem(string s, ref int pos)
        {
            SkipWhitespace(s, ref pos);
            if (pos >= s.Length) throw new FormatException("JSON 意外结束");

            char c = s[pos];
            if (c == '{') return ParseObject(s, ref pos);
            if (c == '[') return ParseArray(s, ref pos);
            if (c == '"') return Str(ParseString(s, ref pos));
            if (c == 't')
            {
                ExpectLiteral(s, ref pos, "true");
                return Bool(true);
            }
            if (c == 'f')
            {
                ExpectLiteral(s, ref pos, "false");
                return Bool(false);
            }
            if (c == 'n')
            {
                ExpectLiteral(s, ref pos, "null");
                return Null();
            }
            if (c == '-' || (c >= '0' && c <= '9'))
                return ParseNumber(s, ref pos);

            throw new FormatException("非法 JSON 字符 '" + c + "' 在位置 " + pos);
        }

        private static void ExpectLiteral(string s, ref int pos, string literal)
        {
            if (pos + literal.Length > s.Length || string.CompareOrdinal(s, pos, literal, 0, literal.Length) != 0)
                throw new FormatException("期望字面量 " + literal + " 在位置 " + pos);
            pos += literal.Length;
        }

        private static JsonNode ParseObject(string s, ref int pos)
        {
            pos++; // 跳过 '{'
            var obj = Obj();
            SkipWhitespace(s, ref pos);
            if (pos < s.Length && s[pos] == '}')
            {
                pos++;
                return obj;
            }
            while (true)
            {
                SkipWhitespace(s, ref pos);
                if (pos >= s.Length || s[pos] != '"')
                    throw new FormatException("JSON Object 期望字符串键名，位置: " + pos);
                string key = ParseString(s, ref pos);
                SkipWhitespace(s, ref pos);
                if (pos >= s.Length || s[pos] != ':')
                    throw new FormatException("JSON Object 期望 ':'，位置: " + pos);
                pos++;
                var val = ParseValue(s, ref pos);
                if(obj[key]!=null) throw new FormatException("duplicated key"); obj.Set(key, val);
                SkipWhitespace(s, ref pos);
                if (pos >= s.Length)
                    throw new FormatException("JSON Object 未闭合");
                if (s[pos] == '}')
                {
                    pos++;
                    return obj;
                }
                if (s[pos] != ',')
                    throw new FormatException("JSON Object 期望 ',' 或 '}'，位置: " + pos);
                pos++;
            }
        }

        private static JsonNode ParseArray(string s, ref int pos)
        {
            pos++; // 跳过 '['
            var arr = Arr();
            SkipWhitespace(s, ref pos);
            if (pos < s.Length && s[pos] == ']')
            {
                pos++;
                return arr;
            }
            while (true)
            {
                var val = ParseValue(s, ref pos);
                arr.Add(val);
                SkipWhitespace(s, ref pos);
                if (pos >= s.Length)
                    throw new FormatException("JSON Array 未闭合");
                if (s[pos] == ']')
                {
                    pos++;
                    return arr;
                }
                if (s[pos] != ',')
                    throw new FormatException("JSON Array 期望 ',' 或 ']'，位置: " + pos);
                pos++;
            }
        }

        private static string ParseString(string s, ref int pos)
        {
            pos++; // 跳过起始 '"'
            var sb = new StringBuilder();
            while (pos < s.Length)
            {
                char c = s[pos++];
                if (c == '"')
                    return sb.ToString();
                if (c == '\\')
                {
                    if (pos >= s.Length) throw new FormatException("JSON 字符串转义未完成");
                    char esc = s[pos++];
                    switch (esc)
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
                            if (pos + 4 > s.Length) throw new FormatException("非法的 \\uXXXX 转义");
                            string hex = s.Substring(pos, 4);
                            int code = int.Parse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                            pos += 4;
                            sb.Append((char)code);
                            break;
                        default:
                            throw new FormatException("未知转义字符 \\" + esc);
                    }
                }
                else
                {
                    if(c<32)throw new FormatException("JSON control character");
                    sb.Append(c);
                }
            }
            throw new FormatException("JSON 字符串缺少闭合引号");
        }

        private static JsonNode ParseNumber(string s, ref int pos)
        {
            int start = pos;
            if (s[pos] == '-') pos++;
            while (pos < s.Length && s[pos] >= '0' && s[pos] <= '9') pos++;
            if (pos < s.Length && s[pos] == '.')
            {
                pos++;
                while (pos < s.Length && s[pos] >= '0' && s[pos] <= '9') pos++;
            }
            if (pos < s.Length && (s[pos] == 'e' || s[pos] == 'E'))
            {
                pos++;
                if (pos < s.Length && (s[pos] == '+' || s[pos] == '-')) pos++;
                while (pos < s.Length && s[pos] >= '0' && s[pos] <= '9') pos++;
            }
            string raw = s.Substring(start, pos - start);
            if(!System.Text.RegularExpressions.Regex.IsMatch(raw,@"\A-?(0|[1-9][0-9]*)(\.[0-9]+)?([Ee][+-]?[0-9]+)?\z"))
                throw new FormatException("Invalid JSON number");
            double d = double.Parse(raw, NumberStyles.Float, CultureInfo.InvariantCulture);
            return Number(d, raw);
        }
    }
}
