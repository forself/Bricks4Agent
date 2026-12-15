using Wasmtime;

namespace Bricks4Agent.Requests;

public sealed record RequestPart(int Depth, string Kind, string Value);

public static class IsolatedRequestParser
{
    private const int MaxLength = 2400;
    private const int OutputOffset = 16384;
    private const int RecordWidth = 6;
    private const ulong Fuel = 10_000_000;
    private static readonly Lazy<(Engine Engine, Module Grammar)> Runtime = new(Compile);

    private enum Token : ushort
    {
        Sequence = 0, Question = 1, Search = 2, Rail = 3, Hsr = 4, Bus = 5, Flight = 6,
        Image = 7, Video = 8, Create = 9,
        // Grammar-only symbols; never returned to the caller.
        Generate = 10, Link = 11
    }

    // Inert UTF-16 vocabularies. Longer prefixes must precede shorter ones.
    private static readonly ushort[] Heads = Words(
        (Token.Search, ["請幫我搜尋", "請幫我查詢", "請幫我查找", "請幫我查",
            "幫我搜尋", "幫我查詢", "幫我查找", "幫我查", "搜尋", "查詢", "查找"]),
        (Token.Question, ["回答"]),
        (Token.Image, ["畫一張"]),
        (Token.Create, ["/建立", "/製作", "/生成"]),
        (Token.Generate, ["建立", "製作", "生成"]));

    private static readonly ushort[] Queries = Words(
        (Token.Search, ["search", "搜尋"]), (Token.Rail, ["rail", "台鐵", "臺鐵"]),
        (Token.Hsr, ["hsr", "高鐵"]), (Token.Bus, ["bus", "公車"]),
        (Token.Flight, ["flight", "航班"]));

    private static readonly ushort[] Links = Words((Token.Link, ["再來", "然後", "最後", "接著", "再"]));
    private static readonly ushort[] Media = Words(
        (Token.Image, ["一張圖片", "圖片", "圖像"]),
        (Token.Video, ["影片", "短片"]));

    public static IReadOnlyList<RequestPart> Parse(string text) => Run(text, slot: false);

    public static string ParseSlot(string text)
    {
        Run(text, slot: true);
        return text;
    }

    private static IReadOnlyList<RequestPart> Run(string text, bool slot)
    {
        if (text is not { Length: > 0 and <= MaxLength })
            throw Invalid();
        try
        {
            var (engine, grammar) = Runtime.Value;
            using var store = new Store(engine) { Fuel = Fuel };
            store.SetLimits(memorySize: 65536, tableElements: 0, instances: 1, tables: 0, memories: 1);
            var instance = new Instance(store, grammar);
            var memory = instance.GetMemory("memory") ?? throw Invalid();
            text.AsSpan().CopyTo(memory.GetSpan<char>(0, text.Length));
            var validate = instance.GetAction<int>("validate") ?? throw Invalid();
            validate(text.Length);
            if (slot)
                return [];

            Heads.CopyTo(memory.GetSpan<ushort>(8192, Heads.Length));
            Queries.CopyTo(memory.GetSpan<ushort>(10240, Queries.Length));
            Links.CopyTo(memory.GetSpan<ushort>(12288, Links.Length));
            Media.CopyTo(memory.GetSpan<ushort>(14336, Media.Length));
            var parse = instance.GetFunction<int>("parse") ?? throw Invalid();
            int count = parse();
            if (count < 1 || count > text.Length)
                throw Invalid();
            return Decode(text, memory.GetSpan<ushort>(OutputOffset, count * RecordWidth));
        }
        catch (WasmtimeException ex)
        {
            throw new FormatException("The request grammar rejected the input.", ex);
        }
    }

    // Each record contains only offsets into the original string, not arbitrary guest text.
    private static IReadOnlyList<RequestPart> Decode(string text, ReadOnlySpan<ushort> rows)
    {
        var result = new List<RequestPart>(rows.Length / RecordWidth);
        int nextDepth = 0;
        bool needsChild = false;
        for (; !rows.IsEmpty; rows = rows[RecordWidth..])
        {
            int depth = rows[0], begin = rows[2], end = rows[3], seconds = rows[4], until = rows[5];
            var kind = (Token)rows[1];
            if (depth > nextDepth || (needsChild && depth != nextDepth) || kind > Token.Create)
                throw Invalid();
            needsChild = kind == Token.Sequence;
            nextDepth = depth + (needsChild ? 1 : 0);
            if (needsChild)
            {
                result.Add(new(depth, "sequence", ""));
                continue;
            }
            if (begin >= end || end > text.Length ||
                ((seconds != 0 || until != 0) && (kind != Token.Video || seconds >= until || until > begin)))
                throw Invalid();
            string value = until == 0 ? text[begin..end] : $"{text[seconds..until]} {text[begin..end]}";
            result.Add(new(depth, kind.ToString().ToLowerInvariant(), value));
        }
        return needsChild ? throw Invalid() : result.AsReadOnly();
    }

    private static (Engine, Module) Compile()
    {
        var engine = new Engine(new Config().WithFuelConsumption(true).WithWasmThreads(false));
        using var source = typeof(IsolatedRequestParser).Assembly
            .GetManifestResourceStream("Bricks4Agent.Requests.Grammar.wat") ?? throw Invalid();
        var grammar = Module.FromTextStream(engine, "request-grammar", source);
        if (grammar.Imports.Count != 0)
            throw Invalid();
        return (engine, grammar);
    }

    private static ushort[] Words(params (Token Token, string[] Words)[] groups)
    {
        var table = new List<ushort>();
        foreach (var (token, words) in groups)
        foreach (var word in words)
        {
            table.Add((ushort)word.Length);
            table.Add((ushort)token);
            foreach (char ch in word)
                table.Add(ch);
        }
        table.Add(0);
        return table.Count <= 1024 ? table.ToArray() : throw Invalid();
    }

    private static FormatException Invalid() => new("Invalid request format.");
}
