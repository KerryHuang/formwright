using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.ModuleService;
using DynamicModules.Application.Dynamic.ModuleService.Commands.PatchModule;
using FluentAssertions;

namespace DynamicModules.ApplicationTests.Dynamic;

public class ModulePatchParserTests
{
    private static (ModuleSettingsChange? Change, Dictionary<string, MessageRef[]> Errors) Parse(string json) =>
        ModulePatchParser.Parse(JsonDocument.Parse(json).RootElement);

    [Fact]
    public void EmptyObject_NothingSent()
    {
        var (change, errors) = Parse("{}");

        errors.Should().BeEmpty();
        change.Should().Be(new ModuleSettingsChange());
        change!.IsEmpty.Should().BeTrue();
    }

    [Fact]
    public void SentKeys_AreMarked_OthersAreNot()
    {
        var (change, errors) = Parse("""
            {"name":{"zh-TW":"設備","en-US":"Equipment"},"icon":"build","titleFieldId":12,"titleTemplate":"{12}","tasksEnabled":false}
            """);

        errors.Should().BeEmpty();
        change!.IsEmpty.Should().BeFalse();
        change.Name.Value.Values.Should().HaveCount(2);
        change.Icon.Should().Be(new Setting<string?>(true, "build"));
        change.TitleFieldId.Should().Be(new Setting<long?>(true, 12));
        change.TitleTemplate.Should().Be(new Setting<string?>(true, "{12}"));
        change.TasksEnabled.Should().Be(new Setting<bool>(true, false));
        change.Section.Sent.Should().BeFalse();
    }

    [Fact]
    public void Null_MeansClear()
    {
        var (change, errors) = Parse("""{"icon":null,"section":null,"titleFieldId":null,"titleTemplate":null}""");

        errors.Should().BeEmpty();
        change!.Icon.Should().Be(new Setting<string?>(true, null));
        change.Section.Sent.Should().BeTrue();
        change.Section.Value.Should().BeNull();
        change.TitleFieldId.Should().Be(new Setting<long?>(true, null));
        change.TitleTemplate.Should().Be(new Setting<string?>(true, null));
        change.Name.Sent.Should().BeFalse();
        change.TasksEnabled.Sent.Should().BeFalse();
    }

    [Theory]
    [InlineData("""{"section":"主檔"}""")]
    [InlineData("""{"section":{"zh-TW":"主檔"}}""")]
    public void Section_AcceptsStringOrObject(string json)
    {
        var (change, errors) = Parse(json);

        errors.Should().BeEmpty();
        change!.Section.Value!.Values.Should().Equal(new Dictionary<string, string> { ["zh-TW"] = "主檔" });
    }

    [Theory]
    [InlineData("name", "null")]
    [InlineData("name", "\"設備\"")]
    [InlineData("name", "{\"zh-TW\":1}")]
    [InlineData("icon", "1")]
    [InlineData("section", "1")]
    [InlineData("section", "[]")]
    [InlineData("section", "{\"zh-TW\":1}")]
    [InlineData("titleFieldId", "\"12\"")]
    [InlineData("titleFieldId", "1.5")]
    [InlineData("titleTemplate", "true")]
    [InlineData("tasksEnabled", "null")]
    [InlineData("tasksEnabled", "\"yes\"")]
    public void WrongType_ErrorUnderThatKey(string key, string value)
    {
        var (change, errors) = Parse($$"""{"{{key}}":{{value}}}""");

        change.Should().BeNull();
        errors.Should().ContainSingle().Which.Key.Should().Be(key);
        errors[key].Single().Key.Should().Be(MessageText.ModulePatchBadType);
    }

    [Fact]
    public void UnknownKey_ErrorUnderThatKey()
    {
        var (change, errors) = Parse("""{"icn":"x","icon":"y"}""");

        change.Should().BeNull();
        errors.Should().ContainSingle().Which.Key.Should().Be("icn");
        errors["icn"].Single().Key.Should().Be(MessageText.ModulePatchUnknownKey);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("\"x\"")]
    public void NotAnObject_BodyError(string json)
    {
        var (change, errors) = Parse(json);

        change.Should().BeNull();
        errors["body"].Single().Key.Should().Be(MessageText.ModulePatchNotObject);
    }
}
