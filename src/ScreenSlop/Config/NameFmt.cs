using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace ScreenSlop;

public static class NameFmt
{
    public readonly record struct TokenDef(string Token, string InsertText, string DescZh, string DescEn);
    public readonly record struct CatDef(string NameZh, string NameEn, TokenDef[] Tokens);
    public readonly record struct CaptureMeta(int Width, int Height, string WindowTitle, string ProcessName);

    // Ordered longest-first inside OrderedKeys so single-pass prefix matching never confuses %width/%w, %height/%h, %yy/%y, %mon2/%mo
    private static readonly string[] OrderedKeys =
    [
        "radjective", "ranimal", "remoji",
        "height", "width",
        "mon2", "unix", "guid",
        "iAa", "mon", "rna", "uln",
        "yy", "mo", "w2", "wy", "mi", "ms", "pm", "pn",
        "ia", "ib", "ix", "rn", "ra", "rx", "rf",
        "un", "cn",
        "y", "w", "d", "h", "s", "i", "t"
    ];

    private const string CharsDigits = "0123456789";
    private const string CharsHex = "0123456789abcdef";
    private const string CharsBase36 = "0123456789abcdefghijklmnopqrstuvwxyz";
    private const string CharsBase62 = "0123456789abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ";
    private const string CharsAlnumRand = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz";
    // ShareX unambiguous alphanumeric (omits 0, O, o, 1, I, l)
    private const string CharsUnambiguous = "23456789ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz";

    private static readonly string[] Adjectives =
    [
        "Agile", "Amber", "Ancient", "Astral", "Bold", "Brave", "Bright", "Brisk",
        "Calm", "Clever", "Cobalt", "Cool", "Cosmic", "Crisp", "Crystal", "Cyber",
        "Dapper", "Daring", "Eager", "Electric", "Epic", "Fierce", "Frosty", "Gentle",
        "Gilded", "Golden", "Grand", "Happy", "Keen", "Lively", "kind", "Lucky",
        "Lunar", "Mighty", "Misty", "Modern", "Nimble", "Noble", "Plucky", "Polite",
        "Proud", "Quick", "Quiet", "Radiant", "Rapid", "Royal", "Rustic", "Sharp",
        "Shiny", "Silent", "Silver", "Sleek", "Smart", "Solar", "Solid", "steady",
        "Stellar", "Sunny", "Super", "Swift", "Tidy", "Urban", "Vivid", "Wild"
    ];

    private static readonly string[] Animals =
    [
        "Alpaca", "Badger", "Bear", "Beaver", "Bison", "Bobcat", "Condor", "Cougar",
        "Coyote", "Crane", "Crow", "Dolphin", "Dragon", "Eagle", "Falcon", "Ferret",
        "Finch", "Fox", "Gazelle", "Gecko", "gibbon", "Hawk", "Heron", "Husky",
        "Ibis", "Jaguar", "Kestrel", "Kiwi", "Koala", "Lemur", "Leopard", "Lion",
        "Llama", "Lynx", "Macaw", "Manta", "Marlin", "Marten", "Meerkat", "Moose",
        "Narwhal", "Ocelot", "Orca", "Osprey", "Otter", "Owl", "Panda", "Panther",
        "Parrot", "Pelican", "Penguin", "Phoenix", "Puma", "Quail", "Rabbit", "Raven",
        "RedPanda", "Robin", "Seal", "Shark", "Sparrow", "Tiger", "Toucan", "Wolf"
    ];

    private static readonly string[] Emojis =
    [
        "😀", "😎", "🚀", "✨", "🔥", "⚡", "🎯", "🎨",
        "📷", "🌙", "⭐", "🍀", "🦊", "🐼", "🦉", "🐳",
        "🍎", "🍋", "💎", "🎵", "🎲", "🧩", "🛸", "🌈"
    ];

    private static readonly CatDef CatWindow = new("窗口", "Window",
    [
        new("%t",  "%t",  "活动窗口标题",     "Active window title"),
        new("%pn", "%pn", "活动窗口的进程名", "Active window process name")
    ]);

    private static readonly CatDef CatDateTime = new("日期时间", "Date & Time",
    [
        new("%y",    "%y",    "当前年",                 "Current year (4 digits)"),
        new("%yy",   "%yy",   "当前年（2 位数字）",     "Current year (2 digits)"),
        new("%mo",   "%mo",   "当前月",                 "Current month"),
        new("%mon",  "%mon",  "当月名称（本地语言）",   "Month name (local)"),
        new("%mon2", "%mon2", "当月名称（英语）",       "Month name (English)"),
        new("%w",    "%w",    "周几（本地语言）",       "Day of week (local)"),
        new("%w2",   "%w2",   "周几（英语）",           "Day of week (English)"),
        new("%wy",   "%wy",   "周数",                   "Week of year"),
        new("%d",    "%d",    "当前日",                 "Current day"),
        new("%h",    "%h",    "当前小时",               "Current hour"),
        new("%mi",   "%mi",   "当前分",                 "Current minute"),
        new("%s",    "%s",    "当前秒",                 "Current second"),
        new("%ms",   "%ms",   "当前毫秒",               "Current millisecond"),
        new("%pm",   "%pm",   "上午/下午",              "AM / PM"),
        new("%unix", "%unix", "Unix 时间戳",            "Unix timestamp")
    ]);

    private static readonly CatDef CatIncremental = new("增量", "Incremental",
    [
        new("%i",   "%i{4}",   "自动递增数字（使用 {n} 向左填充 0）",               "Auto-increment number (pad 0 with {n})"),
        new("%ia",  "%ia{4}",  "自动递增字母数字不区分大小写（使用 {n} 向左填充 0）", "Auto-increment alphanumeric base-36 (pad {n})"),
        new("%iAa", "%iAa{4}", "自动递增字母数字区分大小写（使用 {n} 向左填充 0）",   "Auto-increment alphanumeric base-62 (pad {n})"),
        new("%ib",  "%ib{16}", "使用字母数字 (1 < n < 63) 按基数 {n} 自动递增",     "Auto-increment in base {n} (2..62)"),
        new("%ix",  "%ix{4}",  "十六进制自动递增（使用 {n} 向左填充 0）",           "Auto-increment hexadecimal (pad 0 with {n})")
    ]);

    private static readonly CatDef CatRandom = new("随机", "Random",
    [
        new("%rn",         "%rn{4}",        "0 至 9 的随机数字（使用 {n} 重复）",                         "Random digit 0-9 (repeat {n})"),
        new("%ra",         "%ra{6}",        "随机字母数字字符（使用 {n} 重复）",                           "Random alphanumeric char (repeat {n})"),
        new("%rna",        "%rna{6}",       "随机的非易混淆字母与数字字符（使用 {n} 表示重复次数）",       "Random unambiguous char (repeat {n})"),
        new("%rx",         "%rx{6}",        "随机的十六进制字符（重复使用 {n}）",                         "Random hex char (repeat {n})"),
        new("%guid",       "%guid",         "随机 GUID",                                                   "Random GUID"),
        new("%radjective", "%radjective",   "随机形容词",                                                  "Random adjective"),
        new("%ranimal",    "%ranimal",      "随机动物",                                                    "Random animal"),
        new("%remoji",     "%remoji{1}",    "随机 emoji 表情（用 {n} 表示重复次数）",                      "Random emoji (repeat {n})"),
        new("%rf",         "%rf{filepath}", "从文件产生随机行，使用 {filepath} 选取文件",                  "Random line from {filepath}")
    ]);

    private static readonly CatDef CatImage = new("图像", "Image",
    [
        new("%width",  "%width",  "图像宽度", "Image width"),
        new("%height", "%height", "图像高度", "Image height")
    ]);

    private static readonly CatDef CatComputer = new("计算机", "Computer",
    [
        new("%un",  "%un",  "用户名",     "User name"),
        new("%uln", "%uln", "用户登录名", "User login / domain"),
        new("%cn",  "%cn",  "计算机名称", "Computer name")
    ]);

    public static readonly CatDef[] SubDirCategories = [CatDateTime, CatIncremental, CatRandom, CatComputer];
    public static readonly CatDef[] FileCategories = [CatWindow, CatDateTime, CatIncremental, CatRandom, CatImage, CatComputer];
    public static readonly CatDef[] Categories = FileCategories;

    public static bool IsKnownToken(string token, CatDef[] cats)
    {
        if (string.IsNullOrEmpty(token)) return false;
        foreach (var c in cats)
            foreach (var tk in c.Tokens)
                if (tk.Token.Equals(token, StringComparison.OrdinalIgnoreCase))
                    return true;
        return false;
    }

    private static readonly char[] BadFileChars = Path.GetInvalidFileNameChars();
    private static readonly object IncLock = new();

    public static string ResolveDirectory(Cfg cfg, DateTime now, bool isPreview, out bool usedIncrement, CaptureMeta? meta = null)
    {
        string fallback = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "ScreenSlop");
        string root = string.IsNullOrWhiteSpace(cfg.SaveDir) ? fallback : cfg.SaveDir.Trim();

        usedIncrement = false;
        if (string.IsNullOrWhiteSpace(cfg.SubDirPattern))
            return root;

        int incVal = cfg.AutoIncrement + 1;
        string rawSub = ExpandPattern(cfg.SubDirPattern.Trim(), now, incVal, isPreview, out bool subUsedInc, meta);
        usedIncrement = subUsedInc;

        string[] parts = rawSub.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        string cur = root;
        foreach (string p in parts)
        {
            string clean = SanitizeSegment(p);
            if (clean.Length == 0 || clean is "." or "..") continue;
            cur = Path.Combine(cur, clean);
        }
        return cur;
    }

    public static string ResolveFileName(Cfg cfg, DateTime now, int incVal, bool isPreview, out bool usedIncrement, CaptureMeta? meta = null)
    {
        string pat = string.IsNullOrWhiteSpace(cfg.FileNamePattern)
            ? "ScreenSlop_%y%mo%d_%h%mi%s_%ms"
            : cfg.FileNamePattern.Trim();

        string expanded = ExpandPattern(pat, now, incVal, isPreview, out usedIncrement, meta);
        string clean = SanitizeSegment(expanded);
        if (string.IsNullOrWhiteSpace(clean))
            clean = $"ScreenSlop_{now:yyyyMMdd_HHmmss_fff}";
        return clean;
    }

    public static string ResolvePreviewFullPath(Cfg cfg, string ext = ".png")
    {
        DateTime now = DateTime.Now;
        int incVal = cfg.AutoIncrement + 1;
        int pw = Math.Max(1, Win32.GetSystemMetrics(Win32.SM_CXSCREEN));
        int ph = Math.Max(1, Win32.GetSystemMetrics(Win32.SM_CYSCREEN));
        var previewMeta = new CaptureMeta(pw, ph, "ScreenSlop", "ScreenSlop");

        string dir = ResolveDirectory(cfg, now, isPreview: true, out _, previewMeta);
        string name = ResolveFileName(cfg, now, incVal, isPreview: true, out _, previewMeta);
        if (name.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
            return Path.Combine(dir, name);
        return Path.Combine(dir, name + ext);
    }

    public static (string Dir, string FullPath) AllocateSavePath(Cfg cfg, string ext = ".png", CaptureMeta? meta = null)
    {
        DateTime now = DateTime.Now;
        int incVal;
        string dir;
        string name;

        lock (IncLock)
        {
            incVal = cfg.AutoIncrement + 1;
            dir = ResolveDirectory(cfg, now, isPreview: false, out bool dirInc, meta);
            name = ResolveFileName(cfg, now, incVal, isPreview: false, out bool fileInc, meta);
            if (dirInc || fileInc)
            {
                cfg.AutoIncrement = incVal;
                cfg.Save();
            }
        }

        if (name.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
            name = name[..^ext.Length];

        string candidate = Path.Combine(dir, name + ext);
        if (!File.Exists(candidate))
            return (dir, candidate);

        for (int dup = 2; dup < 10000; dup++)
        {
            string next = Path.Combine(dir, $"{name}_{dup}{ext}");
            if (!File.Exists(next))
                return (dir, next);
        }
        return (dir, Path.Combine(dir, $"{name}_{Guid.NewGuid():N}{ext}"));
    }

    public static string ExpandPattern(string pattern, DateTime dt, int incVal, bool isPreview, out bool usedIncrement, CaptureMeta? meta = null)
    {
        usedIncrement = false;
        if (string.IsNullOrEmpty(pattern)) return "";

        bool use12Hour = pattern.Contains("%pm", StringComparison.OrdinalIgnoreCase);
        var sb = new StringBuilder(pattern.Length + 32);
        int i = 0;

        while (i < pattern.Length)
        {
            if (pattern[i] != '%')
            {
                sb.Append(pattern[i++]);
                continue;
            }

            string? matched = null;
            int afterKey = i + 1;
            foreach (string k in OrderedKeys)
            {
                if (pattern.Length - afterKey >= k.Length &&
                    string.CompareOrdinal(pattern, afterKey, k, 0, k.Length) == 0)
                {
                    matched = k;
                    break;
                }
            }

            if (matched == null)
            {
                sb.Append(pattern[i++]);
                continue;
            }

            int nextIdx = afterKey + matched.Length;
            string? braceArg = null;
            if (nextIdx < pattern.Length && pattern[nextIdx] == '{')
            {
                int close = pattern.IndexOf('}', nextIdx + 1);
                if (close > nextIdx)
                {
                    braceArg = pattern[(nextIdx + 1)..close];
                    nextIdx = close + 1;
                }
            }

            i = nextIdx;
            sb.Append(EvalToken(matched, braceArg, dt, use12Hour, incVal, isPreview, meta, ref usedIncrement));
        }

        return sb.ToString();
    }

    private static string EvalToken(string key, string? arg, DateTime dt, bool use12Hour, int incVal, bool isPreview, CaptureMeta? meta, ref bool usedInc)
    {
        switch (key)
        {
            case "t":
                if (meta is { WindowTitle.Length: > 0 } mt) return mt.WindowTitle;
                if (isPreview) return "ScreenSlop";
                return Win32.ReadWindowMeta(Win32.GetForegroundWindow()).Title;
            case "pn":
                if (meta is { ProcessName.Length: > 0 } mp) return mp.ProcessName;
                if (isPreview) return "ScreenSlop";
                return Win32.ReadWindowMeta(Win32.GetForegroundWindow()).ProcessName;
            case "width":
                if (meta is { Width: > 0 } mw) return mw.Width.ToString(CultureInfo.InvariantCulture);
                return Math.Max(1, Win32.GetSystemMetrics(Win32.SM_CXSCREEN)).ToString(CultureInfo.InvariantCulture);
            case "height":
                if (meta is { Height: > 0 } mh) return mh.Height.ToString(CultureInfo.InvariantCulture);
                return Math.Max(1, Win32.GetSystemMetrics(Win32.SM_CYSCREEN)).ToString(CultureInfo.InvariantCulture);

            case "y": return dt.Year.ToString("0000", CultureInfo.InvariantCulture);
            case "yy": return (dt.Year % 100).ToString("00", CultureInfo.InvariantCulture);
            case "mo": return dt.Month.ToString("00", CultureInfo.InvariantCulture);
            case "mon": return CultureInfo.CurrentCulture.DateTimeFormat.GetMonthName(dt.Month);
            case "mon2": return CultureInfo.InvariantCulture.DateTimeFormat.GetMonthName(dt.Month);
            case "w": return CultureInfo.CurrentCulture.DateTimeFormat.GetDayName(dt.DayOfWeek);
            case "w2": return CultureInfo.InvariantCulture.DateTimeFormat.GetDayName(dt.DayOfWeek);
            case "wy": return ISOWeek.GetWeekOfYear(dt).ToString(CultureInfo.InvariantCulture);
            case "d": return dt.Day.ToString("00", CultureInfo.InvariantCulture);
            case "h":
                int hr = use12Hour ? (dt.Hour % 12 == 0 ? 12 : dt.Hour % 12) : dt.Hour;
                return hr.ToString("00", CultureInfo.InvariantCulture);
            case "mi": return dt.Minute.ToString("00", CultureInfo.InvariantCulture);
            case "s": return dt.Second.ToString("00", CultureInfo.InvariantCulture);
            case "ms": return dt.Millisecond.ToString("000", CultureInfo.InvariantCulture);
            case "pm": return dt.Hour >= 12 ? "PM" : "AM";
            case "unix": return new DateTimeOffset(dt).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);

            case "i":
                usedInc = true;
                return FormatBase(incVal, CharsDigits, ParsePad(arg));
            case "ia":
                usedInc = true;
                return FormatBase(incVal, CharsBase36, ParsePad(arg));
            case "iAa":
                usedInc = true;
                return FormatBase(incVal, CharsBase62, ParsePad(arg));
            case "ib":
                usedInc = true;
                int radix = Math.Clamp(ParseInt(arg, 36), 2, 62);
                return FormatBase(incVal, CharsBase62.AsSpan(0, radix), 0);
            case "ix":
                usedInc = true;
                return FormatBase(incVal, CharsHex, ParsePad(arg));

            case "rn": return RepeatRandom(CharsDigits, ParseRepeat(arg), isPreview, 0x11);
            case "ra": return RepeatRandom(CharsAlnumRand, ParseRepeat(arg), isPreview, 0x22);
            case "rna": return RepeatRandom(CharsUnambiguous, ParseRepeat(arg), isPreview, 0x33);
            case "rx": return RepeatRandom(CharsHex, ParseRepeat(arg), isPreview, 0x44);
            case "guid": return isPreview ? "a1b2c3d4-e5f6-4789-9abc-def012345678" : Guid.NewGuid().ToString("D").ToLowerInvariant();
            case "radjective": return CapWord(PickWord(Adjectives, isPreview, 7));
            case "ranimal": return CapWord(PickWord(Animals, isPreview, 19));
            case "remoji": return RepeatPool(Emojis, ParseRepeat(arg), isPreview, 5);
            case "rf": return EvalRandomFileLine(arg, isPreview);

            case "un": return Environment.UserName;
            case "uln": return Environment.UserDomainName;
            case "cn": return Environment.MachineName;

            default: return "%" + key;
        }
    }

    private static int ParsePad(string? arg) => Math.Clamp(ParseInt(arg, 0), 0, 32);
    private static int ParseRepeat(string? arg) => Math.Clamp(ParseInt(arg, 1), 1, 64);

    private static int ParseInt(string? s, int def)
        => !string.IsNullOrWhiteSpace(s) && int.TryParse(s.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : def;

    private static string FormatBase(int value, ReadOnlySpan<char> alphabet, int padWidth)
    {
        int radix = alphabet.Length;
        long v = Math.Max(0, value);
        Span<char> buf = stackalloc char[64];
        int pos = buf.Length;

        do
        {
            buf[--pos] = alphabet[(int) (v % radix)];
            v /= radix;
        } while (v > 0);

        while (buf.Length - pos < padWidth && pos > 0)
            buf[--pos] = '0';

        return new string(buf[pos..]);
    }

    private static string RepeatRandom(string alphabet, int count, bool isPreview, int previewSeed)
    {
        Span<char> dst = count <= 64 ? stackalloc char[count] : new char[count];
        if (isPreview)
        {
            uint s = (uint) (2166136261u ^ previewSeed);
            for (int k = 0; k < count; k++)
            {
                s = s * 16777619u + 1013904223u;
                dst[k] = alphabet[(int) (s % (uint) alphabet.Length)];
            }
        }
        else
        {
            for (int k = 0; k < count; k++)
                dst[k] = alphabet[RandomNumberGenerator.GetInt32(alphabet.Length)];
        }
        return new string(dst);
    }

    private static string RepeatPool(string[] pool, int count, bool isPreview, int seed)
    {
        var sb = new StringBuilder(count * 2);
        for (int k = 0; k < count; k++)
        {
            int idx = isPreview ? ((seed + k * 7) % pool.Length) : RandomNumberGenerator.GetInt32(pool.Length);
            sb.Append(pool[idx]);
        }
        return sb.ToString();
    }

    private static string PickWord(string[] pool, bool isPreview, int previewIdx)
        => pool[isPreview ? (previewIdx % pool.Length) : RandomNumberGenerator.GetInt32(pool.Length)];

    private static string CapWord(string w)
        => string.IsNullOrEmpty(w) || char.IsUpper(w[0]) ? w : char.ToUpperInvariant(w[0]) + w[1..];

    private static string EvalRandomFileLine(string? rawPath, bool isPreview)
    {
        if (string.IsNullOrWhiteSpace(rawPath)) return "";
        string p = rawPath.Trim().Trim('"');
        if (p.Equals("filepath", StringComparison.OrdinalIgnoreCase))
            return isPreview ? "line" : "";

        try
        {
            if (!File.Exists(p)) return "";
            var lines = new List<string>();
            foreach (string ln in File.ReadLines(p))
            {
                string t = ln.Trim();
                if (t.Length > 0) lines.Add(t);
                if (lines.Count >= 10000) break;
            }
            if (lines.Count == 0) return "";
            int idx = isPreview ? 0 : RandomNumberGenerator.GetInt32(lines.Count);
            return lines[idx];
        }
        catch
        {
            return "";
        }
    }

    private static string SanitizeSegment(string input)
    {
        if (string.IsNullOrEmpty(input)) return "";
        var sb = new StringBuilder(input.Length);
        foreach (char c in input)
        {
            if (char.IsControl(c) || Array.IndexOf(BadFileChars, c) >= 0)
                sb.Append('_');
            else
                sb.Append(c);
        }
        return sb.ToString().Trim().TrimEnd('.');
    }
}
