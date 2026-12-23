using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.RecordService.Commands.UpdateRecord;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Application.Dynamic.RuleService.Commands.SaveRules;
using DynamicModules.Application.Dynamic.RuleService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;
using FluentAssertions;

namespace DynamicModules.ApplicationTests.Dynamic;

/// <summary>
/// #537：已記帳（有事件事實）的單據，「這次狀態變更才必填」的豁免不能靠送一個寫不進去的狀態偽造。
/// 狀態欄位對使用者不可寫時，請求帶的取消狀態被丟掉，取消原因就不算隨狀態必填，整筆照事實鎖擋。
/// </summary>
public partial class AnnotationFieldTests
{
    public enum BookedStatusLock { ReadOnly, Hidden, Rule }

    /// <summary>#537 夾具：已過帳 → 作廢（取消類）時必填「取消原因」；狀態欄位以 <paramref name="kind"/> 鎖成 sales01 不可寫（取消原因可寫）。</summary>
    private async Task<(Rig R, DynamicRecordResponse Doc, long Reason)> BookedCancelAsync(string p, BookedStatusLock? kind)
    {
        var r = await BuildAsync(p);
        var reason = await MustAdd(r.Doc, FieldType.Text, label: "取消原因");
        var rules = new List<RuleInput>
        {
            new(RuleKind.Required, J($"{{\"all\":[{{\"field\":{r.Status},\"op\":\"eq\",\"value\":\"{Opt(r.Void)}\"}}]}}"), [$"field:{reason.Id}"], null, null, true),
        };
        if (kind == BookedStatusLock.Rule)
            rules.Add(new(RuleKind.ReadOnly, J($"{{\"all\":[{{\"field\":{r.Status},\"op\":\"eq\",\"value\":\"{Opt(r.Posted)}\"}}]}}"), [$"field:{r.Status}"], null, null, true));
        (await Send(new SaveRulesRequest(r.Doc, rules))).IsSuccess.Should().BeTrue();
        var doc = await PostedAsync(r);
        await GrantFieldsAsync(r, "sales01", Editor, kind switch
        {
            BookedStatusLock.ReadOnly => [(r.Status, FieldAccess.ReadOnly)],
            BookedStatusLock.Hidden => [(r.Status, FieldAccess.Hidden)],
            _ => [],
        });
        return (r, doc, reason.Id);
    }

    /// <summary>
    /// #537：已記帳單據，狀態欄位被欄位權限（唯讀、隱藏）或規則鎖成不可寫，請求同時送取消狀態與取消原因（另一例再加註記）：
    /// 狀態輸入不生效，取消原因不得取得豁免，整筆 409 事實鎖；狀態、取消原因、註記、版本都不變。
    /// </summary>
    [Theory]
    [InlineData(BookedStatusLock.ReadOnly, false)]
    [InlineData(BookedStatusLock.ReadOnly, true)]
    [InlineData(BookedStatusLock.Hidden, false)]
    [InlineData(BookedStatusLock.Hidden, true)]
    [InlineData(BookedStatusLock.Rule, false)]
    [InlineData(BookedStatusLock.Rule, true)]
    public async Task F537_booked_record_dropped_status_gives_no_exemption(BookedStatusLock kind, bool withAnnotation)
    {
        var (r, doc, reason) = await BookedCancelAsync($"f537{(int)kind}{(withAnnotation ? "a" : "n")}", kind);
        var values = withAnnotation
            ? Vals((r.Status, $"\"{Opt(r.Void)}\""), (reason, "\"偷改\""), (r.Filed, "true"))
            : Vals((r.Status, $"\"{Opt(r.Void)}\""), (reason, "\"偷改\""));

        var res = await AsUser("sales01", () => Run(new UpdateRecordRequest(doc.Id, values, doc.RowVersion)));

        res.IsConflict.Should().BeTrue(Errors(res));
        res.MessageKey.Should().Be(MessageText.BookedEditLocked);
        Stored(doc.Id)[K(r.Status)]!.Value.GetString().Should().Be(Opt(r.Posted), "狀態不變");
        Stored(doc.Id).ContainsKey(K(reason)).Should().BeFalse("取消原因不得寫進已記帳單據");
        (Stored(doc.Id).GetValueOrDefault(K(r.Filed)) is { ValueKind: JsonValueKind.True }).Should().BeFalse("整筆不寫");
        RowVersionOf(doc.Id).Should().Be(doc.RowVersion);
    }

    /// <summary>#537 對照：同一張已記帳單據，狀態可寫的人合法取消，取消原因照常存進去。</summary>
    [Fact]
    public async Task F537_booked_record_writable_status_saves_the_cancel_reason()
    {
        var (r, doc, reason) = await BookedCancelAsync("f537ok", null);

        var res = await AsUser("sales01", () => Run(new UpdateRecordRequest(doc.Id,
            Vals((r.Status, $"\"{Opt(r.Void)}\""), (reason, "\"客戶取消\"")), doc.RowVersion)));

        res.IsSuccess.Should().BeTrue(Errors(res));
        Stored(doc.Id)[K(r.Status)]!.Value.GetString().Should().Be(Opt(r.Void));
        Stored(doc.Id)[K(reason)]!.Value.GetString().Should().Be("客戶取消");
    }
}
