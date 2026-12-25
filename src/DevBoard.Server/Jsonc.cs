using System.Text;

namespace DevBoard.Server;

/// <summary>JSONC（带 // 与 /* */ 注释的 JSON）最小工具：去注释、按路径替换值。</summary>
public static class Jsonc
{
    /// <summary>去掉注释（不伤字符串内的 // 与 /*），保留原长度之外的结构，返回可交给 System.Text.Json 的文本。</summary>
    public static string Strip(string text)
    {
        var sb = new StringBuilder(text.Length);
        bool inString = false, escape = false, line = false, block = false;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i], next = i + 1 < text.Length ? text[i + 1] : '\0';
            if (line) { if (c == '\n') { line = false; sb.Append(c); } continue; }
            if (block) { if (c == '*' && next == '/') { block = false; i++; } continue; }
            if (inString)
            {
                sb.Append(c);
                if (escape) escape = false;
                else if (c == '\\') escape = true;
                else if (c == '"') inString = false;
                continue;
            }
            if (c == '"') { inString = true; sb.Append(c); continue; }
            if (c == '/' && next == '/') { line = true; i++; continue; }
            if (c == '/' && next == '*') { block = true; i++; continue; }
            sb.Append(c);
        }
        return sb.ToString();
    }

    /// <summary>在已去注释的文本里找某个顶层对象属性值 [start,end)；找不到返回 (-1,-1)。</summary>
    public static (int Start, int End) FindValueRange(string json, int objectStart, string key)
    {
        int i = objectStart + 1;
        while (i < json.Length)
        {
            SkipWs(json, ref i);
            if (i >= json.Length || json[i] == '}') break;
            if (json[i] == ',') { i++; continue; }
            if (json[i] != '"') break;
            var (ks, ke) = ReadString(json, i);
            var k = Unescape(json.Substring(ks, ke - ks));
            i = ke + 1;
            SkipWs(json, ref i);
            if (i >= json.Length || json[i] != ':') break;
            i++;
            SkipWs(json, ref i);
            var vs = i;
            var ve = ScanValue(json, i);
            if (k == key) return (vs, ve);
            i = ve;
        }
        return (-1, -1);
    }

    /// <summary>找顶层属性（忽略注释）对应对象体的起始 '{' 下标。</summary>
    public static int FindObjectStart(string json, string key)
    {
        var r = FindValueRange(json, 0, key);
        if (r.Start < 0) return -1;
        var i = r.Start;
        SkipWs(json, ref i);
        return i < json.Length && json[i] == '{' ? i : -1;
    }

    public static string Escape(string s)
    {
        var sb = new StringBuilder(s.Length + 8);
        foreach (var c in s)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default: if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4")); else sb.Append(c); break;
            }
        }
        return sb.ToString();
    }

    private static void SkipWs(string s, ref int i)
    {
        while (i < s.Length && (s[i] == ' ' || s[i] == '\t' || s[i] == '\r' || s[i] == '\n')) i++;
    }
    private static (int, int) ReadString(string s, int i)
    {
        i++; int start = i; bool esc = false;
        while (i < s.Length)
        {
            if (esc) esc = false;
            else if (s[i] == '\\') esc = true;
            else if (s[i] == '"') return (start, i);
            i++;
        }
        return (start, s.Length);
    }
    private static string Unescape(string raw)
    {
        var sb = new StringBuilder(raw.Length);
        for (int i = 0; i < raw.Length; i++)
        {
            if (raw[i] != '\\' || i + 1 >= raw.Length) { sb.Append(raw[i]); continue; }
            var c = raw[++i];
            switch (c)
            {
                case 'n': sb.Append('\n'); break;
                case 'r': sb.Append('\r'); break;
                case 't': sb.Append('\t'); break;
                case 'u' when i + 4 < raw.Length:
                    sb.Append((char)Convert.ToInt32(raw.Substring(i + 1, 4), 16)); i += 4; break;
                default: sb.Append(c); break;
            }
        }
        return sb.ToString();
    }
    private static int ScanValue(string s, int i)
    {
        if (i >= s.Length) return i;
        if (s[i] == '"') { var (_, e) = ReadString(s, i); return e + 1; }
        if (s[i] == '{' || s[i] == '[')
        {
            char open = s[i], close = open == '{' ? '}' : ']';
            int depth = 0; bool inStr = false, esc = false;
            while (i < s.Length)
            {
                char c = s[i];
                if (inStr)
                {
                    if (esc) esc = false;
                    else if (c == '\\') esc = true;
                    else if (c == '"') inStr = false;
                }
                else if (c == '"') inStr = true;
                else if (c == open) depth++;
                else if (c == close) { depth--; if (depth == 0) return i + 1; }
                i++;
            }
            return i;
        }
        while (i < s.Length && s[i] != ',' && s[i] != '}' && s[i] != ']' && s[i] != '\n' && s[i] != '\r') i++;
        return i;
    }
}
