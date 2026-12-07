using System.Text;
using ACadSharp.Tables;

namespace DwgView.Core;

/// <summary>
/// Reads AutoCAD SHX shape fonts and the MText codes Datum strokes.
/// Font files come from each installed Autodesk product's Fonts folder and from the per-user Support folders.
/// A missing font or glyph falls back to one Arial label for that line.
/// </summary>
sealed class ShxFont
{

    static readonly (float X, float Y)[] Directions =
    [
        (1f, 0f), (1f, 0.5f), (1f, 1f), (0.5f, 1f), (0f, 1f), (-0.5f, 1f), (-1f, 1f), (-1f, 0.5f),
        (-1f, 0f), (-1f, -0.5f), (-1f, -1f), (-0.5f, -1f), (0f, -1f), (0.5f, -1f), (1f, -1f), (1f, -0.5f)
    ];

    static readonly object Gate = new();
    static Dictionary<string, string>? _files;
    static readonly Dictionary<string, ShxFont?> Cache = new(StringComparer.OrdinalIgnoreCase);

    readonly Dictionary<int, byte[]> _bytes;
    readonly Dictionary<int, Glyph> _glyphs = new();
    readonly HashSet<int> _open = new();
    readonly object _glyphGate = new();
    readonly bool _unicode;

    ShxFont(int above, bool unicode, Dictionary<int, byte[]> bytes)
    {
        Above = above;
        _unicode = unicode;
        _bytes = bytes;
    }

    public int Above { get; }

    internal readonly record struct Glyph(float Advance, float[] Segments);

    internal readonly record struct Run(string? Font, string Text, double Height = 1, double? Width = null);

    internal static ShxFont? For(TextStyle? style)
    {
        if (style is null || IsTrueType(style))
        {
            return null;
        }

        return Open(style.Filename);
    }

    internal static bool IsTrueType(TextStyle style)
    {
        var name = style.Filename ?? "";
        return name.EndsWith(".ttf", StringComparison.OrdinalIgnoreCase) || style.TrueType != FontFlags.Regular;
    }

    internal static ShxFont? Open(string? filename)
    {
        var path = Find(filename);
        if (path is null)
        {
            return null;
        }

        lock (Gate)
        {
            if (Cache.TryGetValue(path, out var cached))
            {
                return cached;
            }

            var font = TryParse(path);
            Cache[path] = font;
            return font;
        }
    }

    internal bool TryGlyph(int code, out Glyph glyph)
    {
        if (code <= 0)
        {
            glyph = default;
            return false;
        }

        lock (_glyphGate)
        {
            if (_glyphs.TryGetValue(code, out glyph))
            {
                return true;
            }

            if (!_bytes.TryGetValue(code, out var data))
            {
                glyph = default;
                return false;
            }

            if (!_open.Add(code))
            {
                glyph = default;
                return false;
            }

            try
            {
                glyph = Build(data);
                _glyphs[code] = glyph;
                return true;
            }
            finally
            {
                _open.Remove(code);
            }
        }
    }

    internal bool TryMap(char ch, out Glyph glyph)
    {
        if (TryGlyph(ch, out glyph))
        {
            return true;
        }

        if (ch == '\u2205' && TryGlyph(0x00D8, out glyph))
        {
            return true;
        }

        if (ch == '\u00D8' && TryGlyph(0x2205, out glyph))
        {
            return true;
        }

        glyph = default;
        return false;
    }

    // \P starts a line. Braces push and pop the font, height, and width. \H and \W change size.
    // Font-change runs stay intact. Overline, underline, and strike codes are skipped.
    internal static List<List<Run>> Decode(string value, double baseHeight)
    {
        var lines = new List<List<Run>>();
        var runs = new List<Run>();
        var font = (string?)null;
        var height = 1.0;
        double? width = null;
        var stack = new Stack<(string? Font, double Height, double? Width)>();
        var text = new StringBuilder();

        void Flush()
        {
            if (text.Length == 0)
            {
                return;
            }

            runs.Add(new Run(font, text.ToString(), height, width));
            text.Clear();
        }

        void Break()
        {
            Flush();
            lines.Add(runs);
            runs = new List<Run>();
        }

        for (var i = 0; i < value.Length; i++)
        {
            var ch = value[i];
            if (ch == '{')
            {
                Flush();
                stack.Push((font, height, width));
                continue;
            }

            if (ch == '}' && stack.Count > 0)
            {
                Flush();
                (font, height, width) = stack.Pop();
                continue;
            }

            if (ch == '\n')
            {
                Break();
                continue;
            }

            if (ch == '\r')
            {
                continue;
            }

            if (ch == '\\' && i + 1 < value.Length)
            {
                var next = value[i + 1];
                if (next == 'P')
                {
                    i++;
                    Break();
                    continue;
                }

                if (next == 'p')
                {
                    i = SkipSemi(value, i + 2);
                    continue;
                }

                if (next is 'f' or 'F')
                {
                    Flush();
                    var named = ReadFont(value, i + 2, out var end);
                    if (!string.IsNullOrWhiteSpace(named))
                    {
                        font = named;
                    }

                    i = end;
                    continue;
                }

                if (next == 'S')
                {
                    i = AppendStack(value, i + 2, text);
                    continue;
                }

                if (next is 'H' or 'W')
                {
                    Flush();
                    if (TryFactor(value, i + 2, out var number, out var relative, out var end))
                    {
                        if (next == 'H')
                        {
                            height = relative || baseHeight <= 1e-9 ? height * number : number / baseHeight;
                        }
                        else
                        {
                            width = relative ? (width ?? 1) * number : number;
                        }
                    }

                    i = end;
                    continue;
                }

                if (next is 'Q' or 'C' or 'T' or 'A' or 'c')
                {
                    i = SkipSemi(value, i + 2);
                    continue;
                }

                if (next is 'L' or 'l' or 'O' or 'o' or 'K' or 'k')
                {
                    i++;
                    continue;
                }

                if (next == '~')
                {
                    text.Append(' ');
                    i++;
                    continue;
                }

                if (next is '\\' or '{' or '}')
                {
                    text.Append(next);
                    i++;
                    continue;
                }

                if (next is 'U' or 'u' && i + 2 < value.Length && value[i + 2] == '+')
                {
                    i = AppendUnicode(value, i + 3, text);
                    continue;
                }
            }

            if (ch == '%' && i + 2 < value.Length && value[i + 1] == '%' && TryPercent(value, i, text, out var percentEnd))
            {
                i = percentEnd;
                continue;
            }

            text.Append(ch);
        }

        Flush();
        lines.Add(runs);
        return lines;
    }

    static string? Find(string? filename)
    {
        if (string.IsNullOrWhiteSpace(filename))
        {
            return null;
        }

        var name = Path.GetFileName(filename.Trim());
        if (name.Length == 0)
        {
            return null;
        }

        var map = Files();
        if (map.TryGetValue(name, out var path))
        {
            return path;
        }

        if (!Path.HasExtension(name) && map.TryGetValue(name + ".shx", out path))
        {
            return path;
        }

        return null;
    }

    static IEnumerable<string> FontRoots()
    {
        foreach (var special in new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 })
        {
            var autodesk = Path.Combine(Environment.GetFolderPath(special), "Autodesk");
            if (!Directory.Exists(autodesk))
            {
                continue;
            }

            IEnumerable<string> products;
            try
            {
                products = Directory.EnumerateDirectories(autodesk);
            }
            catch (IOException)
            {
                continue;
            }
            catch (UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var product in products)
            {
                var fonts = Path.Combine(product, "Fonts");
                if (Directory.Exists(fonts))
                {
                    yield return fonts;
                }
            }
        }

        var roaming = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Autodesk");
        if (!Directory.Exists(roaming))
        {
            yield break;
        }

        IEnumerable<string> support;
        try
        {
            support = Directory.EnumerateDirectories(roaming, "Support", SearchOption.AllDirectories);
        }
        catch (IOException)
        {
            yield break;
        }
        catch (UnauthorizedAccessException)
        {
            yield break;
        }

        foreach (var folder in support)
        {
            yield return folder;
        }
    }

    static Dictionary<string, string> Files()
    {
        if (_files is not null)
        {
            return _files;
        }

        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in FontRoots())
        {
            try
            {
                if (!Directory.Exists(root))
                {
                    continue;
                }

                foreach (var file in Directory.EnumerateFiles(root, "*.shx"))
                {
                    var name = Path.GetFileName(file);
                    if (!map.ContainsKey(name))
                    {
                        map[name] = file;
                    }
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        _files = map;
        return map;
    }

    static ShxFont? TryParse(string path)
    {
        try
        {
            return Parse(File.ReadAllBytes(path));
        }
        catch (IOException)
        {
            return null;
        }
    }

    static ShxFont? Parse(byte[] bytes)
    {
        var end = Array.IndexOf(bytes, (byte)0x1A);
        if (end < 8 || end + 1 >= bytes.Length)
        {
            return null;
        }

        var header = Encoding.ASCII.GetString(bytes, 0, end);
        if (header.Contains("unifont", StringComparison.OrdinalIgnoreCase))
        {
            return ParseUnifont(bytes, end + 1);
        }

        if (header.Contains("shapes", StringComparison.OrdinalIgnoreCase))
        {
            return ParseShapes(bytes, end + 1);
        }

        return null;
    }

    static ShxFont? ParseUnifont(byte[] bytes, int p)
    {
        if (p + 6 > bytes.Length)
        {
            return null;
        }

        var count = BitConverter.ToInt32(bytes, p);
        p += 4;
        var infoLen = BitConverter.ToInt16(bytes, p);
        p += 2;
        if (count < 2 || infoLen < 4 || p + infoLen > bytes.Length)
        {
            return null;
        }

        var info = bytes.AsSpan(p, infoLen);
        p += infoLen;
        var zero = info.IndexOf((byte)0);
        if (zero < 0 || zero + 1 >= info.Length || info[zero + 1] == 0)
        {
            return null;
        }

        var glyphs = new Dictionary<int, byte[]>();
        for (var i = 0; i < count - 1; i++)
        {
            if (p + 4 > bytes.Length)
            {
                return null;
            }

            var code = BitConverter.ToUInt16(bytes, p);
            p += 2;
            var len = BitConverter.ToUInt16(bytes, p);
            p += 2;
            if (p + len > bytes.Length)
            {
                return null;
            }

            if (code != 0)
            {
                glyphs[code] = Bytecode(bytes.AsSpan(p, len));
            }

            p += len;
        }

        return new ShxFont(info[zero + 1], unicode: true, glyphs);
    }

    static ShxFont? ParseShapes(byte[] bytes, int p)
    {
        if (p + 6 > bytes.Length)
        {
            return null;
        }

        p += 4;
        var count = BitConverter.ToUInt16(bytes, p);
        p += 2;
        if (count == 0 || p + count * 4 > bytes.Length)
        {
            return null;
        }

        var index = new (ushort Code, ushort Len)[count];
        for (var i = 0; i < count; i++)
        {
            index[i] = (BitConverter.ToUInt16(bytes, p), BitConverter.ToUInt16(bytes, p + 2));
            p += 4;
        }

        var glyphs = new Dictionary<int, byte[]>();
        var above = 0;
        foreach (var (code, len) in index)
        {
            if (p + len > bytes.Length)
            {
                return null;
            }

            var data = bytes.AsSpan(p, len);
            p += len;
            if (code == 0)
            {
                var zero = data.IndexOf((byte)0);
                if (zero >= 0 && zero + 1 < data.Length)
                {
                    above = data[zero + 1];
                }

                continue;
            }

            glyphs[code] = Bytecode(data);
        }

        if (glyphs.Count == 0)
        {
            return null;
        }

        // Linetype shape files often have no font header. Callers that stroke text
        // divide by Above; the linetype stamper uses the segment scale instead.
        return new ShxFont(above == 0 ? 1 : above, unicode: false, glyphs);
    }

    static byte[] Bytecode(ReadOnlySpan<byte> data)
    {
        var zero = data.IndexOf((byte)0);
        if (zero < 0)
        {
            return data.ToArray();
        }

        if (zero + 1 >= data.Length)
        {
            return [];
        }

        return data[(zero + 1)..].ToArray();
    }

    Glyph Build(byte[] data)
    {
        var state = new State();
        Execute(data, state);
        return new Glyph((float)state.X, state.Segs.Count == 0 ? [] : state.Segs.ToArray());
    }

    void Execute(byte[] data, State state)
    {
        var i = 0;
        while (i < data.Length && state.Segs.Count < 8000)
        {
            var op = data[i++];
            if (op == 0)
            {
                return;
            }

            if (op >= 16)
            {
                var dir = Directions[op & 0x0F];
                var length = (op >> 4) * state.Scale;
                state.Move(state.X + dir.X * length, state.Y + dir.Y * length);
                continue;
            }

            switch (op)
            {
                case 1:
                    state.Pen = true;
                    break;
                case 2:
                    state.Pen = false;
                    break;
                case 3:
                    if (!Take(data, ref i, out var divisor) || divisor == 0)
                    {
                        return;
                    }

                    state.Scale /= divisor;
                    break;
                case 4:
                    if (!Take(data, ref i, out var factor))
                    {
                        return;
                    }

                    state.Scale *= factor;
                    break;
                case 5:
                    if (state.Stack.Count < 4)
                    {
                        state.Stack.Push((state.X, state.Y));
                    }

                    break;
                case 6:
                    if (state.Stack.Count > 0)
                    {
                        var popped = state.Stack.Pop();
                        state.X = popped.X;
                        state.Y = popped.Y;
                    }

                    break;
                case 7:
                    var shape = _unicode ? ReadWord(data, ref i) : Take(data, ref i, out var one) ? one : -1;
                    if (shape > 0)
                    {
                        DrawSubshape(shape, state);
                    }

                    break;
                case 8:
                    if (!Take(data, ref i, out var dx) || !Take(data, ref i, out var dy))
                    {
                        return;
                    }

                    state.Move(state.X + Signed(dx) * state.Scale, state.Y + Signed(dy) * state.Scale);
                    break;
                case 9:
                    while (Take(data, ref i, out var px) && Take(data, ref i, out var py))
                    {
                        if (px == 0 && py == 0)
                        {
                            break;
                        }

                        state.Move(state.X + Signed(px) * state.Scale, state.Y + Signed(py) * state.Scale);
                    }

                    break;
                case 10:
                    if (!Take(data, ref i, out var radius) || !Take(data, ref i, out var spec))
                    {
                        return;
                    }

                    // Clockwise is the high bit of the packed byte, not a two's-complement negation.
                    Octant(radius * state.Scale, spec, 0, 0, state);
                    break;
                case 11:
                    if (!Take(data, ref i, out var startOff) || !Take(data, ref i, out var endOff) || !Take(data, ref i, out var high) || !Take(data, ref i, out var low) || !Take(data, ref i, out var frac))
                    {
                        return;
                    }

                    Octant((high * 256 + low) * state.Scale, frac, startOff, endOff, state);
                    break;
                case 12:
                    if (!BulgeCommand(data, ref i, state, out var done) || done)
                    {
                        return;
                    }

                    break;
                case 13:
                    while (Take(data, ref i, out var bx) && Take(data, ref i, out var by))
                    {
                        if (bx == 0 && by == 0)
                        {
                            break;
                        }

                        if (!Take(data, ref i, out var bulge))
                        {
                            return;
                        }

                        Bulge(Signed(bx) * state.Scale, Signed(by) * state.Scale, Signed(bulge) / 127.0, state);
                    }

                    break;
                case 14:
                    i = Skip(data, i);
                    break;
            }
        }
    }

    void DrawSubshape(int code, State state)
    {
        if (state.Depth >= 16 || !_bytes.TryGetValue(code, out var data) || !_open.Add(code))
        {
            return;
        }

        state.Depth++;
        try
        {
            Execute(data, state);
        }
        finally
        {
            state.Depth--;
            _open.Remove(code);
        }
    }

    int Skip(byte[] data, int i)
    {
        if ((uint)i >= (uint)data.Length)
        {
            return data.Length;
        }

        var op = data[i++];
        if (op >= 16 || op is 0 or 1 or 2 or 5 or 6 or 14)
        {
            return i;
        }

        var extra = op switch
        {
            3 or 4 => 1,
            7 => _unicode ? 2 : 1,
            8 or 10 => 2,
            11 => 5,
            12 => 3,
            _ => 0
        };
        if (extra > 0)
        {
            return Math.Min(data.Length, i + extra);
        }

        if (op == 9)
        {
            while (i + 1 < data.Length)
            {
                var x = data[i++];
                var y = data[i++];
                if (x == 0 && y == 0)
                {
                    break;
                }
            }
        }
        else if (op == 13)
        {
            while (i + 1 < data.Length)
            {
                var x = data[i++];
                var y = data[i++];
                if (x == 0 && y == 0)
                {
                    break;
                }

                if (i >= data.Length)
                {
                    break;
                }

                i++;
            }
        }

        return i;
    }

    static void Octant(double radius, int spec, int startOff, int endOff, State state)
    {
        if (radius <= 1e-9)
        {
            return;
        }

        var bits = spec & 0xFF;
        var clockwise = (bits & 0x80) != 0;
        var startOct = (bits >> 4) & 7;
        var span = bits & 7;
        if (span == 0)
        {
            span = 8;
        }

        // Code 11: the span nibble counts the end octant, and a 0 end offset
        // means the arc stops on that next boundary (Autodesk's 55°..95° example).
        // Code 10 calls this with both offsets at 0, which still sweeps exactly `span` octants.
        var quarter = Math.PI / 4;
        var unit = quarter / 256.0;
        var startShift = startOff * unit;
        var endShift = (endOff == 0 ? 256 : endOff) * unit;
        double start;
        double sweep;
        if (clockwise)
        {
            start = startOct * quarter - startShift;
            var end = (startOct - span + 1) * quarter - endShift;
            sweep = end - start;
        }
        else
        {
            start = startOct * quarter + startShift;
            var end = (startOct + span - 1) * quarter + endShift;
            sweep = end - start;
        }

        var cx = state.X - radius * Math.Cos(start);
        var cy = state.Y - radius * Math.Sin(start);
        var steps = Math.Clamp((int)Math.Ceiling(Math.Abs(sweep) / (Math.PI / 12)), 1, 48);
        for (var step = 1; step <= steps; step++)
        {
            var angle = start + sweep * step / steps;
            state.Move(cx + radius * Math.Cos(angle), cy + radius * Math.Sin(angle));
        }
    }

    static bool BulgeCommand(byte[] data, ref int i, State state, out bool stop)
    {
        stop = false;
        if (!Take(data, ref i, out var dx) || !Take(data, ref i, out var dy) || !Take(data, ref i, out var bulge))
        {
            stop = true;
            return false;
        }

        Bulge(Signed(dx) * state.Scale, Signed(dy) * state.Scale, Signed(bulge) / 127.0, state);
        return true;
    }

    static void Bulge(double dx, double dy, double bulge, State state)
    {
        var x2 = state.X + dx;
        var y2 = state.Y + dy;
        var chord = Math.Sqrt(dx * dx + dy * dy);
        if (!state.Pen || Math.Abs(bulge) < 1e-6 || chord < 1e-9)
        {
            state.Move(x2, y2);
            return;
        }

        var sweep = 4 * Math.Atan(bulge);
        var sine = Math.Sin(sweep / 2);
        if (Math.Abs(sine) < 1e-8)
        {
            state.Move(x2, y2);
            return;
        }

        var radius = Math.Abs(chord / (2 * sine));
        var dist = Math.Sqrt(Math.Max(0, radius * radius - chord * chord / 4));
        if (Math.Abs(sweep) > Math.PI)
        {
            dist = -dist;
        }

        if (bulge < 0)
        {
            dist = -dist;
        }

        var cx = (state.X + x2) / 2 + (-dy / chord) * dist;
        var cy = (state.Y + y2) / 2 + (dx / chord) * dist;
        var start = Math.Atan2(state.Y - cy, state.X - cx);
        var steps = Math.Clamp((int)(Math.Abs(sweep) / (Math.PI / 8)), 2, 24);
        for (var step = 1; step <= steps; step++)
        {
            var angle = start + sweep * step / steps;
            state.Move(cx + radius * Math.Cos(angle), cy + radius * Math.Sin(angle));
        }
    }

    static int ReadWord(byte[] data, ref int i)
    {
        if (!Take(data, ref i, out var high) || !Take(data, ref i, out var low))
        {
            return -1;
        }

        return (high << 8) | low;
    }

    static bool Take(byte[] data, ref int i, out int value)
    {
        if ((uint)i >= (uint)data.Length)
        {
            value = 0;
            return false;
        }

        value = data[i++];
        return true;
    }

    static int Signed(int value) => value > 127 ? value - 256 : value;

    static bool TryFactor(string value, int start, out double number, out bool relative, out int end)
    {
        number = 0;
        relative = false;
        var i = start;
        while (i < value.Length && value[i] == ' ')
        {
            i++;
        }

        var sign = 1.0;
        if (i < value.Length && value[i] == '+')
        {
            i++;
        }
        else if (i < value.Length && value[i] == '-')
        {
            sign = -1;
            i++;
        }

        var seen = false;
        var dot = false;
        var fraction = 0.1;
        var amount = 0.0;
        for (; i < value.Length; i++)
        {
            var ch = value[i];
            if (ch is >= '0' and <= '9')
            {
                seen = true;
                if (dot)
                {
                    amount += (ch - '0') * fraction;
                    fraction *= 0.1;
                }
                else
                {
                    amount = amount * 10 + (ch - '0');
                }

                continue;
            }

            if (ch == '.' && !dot)
            {
                dot = true;
                seen = true;
                continue;
            }

            break;
        }

        if (!seen || amount == 0)
        {
            end = Math.Max(start, i - 1);
            return false;
        }

        if (i < value.Length && chIsX(value[i]))
        {
            relative = true;
            i++;
        }

        if (i < value.Length && value[i] == ';')
        {
            i++;
        }

        number = amount * sign;
        end = i - 1;
        return true;

        static bool chIsX(char ch) => ch is 'x' or 'X';
    }

    static int SkipSemi(string value, int start)
    {
        var semi = value.IndexOf(';', start);
        return semi < 0 ? value.Length - 1 : semi;
    }

    static string ReadFont(string value, int start, out int end)
    {
        var semi = value.IndexOf(';', start);
        end = semi < 0 ? value.Length - 1 : semi;
        var token = value[start..(semi < 0 ? value.Length : semi)];
        var bar = token.IndexOf('|');
        if (bar >= 0)
        {
            token = token[..bar];
        }

        return token.Trim();
    }

    static int AppendStack(string value, int start, StringBuilder text)
    {
        var semi = value.IndexOf(';', start);
        var end = semi < 0 ? value.Length : semi;
        var body = value[start..end];
        var split = body.IndexOfAny(['^', '/', '#']);
        if (split < 0)
        {
            text.Append(body);
        }
        else
        {
            text.Append(body[..split]);
            text.Append('/');
            text.Append(body[(split + 1)..]);
        }

        return semi < 0 ? value.Length - 1 : semi;
    }

    static int AppendUnicode(string value, int start, StringBuilder text)
    {
        var i = start;
        var code = 0;
        var digits = 0;
        while (i < value.Length && digits < 6 && Uri.IsHexDigit(value[i]))
        {
            code = (code << 4) + Hex(value[i]);
            i++;
            digits++;
        }

        if (digits > 0 && code is > 0 and <= 0xFFFF)
        {
            text.Append((char)code);
        }

        return Math.Max(start, i) - 1;
    }

    static bool TryPercent(string value, int i, StringBuilder text, out int end)
    {
        var code = value[i + 2];
        end = i + 2;
        switch (code)
        {
            case 'c' or 'C':
                text.Append('\u2205');
                return true;
            case 'd' or 'D':
                text.Append('\u00B0');
                return true;
            case 'p' or 'P':
                text.Append('\u00B1');
                return true;
            case '%':
                text.Append('%');
                return true;
            case 'u' or 'U' or 'o' or 'O':
                return true;
            default:
                if (i + 4 < value.Length && char.IsDigit(code) && char.IsDigit(value[i + 3]) && char.IsDigit(value[i + 4]))
                {
                    var number = (code - '0') * 100 + (value[i + 3] - '0') * 10 + (value[i + 4] - '0');
                    end = i + 4;
                    if (number is > 0 and <= 0xFFFF)
                    {
                        text.Append((char)number);
                    }

                    return true;
                }

                return false;
        }
    }

    static int Hex(char ch) => ch switch
    {
        >= '0' and <= '9' => ch - '0',
        >= 'a' and <= 'f' => ch - 'a' + 10,
        _ => ch - 'A' + 10
    };

    sealed class State
    {
        public double X;
        public double Y;
        public double Scale = 1;
        public bool Pen = true;
        public int Depth;
        public readonly Stack<(double X, double Y)> Stack = new();
        public readonly List<float> Segs = new();

        public void Move(double x, double y)
        {
            if (Pen && (Math.Abs(x - X) > 1e-6 || Math.Abs(y - Y) > 1e-6) && double.IsFinite(x) && double.IsFinite(y))
            {
                Segs.Add((float)X);
                Segs.Add((float)Y);
                Segs.Add((float)x);
                Segs.Add((float)y);
            }

            if (double.IsFinite(x) && double.IsFinite(y))
            {
                X = x;
                Y = y;
            }
        }
    }
}
