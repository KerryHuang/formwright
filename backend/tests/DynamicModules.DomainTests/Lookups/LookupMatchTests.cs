using System.Text.Json;
using DynamicModules.Domain.Lookups;
using FluentAssertions;

namespace DynamicModules.DomainTests.Lookups;

public class LookupMatchTests
{
    private static LookupRow Row(long id, string? date = null, int modifiedHour = 0) =>
        new(id, date is null ? null : DateOnly.Parse(date), new DateTime(2030, 1, 1, modifiedHour, 0, 0), JsonSerializer.SerializeToElement(id));

    [Fact]
    public void NoDate_SingleRow_Picked()
    {
        var pick = LookupMatch.Pick([Row(7)], null);
        pick.Row!.Id.Should().Be(7);
        pick.Ambiguous.Should().BeFalse();
    }

    [Fact]
    public void NoDate_TwoRows_LowestIdAndAmbiguous()
    {
        var pick = LookupMatch.Pick([Row(9), Row(4)], null);
        pick.Row!.Id.Should().Be(4);
        pick.Ambiguous.Should().BeTrue();
    }

    [Fact]
    public void OnOrBefore_PicksLatestNotAfter() =>
        LookupMatch.Pick([Row(1, "2030-01-01"), Row(2, "2030-03-01"), Row(3, "2030-02-01"), Row(4)], new DateOnly(2030, 2, 15))
            .Row!.Id.Should().Be(3);

    [Fact]
    public void OnOrBefore_SameDay_LastModified() =>
        LookupMatch.Pick([Row(1, "2030-01-01", 5), Row(2, "2030-01-01", 3)], new DateOnly(2030, 1, 1)).Row!.Id.Should().Be(1);

    [Fact]
    public void OnOrBefore_AllLater_Null()
    {
        var pick = LookupMatch.Pick([Row(1, "2030-05-01")], new DateOnly(2030, 1, 1));
        pick.Row.Should().BeNull();
        pick.Ambiguous.Should().BeFalse();
    }
}
