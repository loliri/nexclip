using System.Globalization;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace NexClip.Desktop.Services;

/// <summary>
/// 剪贴板兜底解析。
///
/// 主捕获链路只认四种标准格式(位图 / 纯文本+HTML / 文件),其余格式一律取不到内容。
/// 本类在主链路落空后接手:枚举剪贴板上剩余的全部格式,逐个尽力解析。
/// 每一轮都遍历所有格式,顺序固定为 图片 → 文本解码 → 字符串提取;
/// 只有所有格式都解析不出任何可读内容时才返回 null。
/// </summary>
internal static class ClipboardFallback
{
    /// <summary>单个格式最多读取的字节数;超出部分截断后再解析,不把大块数据整个读进内存。</summary>
    private const int MaxFormatBytes = 4 * 1024 * 1024;
    /// <summary>一次兜底读取的总量上限。</summary>
    private const long MaxTotalBytes = 32L * 1024 * 1024;
    /// <summary>字符串提取结果的最大字符数。</summary>
    private const int MaxExtractedChars = 100 * 1024;

    /// <summary>剪贴板上的一种原始格式及其数据。</summary>
    public sealed record RawFormat(uint Id, string Name, byte[] Data);

    /// <summary>兜底解析结果:HasImage 为 true 时 Image 有效,否则 Text 非空;SourceFormat 是内容实际来自的格式。</summary>
    public sealed record Result(string? Text, ImageCodec.BitmapCapture Image, bool HasImage, string SourceFormat);

    // ---- 不参与兜底的格式 ----
    // 位图、调色板、图元文件类格式返回的是句柄而不是内存块,无法按字节读取;这些内容主链路已按位图处理。
    private static readonly uint[] SkippedStandardFormats = { 2, 3, 8, 9, 14, 16, 17, 0x81, 0x82, 0x83, 0x8E };
    // 只承载剪贴板协议状态、不含用户复制内容的格式。
    private static readonly HashSet<string> BookkeepingFormats = new(StringComparer.OrdinalIgnoreCase)
    {
        "Preferred DropEffect", "Paste Succeeded", "Ole Private Data", "DataObject", "DataAttributes",
        "Object Descriptor", "Embed Source", "Embedded Object", "Link Source", "Link Source Descriptor",
        "ObjectLink", "OwnerLink",
    };

    private static readonly Dictionary<uint, string> StandardNames = new()
    {
        [1] = "CF_TEXT", [7] = "CF_OEMTEXT", [13] = "CF_UNICODETEXT", [15] = "CF_HDROP",
    };

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly UnicodeEncoding StrictUtf16Le = new(bigEndian: false, byteOrderMark: false, throwOnInvalidBytes: true);
    private static readonly UnicodeEncoding StrictUtf16Be = new(bigEndian: true, byteOrderMark: false, throwOnInvalidBytes: true);
    private static readonly Regex HtmlTagRegex = new("<[^>]*>", RegexOptions.Compiled | RegexOptions.Singleline);

    /// <summary>
    /// 读出剪贴板上所有未被主链路处理的格式的原始字节。须在 UI 线程调用(剪贴板 API 要求)。
    /// 单个格式读取失败只跳过该格式;整个剪贴板打不开时返回空列表。
    /// </summary>
    public static IReadOnlyList<RawFormat> ReadRemainingFormats()
    {
        var result = new List<RawFormat>();
        if (!OpenClipboardWithRetry())
        {
            Log.Debug("兜底解析:剪贴板无法打开,本轮跳过");
            return result;
        }
        try
        {
            long total = 0;
            uint format = 0;
            while ((format = Raw.EnumClipboardFormats(format)) != 0)
            {
                if (SkippedStandardFormats.Contains(format)) continue;
                var name = GetFormatName(format);
                if (BookkeepingFormats.Contains(name)) continue;

                // 延迟渲染的格式在这里才让所有者真正生成数据;所有者失败时返回空句柄,跳过即可。
                var handle = Raw.GetClipboardData(format);
                if (handle == IntPtr.Zero) continue;
                var size = Raw.GlobalSize(handle).ToUInt64();
                if (size == 0) continue;
                var count = (int)Math.Min(size, MaxFormatBytes);
                if (total + count > MaxTotalBytes) continue;

                var pointer = Raw.GlobalLock(handle);
                if (pointer == IntPtr.Zero) continue;
                try
                {
                    var buffer = new byte[count];
                    Marshal.Copy(pointer, buffer, 0, count);
                    total += count;
                    result.Add(new RawFormat(format, name, buffer));
                }
                finally
                {
                    Raw.GlobalUnlock(pointer);
                }
            }
        }
        catch (Exception ex)
        {
            Log.Debug($"兜底解析:读取剪贴板格式失败: {ex.GetType().Name} {ex.Message}");
        }
        finally
        {
            Raw.CloseClipboard();
        }
        return result;
    }

    /// <summary>
    /// 尽力解析一组原始格式。三轮都遍历全部格式:先找能解码的图片,再整体按文本解码,
    /// 最后从数据里提取字符串。任何一轮拿到内容立即返回;全部落空返回 null。
    /// </summary>
    public static async Task<Result?> ParseAsync(IReadOnlyList<RawFormat> formats)
    {
        var ordered = formats
            .Select((format, index) => (format, index))
            .OrderBy(x => PriorityOf(x.format.Id))
            .ThenBy(x => x.index)
            .Select(x => x.format)
            .ToList();

        // 第一轮:图片
        foreach (var format in ordered)
        {
            if (!TryNormalizeImage(format.Data, out var imageBytes)) continue;
            var capture = await ImageCodec.TryDecodeImageBytesAsync(imageBytes);
            if (capture is { Kind: not ImageCodec.BitmapCaptureKind.None })
            {
                return new Result(null, capture.Value, true, format.Name);
            }
        }

        // 第二轮:把整份数据当文本解码
        foreach (var format in ordered)
        {
            var text = TryDecodeText(format.Data);
            if (text is not null) return new Result(text, default, false, format.Name);
        }

        // 第三轮:从数据里提取字符串
        foreach (var format in ordered)
        {
            var text = ExtractStrings(format.Data);
            if (!string.IsNullOrWhiteSpace(text)) return new Result(text, default, false, format.Name);
        }
        return null;
    }

    /// <summary>遍历顺序:纯文本类标准格式 → 应用自定义格式 → 其它标准格式。</summary>
    private static int PriorityOf(uint id) =>
        id is 13 or 1 or 7 ? 0 : id >= 0xC000 ? 1 : 2;

    private static bool OpenClipboardWithRetry()
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            if (attempt > 0) Thread.Sleep(15);
            if (Raw.OpenClipboard(IntPtr.Zero)) return true;
        }
        return false;
    }

    private static string GetFormatName(uint format)
    {
        var buffer = new StringBuilder(256);
        if (Raw.GetClipboardFormatNameW(format, buffer, buffer.Capacity) > 0) return buffer.ToString();
        return StandardNames.TryGetValue(format, out var name) ? name : $"CF_{format}";
    }

    // ===================== 第一轮:图片 =====================

    /// <summary>
    /// 判断数据是否为可直接交给解码器的图片文件字节。PNG/JPEG/GIF/WebP/BMP/TIFF/ICO 原样通过;
    /// 裸 DIB(没有文件头的位图)补上一个文件头后再交给解码器。
    /// </summary>
    private static bool TryNormalizeImage(byte[] data, out byte[] imageBytes)
    {
        imageBytes = data;
        if (data.Length < 8) return false;

        if (data.AsSpan(0, 8).SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A })) return true; // PNG
        if (data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF) return true;                                      // JPEG
        if (data.AsSpan(0, 4).SequenceEqual("GIF8"u8)) return true;
        if (data[0] == 0x42 && data[1] == 0x4D) return true;                                                        // BMP 文件
        if (data.AsSpan(0, 4).SequenceEqual("RIFF"u8) && data.AsSpan(8, 4).SequenceEqual("WEBP"u8)) return true;
        if (data.AsSpan(0, 4).SequenceEqual(new byte[] { 0x49, 0x49, 0x2A, 0x00 })) return true;                   // TIFF
        if (data.AsSpan(0, 4).SequenceEqual(new byte[] { 0x4D, 0x4D, 0x00, 0x2A })) return true;
        if (data.AsSpan(0, 4).SequenceEqual(new byte[] { 0x00, 0x00, 0x01, 0x00 })) return true;                   // ICO

        var dib = TryWrapDib(data);
        if (dib is null) return false;
        imageBytes = dib;
        return true;
    }

    /// <summary>裸 DIB 补上 14 字节 BITMAPFILEHEADER。不是 DIB 结构时返回 null。</summary>
    private static byte[]? TryWrapDib(byte[] data)
    {
        if (data.Length < 40) return null;
        var headerSize = BitConverter.ToInt32(data, 0);
        if (headerSize is not (12 or 40 or 52 or 56 or 64 or 108 or 124)) return null;
        if (data.Length < headerSize) return null;
        var width = BitConverter.ToInt32(data, 4);
        var height = Math.Abs(BitConverter.ToInt32(data, 8));
        if (width == 0 || height == 0 || width > 1 << 20 || height > 1 << 20) return null;

        // 调色板大小:像素位宽 ≤ 8 位时为未压缩位图自带色表
        long colors = 0;
        if (headerSize >= 40)
        {
            var bitCount = BitConverter.ToUInt16(data, 14);
            var colorsUsed = BitConverter.ToUInt32(data, 32);
            if (bitCount <= 8) colors = colorsUsed != 0 ? colorsUsed : 1L << bitCount;
        }
        var offset = 14 + headerSize + colors * 4;
        if (offset > data.Length) return null;

        var bmp = new byte[14 + data.Length];
        bmp[0] = 0x42;
        bmp[1] = 0x4D;
        BitConverter.GetBytes(14 + data.Length).CopyTo(bmp, 2);
        BitConverter.GetBytes((int)offset).CopyTo(bmp, 10);
        data.CopyTo(bmp, 14);
        return bmp;
    }

    // ===================== 第二轮:文本解码 =====================

    /// <summary>把整份数据按文本解码;解码不出可读文本(或数据明显是二进制)时返回 null。</summary>
    private static string? TryDecodeText(byte[] data)
    {
        // 去掉结尾的 NUL 终止符
        var end = data.Length;
        while (end > 0 && data[end - 1] == 0) end--;
        if (end == 0) return null;
        var body = data.AsSpan(0, end);

        string? text;
        if (body.StartsWith(new byte[] { 0xEF, 0xBB, 0xBF }))
        {
            text = DecodeStrict(StrictUtf8, body[3..]);
        }
        else if (body.StartsWith(new byte[] { 0xFF, 0xFE }) && body.Length >= 4)
        {
            text = DecodeStrict(StrictUtf16Le, body[2..]);
        }
        else if (body.StartsWith(new byte[] { 0xFE, 0xFF }) && body.Length >= 4)
        {
            text = DecodeStrict(StrictUtf16Be, body[2..]);
        }
        else if (LooksLikeUtf16Le(body))
        {
            text = DecodeStrict(StrictUtf16Le, body);
        }
        else
        {
            if (IsBinary(body)) return null;
            // 先严格解码,都不成立再按系统代码页宽松解码
            text = DecodeStrict(StrictUtf8, body)
                ?? DecodeStrict(StrictUtf16Le, body)
                ?? DecodeWideChar(54936, Raw.MbErrInvalidChars, body)
                ?? DecodeWideChar(Raw.GetACP(), 0, body);
        }
        if (text is null || !IsReadable(text)) return null;
        // 整理后可能为空(例如只有控制字的 RTF),视为此格式没有可读文本
        var cleaned = CleanUpText(text);
        return string.IsNullOrWhiteSpace(cleaned) ? null : cleaned;
    }

    /// <summary>UTF-16LE 文本的特征:字节数为偶数,且奇数位置(高位字节)大量为 0。</summary>
    private static bool LooksLikeUtf16Le(ReadOnlySpan<byte> body) =>
        body.Length >= 4 && body.Length % 2 == 0 && CountZeroOddBytes(body) * 2 >= body.Length / 2;

    private static int CountZeroOddBytes(ReadOnlySpan<byte> body)
    {
        var zeros = 0;
        for (var i = 1; i < body.Length; i += 2)
        {
            if (body[i] == 0) zeros++;
        }
        return zeros;
    }

    /// <summary>控制字节(除制表、换行、回车)占比超过 5% 视为二进制数据。</summary>
    private static bool IsBinary(ReadOnlySpan<byte> body)
    {
        var controls = 0;
        foreach (var b in body)
        {
            if (b < 0x20 && b is not 9 or 10 or 13) controls++;
        }
        return controls * 20 > body.Length;
    }

    private static string? DecodeStrict(Encoding encoding, ReadOnlySpan<byte> data)
    {
        try
        {
            return encoding.GetString(data);
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }

    private static string? DecodeWideChar(uint codePage, uint flags, ReadOnlySpan<byte> data)
    {
        var buffer = new char[data.Length];
        var written = Raw.MultiByteToWideChar(codePage, flags, data, data.Length, buffer, buffer.Length);
        return written > 0 ? new string(buffer, 0, written) : null;
    }

    /// <summary>
    /// 解码结果是否算"可读文本":至少有一个非空白字符,且不含控制字符、替换字符和不成对的代理项。
    /// 文本里允许出现 \t \n \r。
    /// </summary>
    private static bool IsReadable(string text)
    {
        var meaningful = 0;
        foreach (var c in text)
        {
            if (c is '\t' or '\n' or '\r') continue;
            if (char.IsControl(c) || c == '\uFFFD' || char.IsSurrogate(c)) return false;
            if (!char.IsWhiteSpace(c)) meaningful++;
        }
        return meaningful > 0;
    }

    // ===================== 第三轮:字符串提取 =====================

    /// <summary>
    /// 从数据里提取连续的可读字符串。宽字符(UTF-16)与单字节两种扫描各做一次,取内容更多的那种:
    /// 避免把纯 ASCII 数据按 UTF-16 误读成一串乱码。
    /// </summary>
    private static string? ExtractStrings(byte[] data)
    {
        var wide = ExtractWide(data);
        var narrow = ExtractNarrow(data);
        string? text;
        if (wide.Length * 2 > narrow.Length) text = wide.Length > 0 ? wide.ToString() : null;
        else text = narrow.Length > 0 ? narrow.ToString() : null;
        if (text is null) return null;
        return text.Length > MaxExtractedChars ? text[..MaxExtractedChars] : text;
    }

    private static StringBuilder ExtractWide(byte[] data)
    {
        var result = new StringBuilder();
        var run = new StringBuilder();
        for (var i = 0; i + 1 < data.Length; i += 2)
        {
            var c = (char)(data[i] | data[i + 1] << 8);
            if (IsExtractable(c))
            {
                run.Append(c);
            }
            else
            {
                FlushRun(result, run, 4);
            }
        }
        FlushRun(result, run, 4);
        return result;
    }

    private static StringBuilder ExtractNarrow(byte[] data)
    {
        var result = new StringBuilder();
        var run = new StringBuilder();
        foreach (var b in data)
        {
            if (b >= 0x20 && b < 0x7F)
            {
                run.Append((char)b);
            }
            else
            {
                FlushRun(result, run, 6);
            }
        }
        FlushRun(result, run, 6);
        return result;
    }

    /// <summary>宽字符可提取条件:可见字符或空白(不含 NUL 和控制字符)。</summary>
    private static bool IsExtractable(char c) => c != '\0' && !char.IsControl(c);

    /// <summary>把一段连续字符串并入结果;去掉首尾空白后不足最小长度的丢弃。</summary>
    private static void FlushRun(StringBuilder result, StringBuilder run, int minLength)
    {
        if (run.Length > 0)
        {
            var piece = run.ToString().Trim();
            if (piece.Length >= minLength)
            {
                if (result.Length > 0) result.Append('\n');
                result.Append(piece);
            }
            run.Clear();
        }
    }

    /// <summary>
    /// 对解码出的文本做最小限度的整理,让它成为可读文本:
    /// RTF 源码去掉控制字,HTML 源码去掉标签。其它文本原样返回。
    /// </summary>
    private static string CleanUpText(string text)
    {
        var trimmed = text.TrimStart('\uFEFF');
        if (trimmed.StartsWith("{\\rtf", StringComparison.OrdinalIgnoreCase))
        {
            return RtfToText(trimmed);
        }
        if (trimmed.Contains("<!--StartFragment", StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains("<body", StringComparison.OrdinalIgnoreCase))
        {
            return WebUtility.HtmlDecode(HtmlTagRegex.Replace(trimmed, " "));
        }
        return text;
    }

    /// <summary>
    /// RTF 源码转纯文本:忽略字体表、颜色表、图片等不承载正文的组,去掉控制字,
    /// 还原换行、制表、转义字符与 \uN 表示的字符。
    /// </summary>
    private static string RtfToText(string rtf)
    {
        var output = new StringBuilder(rtf.Length / 2);
        // 栈里每项表示对应的花括号组是否为"被忽略的组";栈底常驻一个根组,简化出栈判断
        var groups = new Stack<bool>();
        groups.Push(false);
        var ignoredGroups = 0;
        // \ucN 指定每个 \uN 之后跟多少个替代字符,这些替代字符要丢弃
        var fallbackChars = 1;
        var skipFallback = 0;

        var i = 0;
        while (i < rtf.Length)
        {
            var c = rtf[i];
            if (c == '{')
            {
                groups.Push(false);
                i++;
                continue;
            }
            if (c == '}')
            {
                if (groups.Count > 1 && groups.Pop()) ignoredGroups--;
                i++;
                continue;
            }

            if (c == '\\')
            {
                i++;
                var wordStart = i;
                while (i < rtf.Length && char.IsAsciiLetter(rtf[i])) i++;
                var word = rtf[wordStart..i];
                var param = int.MinValue;
                if (i < rtf.Length && (char.IsAsciiDigit(rtf[i]) || rtf[i] == '-'))
                {
                    var numberStart = i;
                    i++;
                    while (i < rtf.Length && char.IsAsciiDigit(rtf[i])) i++;
                    int.TryParse(rtf.AsSpan(numberStart, i - numberStart), NumberStyles.Integer,
                        CultureInfo.InvariantCulture, out param);
                }
                if (i < rtf.Length && rtf[i] == ' ') i++;

                if (word.Length > 0)
                {
                    switch (word)
                    {
                        case "par":
                        case "line":
                        case "row":
                            AppendText('\n');
                            break;
                        case "cell":
                        case "tab":
                            AppendText('\t');
                            break;
                        case "u":
                            if (param != int.MinValue)
                            {
                                AppendText((char)(param < 0 ? param + 65536 : param));
                                skipFallback = fallbackChars;
                            }
                            break;
                        case "uc":
                            if (param >= 0) fallbackChars = param;
                            break;
                        default:
                            if (IgnoredDestinations.Contains(word)) IgnoreCurrentGroup();
                            break;
                    }
                    continue;
                }

                // 控制符号(无控制字)
                if (i >= rtf.Length) break;
                var symbol = rtf[i];
                i++;
                switch (symbol)
                {
                    case '\\' when i < rtf.Length:
                        // \*\xxx 标记一个可被忽略的组;连同其后的控制字一起丢弃
                        if (rtf[i] == '*')
                        {
                            i++;
                            while (i < rtf.Length && char.IsAsciiLetter(rtf[i])) i++;
                            if (i < rtf.Length && rtf[i] == ' ') i++;
                            IgnoreCurrentGroup();
                        }
                        break;
                    case '{':
                    case '}':
                        AppendText(symbol);
                        break;
                    case '~':
                        AppendText(' ');
                        break;
                    case '-':
                        break;
                    case '_':
                        AppendText('-');
                        break;
                    case '\'' when i + 1 < rtf.Length:
                        if (byte.TryParse(rtf.AsSpan(i, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var value))
                        {
                            AppendText((char)value);
                        }
                        i += 2;
                        break;
                }
                continue;
            }

            // 普通字符:RTF 源码里的换行只是排版,丢弃
            if (c != '\r' && c != '\n') AppendText(c);
            i++;
        }
        return output.ToString().Trim();

        void AppendText(char value)
        {
            if (ignoredGroups > 0) return;
            if (skipFallback > 0)
            {
                skipFallback--;
                return;
            }
            output.Append(value);
        }

        void IgnoreCurrentGroup()
        {
            if (groups.Peek()) return;
            groups.Pop();
            groups.Push(true);
            ignoredGroups++;
        }
    }

    private static readonly HashSet<string> IgnoredDestinations = new(StringComparer.Ordinal)
    {
        "fonttbl", "colortbl", "stylesheet", "info", "pict", "object", "themedata", "datastore",
        "listtable", "listoverridetable", "rsidtbl", "latentstyles", "generator", "xmlnstbl",
        "header", "headerl", "headerr", "headerf", "footer", "footerl", "footerr", "footerf",
        "footnote",
    };

    /// <summary>读取剪贴板原始格式的 Win32 调用;只在本类内使用,不与主链路的 WinRT 读取混用。</summary>
    private static class Raw
    {
        /// <summary>MultiByteToWideChar:遇到非法字节序列时失败,而不是替换成替换字符。</summary>
        internal const uint MbErrInvalidChars = 0x00000008;

        [DllImport("user32.dll", SetLastError = true)]
        internal static extern bool OpenClipboard(IntPtr hWndNewOwner);

        [DllImport("user32.dll", SetLastError = true)]
        internal static extern bool CloseClipboard();

        [DllImport("user32.dll", SetLastError = true)]
        internal static extern uint EnumClipboardFormats(uint format);

        [DllImport("user32.dll", SetLastError = true)]
        internal static extern IntPtr GetClipboardData(uint uFormat);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        internal static extern int GetClipboardFormatNameW(uint format, StringBuilder lpszFormatName, int cchMaxCount);

        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern UIntPtr GlobalSize(IntPtr hMem);

        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern IntPtr GlobalLock(IntPtr hMem);

        [DllImport("kernel32.dll")]
        internal static extern bool GlobalUnlock(IntPtr hMem);

        [DllImport("kernel32.dll")]
        internal static extern uint GetACP();

        [DllImport("kernel32.dll")]
        internal static extern int MultiByteToWideChar(uint codePage, uint dwFlags, ReadOnlySpan<byte> lpMultiByteStr,
            int cbMultiByte, [Out] char[] lpWideCharStr, int cchWideChar);
    }
}
