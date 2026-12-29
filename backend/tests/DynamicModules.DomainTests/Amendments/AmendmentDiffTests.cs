using System.Text.Json;
using DynamicModules.Domain.Amendments;
using FluentAssertions;

namespace DynamicModules.DomainTests.Amendments;

/// <summary>變更差異（s2f 設計 §4.6）：表頭欄位、明細新增／刪除／修改列與項次、忽略狀態與彙總、數字比較不看小數位數。</summary>
public class AmendmentDiffTests
{
    private static JsonElement? J(object? v) => v is null ? null : JsonSerializer.SerializeToElement(v);

    private static Dictionary<string, JsonElement?> V(params (string Key, object? Value)[] values) => values.ToDictionary(x => x.Key, x => J(x.Value));

    private static AmendmentSnapshot Snap(Dictionary<string, JsonElement?> header, params AmendmentRow[] lines) =>
        new(header, new() { ["line"] = lines.ToList() });

    private static readonly IReadOnlySet<string> NoIgnore = new HashSet<string>();
    private static readonly IReadOnlyDictionary<string, IReadOnlySet<string>> NoLineIgnore = new Dictionary<string, IReadOnlySet<string>>();

    [Fact]
    public void HeaderFieldChanged_Listed()
    {
        var diff = AmendmentDiff.Compute(Snap(V(("f_1", "SO-1"), ("f_2", "舊"))), Snap(V(("f_1", "SO-1"), ("f_2", "新"))), NoIgnore, NoLineIgnore);
        diff.Header.Should().ContainSingle();
        diff.Header[0].Key.Should().Be("f_2");
        diff.Header[0].Old!.Value.GetString().Should().Be("舊");
        diff.Header[0].New!.Value.GetString().Should().Be("新");
    }

    [Fact]
    public void LineAdded_Removed_Modified_WithSeq()
    {
        var before = Snap(V(), new AmendmentRow(10, V(("q", 1))), new AmendmentRow(11, V(("q", 2))), new AmendmentRow(12, V(("q", 3))));
        var after = Snap(V(), new AmendmentRow(10, V(("q", 1))), new AmendmentRow(12, V(("q", 5))), new AmendmentRow(13, V(("q", 7))));
        var lines = AmendmentDiff.Compute(before, after, NoIgnore, NoLineIgnore).Details["line"];
        lines.Removed.Should().Equal(new AmendmentLineRef(11, 2));
        lines.Added.Should().Equal(new AmendmentLineRef(13, 3));
        var modified = lines.Modified.Should().ContainSingle().Subject;
        (modified.RowId, modified.Seq).Should().Be((12L, 2));
        modified.Fields.Should().ContainSingle().Which.Key.Should().Be("q");
    }

    [Fact]
    public void StatusAndRollupIgnored()
    {
        var ignoredLines = new Dictionary<string, IReadOnlySet<string>> { ["line"] = new HashSet<string> { "shipped" } };
        var diff = AmendmentDiff.Compute(
            Snap(V(("status", "opt_1"), ("total", 100)), new AmendmentRow(1, V(("shipped", 0)))),
            Snap(V(("status", "opt_2"), ("total", 200)), new AmendmentRow(1, V(("shipped", 3)))),
            new HashSet<string> { "status", "total" }, ignoredLines);
        diff.Header.Should().BeEmpty();
        diff.Details["line"].Modified.Should().BeEmpty();
    }

    [Fact]
    public void DecimalScaleDifference_NotAChange()
    {
        var diff = AmendmentDiff.Compute(Snap(V(("a", 1)), new AmendmentRow(1, V(("q", 1.0m)))),
            Snap(V(("a", 1.00m)), new AmendmentRow(1, V(("q", 1)))), NoIgnore, NoLineIgnore);
        diff.Header.Should().BeEmpty();
        diff.Details["line"].Modified.Should().BeEmpty();
    }

    /// <summary>值比內容不比原文（#561）：快照一邊是保存的 JSON（跳脫非 ASCII），陣列不看多選的順序。</summary>
    [Theory]
    [InlineData("\"急件\"", "\"\\u6025\\u4ef6\"", true)]
    [InlineData("\"A&B\"", "\"A\\u0026B\"", true)]
    [InlineData("\"急件\"", "\"緊急\"", false)]
    [InlineData("[\"急件\",\"緊急\"]", "[ \"\\u7dca\\u6025\", \"\\u6025\\u4ef6\" ]", true)]
    [InlineData("[\"急件\"]", "[\"緊急\"]", false)]
    [InlineData("[{\"id\":\"a\",\"name\":\"圖.pdf\"}]", "[{\"name\":\"\\u5716.pdf\",\"id\":\"a\"}]", true)]
    [InlineData("[{\"id\":\"a\"},{\"id\":\"b\"}]", "[{\"id\":\"b\"},{\"id\":\"a\"}]", false)]
    public void ValuesComparedByContent_561(string old, string now, bool same)
    {
        static JsonElement? P(string json) => JsonDocument.Parse(json).RootElement.Clone();
        var diff = AmendmentDiff.Compute(Snap(new() { ["a"] = P(old) }), Snap(new() { ["a"] = P(now) }), NoIgnore, NoLineIgnore);
        diff.Header.Should().HaveCount(same ? 0 : 1);
    }

    [Fact]
    public void MissingKeyEqualsNull()
    {
        var diff = AmendmentDiff.Compute(Snap(V(("a", null))), Snap(V()), NoIgnore, NoLineIgnore);
        diff.Header.Should().BeEmpty();
    }

    [Fact]
    public void NoChanges_EmptyDiff()
    {
        var s = Snap(V(("a", "x")), new AmendmentRow(1, V(("q", 2))));
        var diff = AmendmentDiff.Compute(s, s, NoIgnore, NoLineIgnore);
        diff.IsEmpty.Should().BeTrue();
    }

    [Fact]
    public void SerializeRoundTrip()
    {
        var diff = AmendmentDiff.Compute(Snap(V(("a", "x"))), Snap(V(("a", "y"))), NoIgnore, NoLineIgnore) with { NotifyGroupsEmpty = true };
        var back = AmendmentDiffData.Parse(AmendmentDiffData.Serialize(diff));
        back.NotifyGroupsEmpty.Should().BeTrue();
        back.Header.Single().New!.Value.GetString().Should().Be("y");
    }
}
