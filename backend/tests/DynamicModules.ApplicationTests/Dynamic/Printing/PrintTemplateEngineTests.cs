using DynamicModules.Application.Dynamic.PrintService;
using FluentAssertions;

namespace DynamicModules.ApplicationTests.Dynamic.Printing;

public class PrintTemplateEngineTests
{
    private static Func<string, string?> Values(params (string Key, string Value)[] pairs) =>
        key => pairs.Where(p => p.Key == key).Select(p => p.Value).FirstOrDefault();

    [Fact]
    public void ReplacesHeaderPlaceholders() =>
        PrintTemplateEngine.Render("<p>{{f_1}} / {{ f_2 }}</p>", Values(("f_1", "甲"), ("f_2", "乙")), _ => []).Should().Be("<p>甲 / 乙</p>");

    [Fact]
    public void ValuesAreHtmlEscaped()
    {
        var html = PrintTemplateEngine.Render("<td>{{f_1}}</td>", Values(("f_1", "<script>alert(1)</script>\"'&")), _ => []);
        html.Should().Be("<td>&lt;script&gt;alert(1)&lt;/script&gt;&quot;&#39;&amp;</td>");
    }

    [Fact]
    public void ValueInsideAttributeCannotBreakOut()
    {
        var html = PrintTemplateEngine.Render("""<td class="{{f_1}}">x</td>""", Values(("f_1", "\" onclick=\"alert(1)")), _ => []);
        html.Should().Be("""<td class="&quot; onclick=&quot;alert(1)">x</td>""");
    }

    [Fact]
    public void NewlinesInValuesBecomeLineBreaks() =>
        PrintTemplateEngine.Render("{{f_1}}", Values(("f_1", "a\r\nb\nc")), _ => []).Should().Be("a<br>b<br>c");

    [Fact]
    public void UnknownOrMissingPlaceholderIsEmptyNotAnError()
    {
        PrintTemplateEngine.Render("[{{nope}}][{{f_9}}]", Values(), _ => []).Should().Be("[][]");
    }

    [Fact]
    public void LoopRepeatsOncePerRowWithRowValuesAndIndex()
    {
        IReadOnlyList<Func<string, string?>> rows = [Values(("f_5", "A")), Values(("f_5", "B"))];
        var html = PrintTemplateEngine.Render("{{#each m-line}}<tr><td>{{_index}}</td><td>{{f_5}}</td></tr>{{/each}}", Values(), m => m == "m-line" ? rows : []);
        html.Should().Be("<tr><td>1</td><td>A</td></tr><tr><td>2</td><td>B</td></tr>");
    }

    /// <summary>s2g5 C-05：明細迴圈裡的子表迴圈，_index 是所在那一層的列號。</summary>
    [Fact]
    public void NestedLoop_SubRowsUnderEachRow()
    {
        IReadOnlyList<PrintRow> SubRows(params string[] codes) => codes.Select(c => new PrintRow(Values(("f_7", c)), _ => [])).ToList();
        var lines = new List<PrintRow>
        {
            new(Values(("f_5", "甲")), k => k == "m-lot" ? SubRows("A", "B") : []),
            new(Values(("f_5", "乙")), k => k == "m-lot" ? SubRows("C") : [])
        };
        PrintTemplateEngine.RenderRows("{{#each m-line}}[{{_index}}{{f_5}}{{#each m-lot}}({{_index}}{{f_7}}){{/each}}]{{/each}}", Values(), m => m == "m-line" ? lines : [])
            .Should().Be("[1甲(1A)(2B)][2乙(1C)]");
    }

    [Theory]
    [InlineData("{{#each a}}{{#each b}}{{#each c}}x{{/each}}{{/each}}{{/each}}", "迴圈最多兩層")]
    [InlineData("{{#each a}}{{#each a}}x{{/each}}{{/each}}", "不能同時出現在不同層")]
    [InlineData("{{#each a}}{{#each b}}x{{/each}}", "缺少結尾")]
    public void NestedLoop_StructureErrors(string body, string expected) =>
        PrintTemplateEngine.Placeholders(body).Error.Should().Contain(expected);

    [Fact]
    public void NestedLoop_PlaceholdersRecordParent()
    {
        var p = PrintTemplateEngine.Placeholders("{{f_1}}{{#each a}}{{f_2}}{{#each b}}{{f_3}}{{/each}}{{/each}}");
        p.Error.Should().BeNull();
        p.Parents.Should().Equal(new Dictionary<string, string> { ["b"] = "a" });
        p.Loops["b"].Should().BeEquivalentTo(["f_3"]);
        p.Loops["a"].Should().BeEquivalentTo(["f_2"]);
    }

    [Fact]
    public void LoopOverUnknownOrEmptyModuleRendersNothing() =>
        PrintTemplateEngine.Render("a{{#each nope}}X{{/each}}b", Values(), _ => []).Should().Be("ab");

    [Fact]
    public void RowPlaceholderDoesNotFallBackToHeaderValues()
    {
        IReadOnlyList<Func<string, string?>> rows = [Values()];
        PrintTemplateEngine.Render("{{#each m-line}}[{{f_1}}]{{/each}}", Values(("f_1", "header")), _ => rows).Should().Be("[]");
    }

    [Fact]
    public void OutputOfOnePlaceholderIsNeverReinterpretedAsAnother() =>
        PrintTemplateEngine.Render("{{f_1}}|{{f_2}}", Values(("f_1", "{{f_2}}"), ("f_2", "secret")), _ => []).Should().Be("{{f_2}}|secret");

    [Fact]
    public void Placeholders_ListsHeaderKeysAndLoopKeys()
    {
        var p = PrintTemplateEngine.Placeholders("{{f_1}}{{#each m-line}}{{f_5}}{{_index}}{{/each}}{{_title}}");
        p.Header.Should().BeEquivalentTo(["f_1"]);
        p.Loops.Should().ContainKey("m-line").WhoseValue.Should().BeEquivalentTo(["f_5"]);
        p.Error.Should().BeNull();
    }

    [Theory]
    [InlineData("{{#each m-line}}no end")]
    [InlineData("stray {{/each}}")]
    [InlineData("{{#each a}}{{#each b}}{{#each c}}x{{/each}}{{/each}}{{/each}}")]   // s2g5 起可巢狀兩層（明細 → 子表），三層才錯
    public void Placeholders_ReportsBrokenLoops(string body) => PrintTemplateEngine.Placeholders(body).Error.Should().NotBeNull();

    [Theory]
    [InlineData("<a title=\"{{#each d}}\">x</a><p>{{/each}}</p>", true)]
    [InlineData("<p class=\"{{#each d}}\">x</p>", true)]
    [InlineData("<table>{{#each d}}<tr><td>{{f_1}}</td></tr>{{/each}}</table>", false)]
    [InlineData("<p>{{f_1}}</p>", false)]
    public void HasLoopMarkerInsideTag_OnlyForMarkersInsideTags(string body, bool expected) =>
        PrintTemplateEngine.HasLoopMarkerInsideTag(PrintTemplateSanitizer.Sanitize(body)).Should().Be(expected);

    /// <summary>T-V40d：記號只有在標籤外才換成受信任的 HTML；落在屬性裡的拿掉，不會在標籤中間再開一個標籤。</summary>
    [Theory]
    [InlineData("<p>MARK</p>MARK", "<p><img></p><img>")]
    [InlineData("<p title=\"MARK\">x</p>", "<p title=\"\">x</p>")]
    [InlineData("<p>沒有記號</p>", "<p>沒有記號</p>")]
    [InlineData("MARK", "<img>")]
    public void PlaceTrusted_ReplacesOnlyOutsideTags(string html, string expected) =>
        PrintTemplateEngine.PlaceTrusted(html, "MARK", "<img>").Should().Be(expected);
}
