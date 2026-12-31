namespace DynamicModules.ApplicationTests.Visibility;

/// <summary>vg1 設計 §6 的資料檔。缺檔、欄數不對、空白欄位都丟例外，不當成空清單放行。</summary>
internal static class VisibilityLists
{
    public static readonly string Backend = Root();

    public sealed record FileRow(string Path, string Kind, string Unit, string Reason);

    public sealed record ReaderRow(string Type, string Unit, string Reason);

    /// <summary>每個直接使用記錄 repository 的檔案。</summary>
    public static List<FileRow> Files() => Rows("record-repository-files.txt", 4).Select(c => new FileRow(c[0], c[1], c[2], c[3])).ToList();

    /// <summary>還走得到記錄 repository 的讀取入口。</summary>
    public static List<ReaderRow> Readers() => Rows("record-readers.txt", 3).Select(c => new ReaderRow(c[0], c[1], c[2])).ToList();

    /// <summary>U0 凍結的待遷移基準（「種類:名稱」），之後只能刪。</summary>
    public static List<string> Baseline() => Rows("pending-baseline.txt", 1).Select(c => c[0]).ToList();

    /// <summary>拿得到原始記錄（<c>SourceRow</c>）的檔案，之後只能刪。</summary>
    public static List<FileRow> SourceRows() => Rows("record-source-rows.txt", 3).Select(c => new FileRow(c[0], "source", c[1], c[2])).ToList();

    private static IEnumerable<string[]> Rows(string file, int columns)
    {
        var rows = File.ReadAllLines(Path.Combine(Backend, "tests", "DynamicModules.ApplicationTests", "Visibility", file))
            .Where(l => l.Length > 0 && !l.StartsWith('#')).Select(l => l.Split('\t')).ToList();
        foreach (var r in rows)
            if (r.Length != columns || r.Any(string.IsNullOrWhiteSpace))
                throw new InvalidDataException($"{file} 這一行要有 {columns} 欄而且都不空白：{string.Join('\t', r)}");
        return rows;
    }

    private static string Root()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "src", "DynamicModules.Application"))) dir = dir.Parent;
        return dir?.FullName ?? throw new DirectoryNotFoundException("找不到 backend");
    }
}
