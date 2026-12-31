using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DynamicModules.Application.Dynamic.ConversionService;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;
using DynamicModules.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 寫入時重驗轉換數量上限（pb1 設計 D-02、D-06、D-07、D-08、TD-03；驗收 PB1-03～08、28 步驟 3、29）。
/// 自建「採購／進貨」等價的四個模組：來源表頭（標題當單號）、來源明細（數量、項次）、目標表頭（追溯、狀態機有取消類「作廢」）、目標明細（數量、整數追溯）。
/// </summary>
[Trait("Category", "Postgres")]
public class ConversionQuantityStageTests : IClassFixture<ConversionQuantityStageTests.CountingApp>
{
    /// <summary>帳本換成計數版，驗「沒碰到轉換相關模組時不呼叫帳本」。</summary>
    public sealed class CountingApp : TestApp
    {
        public LedgerCalls Calls { get; } = new();

        public CountingApp()
        {
            ExtraServices = s =>
            {
                s.AddSingleton(Calls);
                s.RemoveAll<ConversionLedger>();
                s.AddScoped<ConversionLedger, CountingLedger>();
            };
        }
    }

    public sealed class LedgerCalls
    {
        private int _count;
        public int Count => Volatile.Read(ref _count);
        public void Hit() => Interlocked.Increment(ref _count);
    }

    public sealed class CountingLedger(IRecordRepository records, IModuleRepository modules, LedgerCalls calls) : ConversionLedger(records, modules)
    {
        public override Task<Dictionary<long, decimal>> ConvertedForLinesAsync(
            Conversion conversion, Module targetModule, Module targetLineModule, IReadOnlyCollection<long> sourceLineIds, CancellationToken ct)
        {
            calls.Hit();
            return base.ConvertedForLinesAsync(conversion, targetModule, targetLineModule, sourceLineIds, ct);
        }
    }

    private const string Hidden = "超過來源明細的數量（你無權檢視該單據）";

    private readonly CountingApp _app;
    private readonly ConversionQuantityRig _rig;

    public ConversionQuantityStageTests(CountingApp app)
    {
        _app = app;
        _rig = new ConversionQuantityRig(app);
    }

    [Fact]
    public async Task QuantityStage_TargetIncreaseOverSource_409WithSourceDetail()
    {
        var c = await _rig.SetupAsync();
        var key = await _rig.DefineAsync(c);
        var s = await _rig.NewSourceAsync(c, "PO-0103", 10);
        var rc = await _rig.ConvertAsync(s, key, (s.LineId, 8));

        // PB1-03
        var res = await _rig.SetTargetQtyAsync(_rig.Sales, c, rc, 0, 11);
        await ConversionQuantityRig.ConflictAsync(res, "超過來源明細的數量：PO-0103 第 1 列共 10，轉出合計會是 11");
        (await _rig.TargetQtysAsync(c, rc)).Should().Equal(8m);
    }

    [Fact]
    public async Task QuantityStage_TargetIncreaseWithinSource_Passes()
    {
        var c = await _rig.SetupAsync();
        var key = await _rig.DefineAsync(c);
        var s = await _rig.NewSourceAsync(c, "PO-0104", 10);
        var rc = await _rig.ConvertAsync(s, key, (s.LineId, 8));

        // PB1-04
        await ConversionQuantityRig.OkAsync(await _rig.SetTargetQtyAsync(_rig.Sales, c, rc, 0, 10));
        (await _rig.TargetQtysAsync(c, rc)).Should().Equal(10m);
        (await _rig.RemainingAsync(s)).Should().Be(0m);
    }

    [Fact]
    public async Task QuantityStage_InactiveConversion_StillChecked()
    {
        var c = await _rig.SetupAsync();
        var key = await _rig.DefineAsync(c);
        var s = await _rig.NewSourceAsync(c, "PO-0119", 10);
        var rc = await _rig.ConvertAsync(s, key, (s.LineId, 8));
        await _rig.DeactivateAsync(c, key);

        // D-06 事實優先：轉換停用（或整合暫停）後，已轉出的目標照樣受來源數量約束
        await ConversionQuantityRig.ConflictAsync(await _rig.SetTargetQtyAsync(_rig.Sales, c, rc, 0, 11),
            "超過來源明細的數量：PO-0119 第 1 列共 10，轉出合計會是 11");
        await ConversionQuantityRig.ConflictAsync(await _rig.SetSourceQtyAsync(c, s, 5), "數量不能小於已轉出的 8");
    }

    [Fact]
    public async Task QuantityStage_ReaderCannotSeeSource_409WithoutDetail()
    {
        var c = await _rig.SetupAsync(sourceDeniedGroup: ConversionQuantityRig.WarehouseGroup);
        var key = await _rig.DefineAsync(c);
        var s = await _rig.NewSourceAsync(c, "PO-0105", 10);
        var rc = await _rig.ConvertAsync(s, key, (s.LineId, 8));

        // PB1-05：倉管對來源沒有 Read
        var res = await _rig.SetTargetQtyAsync(_rig.Keeper, c, rc, 0, 11);
        var message = await ConversionQuantityRig.ConflictAsync(res, Hidden);
        message.Should().NotContain("PO-0105").And.NotContain("10");
        (await _rig.TargetQtysAsync(c, rc)).Should().Equal(8m);
    }

    [Fact]
    public async Task QuantityStage_ReaderCannotSeeSourceQty_409WithoutDetail()
    {
        var c = await _rig.SetupAsync(sourceQtyHiddenGroup: ConversionQuantityRig.WarehouseGroup);
        var key = await _rig.DefineAsync(c);
        var s = await _rig.NewSourceAsync(c, "PO-0106", 10);
        var rc = await _rig.ConvertAsync(s, key, (s.LineId, 8));

        // 能讀來源表頭與明細，但來源數量欄位被欄位權限隱藏：不能從訊息洩漏數量（D-08 主控裁決 fail closed）
        (await _app.AsUser(ConversionQuantityRig.KeeperUser).GetAsync($"{Base}/records/{s.Id}")).StatusCode.Should().Be(HttpStatusCode.OK);
        var res = await _rig.SetTargetQtyAsync(_rig.Keeper, c, rc, 0, 11);
        await ConversionQuantityRig.ConflictAsync(res, Hidden);
    }

    [Fact]
    public async Task QuantityStage_SourceTitleHidden_409WithoutDetail()
    {
        var c = await _rig.SetupAsync(sourceTitleHiddenGroup: ConversionQuantityRig.WarehouseGroup);
        var key = await _rig.DefineAsync(c);
        var s = await _rig.NewSourceAsync(c, "PO-0120", 10);
        var rc = await _rig.ConvertAsync(s, key, (s.LineId, 8));

        // 讀得到來源、數量欄位也看得到，但來源表頭的標題欄位被隱藏：標題（單號）不能從訊息外露（TitleVisibleTo）
        (await _app.AsUser(ConversionQuantityRig.KeeperUser).GetAsync($"{Base}/records/{s.Id}")).StatusCode.Should().Be(HttpStatusCode.OK);
        var message = await ConversionQuantityRig.ConflictAsync(await _rig.SetTargetQtyAsync(_rig.Keeper, c, rc, 0, 11), Hidden);
        message.Should().NotContain("PO-0120");
    }

    [Fact]
    public async Task QuantityStage_DeleteOneTargetRowMoveQtyToAnother_Passes()
    {
        var c = await _rig.SetupAsync();
        var key = await _rig.DefineAsync(c);
        var s = await _rig.NewSourceAsync(c, "PO-0121", 10);
        var rc = await _rig.ConvertAsync(s, key, (s.LineId, 5), (s.LineId, 5));

        // 同一請求刪掉一列、另一列補上同量（追溯欄位唯讀，使用者無法新增帶追溯的列，所以用「刪一列＋另一列加量」表達同量替換）
        await ConversionQuantityRig.ConflictAsync(await _rig.DeleteTargetRowAndSetQtyAsync(c, rc, 0, 1, 11),
            "超過來源明細的數量：PO-0121 第 1 列共 10，轉出合計會是 11");
        (await _rig.TargetQtysAsync(c, rc)).Should().Equal(5m, 5m);
        await ConversionQuantityRig.OkAsync(await _rig.DeleteTargetRowAndSetQtyAsync(c, rc, 0, 1, 10));
        (await _rig.TargetQtysAsync(c, rc)).Should().Equal(10m);
        (await _rig.RemainingAsync(s)).Should().Be(0m);
    }

    [Fact]
    public async Task QuantityStage_TargetHeaderRestoredOverSource_409()
    {
        var c = await _rig.SetupAsync();
        var key = await _rig.DefineAsync(c);
        var s = await _rig.NewSourceAsync(c, "PO-0122", 10);
        var a = await _rig.ConvertAsync(s, key, (s.LineId, 10));
        var aLines = await _rig.TargetLineIdsAsync(c, a);
        await _rig.DeleteRecordAsync(a);
        await _rig.ConvertAsync(s, key, (s.LineId, 10));

        // 平台目前沒有還原刪除的入口：直接把 A（含明細）改回未刪除、經 UnitOfWork 進日誌，再跑數量階段（防禦分支）
        var result = await _rig.RestoreThroughStageAsync([a, .. aLines]);
        result.Should().NotBeNull();
        result!.IsConflict.Should().BeTrue();
        result.Message.Should().StartWith("超過來源明細的數量");
    }

    [Fact]
    public async Task HeaderConversion_RestoreWhenAnotherActive_409()
    {
        var c = await _rig.SetupAsync();
        var key = await _rig.DefineAsync(c, headerOnly: true);
        var s = await _rig.NewSourceAsync(c, "H-003", 1);
        var t1 = await _rig.ConvertAsync(s, key);
        await _rig.DeleteRecordAsync(t1);
        await _rig.ConvertAsync(s, key);

        // PB1-28 的還原分支：同一來源已有另一張佔量的目標，還原 t1 → 「這張單據已經轉換過了」
        var result = await _rig.RestoreThroughStageAsync([t1]);
        result.Should().NotBeNull();
        result!.IsConflict.Should().BeTrue();
        result.Message.Should().Be("這張單據已經轉換過了");
    }

    [Fact]
    public async Task QuantityStage_SourceQtyCleared_409()
    {
        var c = await _rig.SetupAsync();
        var key = await _rig.DefineAsync(c);
        var s = await _rig.NewSourceAsync(c, "PO-0107", 10);
        await _rig.ConvertAsync(s, key, (s.LineId, 8));

        var res = await _rig.SetSourceQtyAsync(c, s, null);
        await ConversionQuantityRig.ConflictAsync(res, "數量不能小於已轉出的 8");
        (await _rig.SourceQtyAsync(c, s)).Should().Be(10m);
    }

    [Fact]
    public async Task QuantityStage_DecimalQty_MessageTrimsZeros()
    {
        var c = await _rig.SetupAsync();
        var key = await _rig.DefineAsync(c);
        var s = await _rig.NewSourceAsync(c, "PO-0108", 2.5m);
        var rc = await _rig.ConvertAsync(s, key, (s.LineId, 2));

        var res = await _rig.SetTargetQtyAsync(_rig.Sales, c, rc, 0, 3);
        await ConversionQuantityRig.ConflictAsync(res, "超過來源明細的數量：PO-0108 第 1 列共 2.5，轉出合計會是 3");
    }

    [Fact]
    public async Task QuantityStage_SourceDecreaseBelowConverted_409()
    {
        var c = await _rig.SetupAsync();
        var key = await _rig.DefineAsync(c);
        var s = await _rig.NewSourceAsync(c, "PO-0109", 10);
        await _rig.ConvertAsync(s, key, (s.LineId, 8));

        // PB1-06
        var res = await _rig.SetSourceQtyAsync(c, s, 5);
        await ConversionQuantityRig.ConflictAsync(res, "數量不能小於已轉出的 8");
        (await _rig.SourceQtyAsync(c, s)).Should().Be(10m);
    }

    [Fact]
    public async Task QuantityStage_SourceDecreaseToConverted_Passes()
    {
        var c = await _rig.SetupAsync();
        var key = await _rig.DefineAsync(c);
        var s = await _rig.NewSourceAsync(c, "PO-0110", 10);
        await _rig.ConvertAsync(s, key, (s.LineId, 8));

        // PB1-07
        await ConversionQuantityRig.OkAsync(await _rig.SetSourceQtyAsync(c, s, 8));
        (await _rig.SourceQtyAsync(c, s)).Should().Be(8m);
        (await _rig.RemainingAsync(s)).Should().Be(0m);
    }

    [Fact]
    public async Task QuantityStage_SourceDecreaseWithCancelledTarget_Passes()
    {
        var c = await _rig.SetupAsync();
        var key = await _rig.DefineAsync(c);
        var s = await _rig.NewSourceAsync(c, "PO-0111", 10);
        var rc = await _rig.ConvertAsync(s, key, (s.LineId, 8));
        await ConversionQuantityRig.OkAsync(await _rig.SetStatusAsync(c, rc, c.Void));

        // PB1-08
        await ConversionQuantityRig.OkAsync(await _rig.SetSourceQtyAsync(c, s, 5));
        (await _rig.SourceQtyAsync(c, s)).Should().Be(5m);
    }

    [Fact]
    public async Task QuantityStage_TargetLeavesCancelled_409()
    {
        var c = await _rig.SetupAsync();
        var key = await _rig.DefineAsync(c);
        var s = await _rig.NewSourceAsync(c, "PO-0112", 10);
        var a = await _rig.ConvertAsync(s, key, (s.LineId, 10));
        await ConversionQuantityRig.OkAsync(await _rig.SetStatusAsync(c, a, c.Void));
        await _rig.ConvertAsync(s, key, (s.LineId, 10));

        // PB1-29：A 轉回草稿 → 寫入前貢獻 0（取消類）、寫入後 10；已轉量 10 → 20 > 10，擋
        var res = await _rig.SetStatusAsync(c, a, c.Draft);
        var message = await ConversionQuantityRig.ConflictAsync(res, null);
        message.Should().StartWith("超過來源明細的數量");
        (await _rig.StatusAsync(c, a)).Should().Be($"opt_{c.Void}");
    }

    [Fact]
    public async Task HeaderConversion_RevertCancelledWhenAnotherActive_409()
    {
        var c = await _rig.SetupAsync();
        var key = await _rig.DefineAsync(c, headerOnly: true);
        var s = await _rig.NewSourceAsync(c, "H-001", 1);
        var t1 = await _rig.ConvertAsync(s, key);
        await ConversionQuantityRig.OkAsync(await _rig.SetStatusAsync(c, t1, c.Void));
        await _rig.ConvertAsync(s, key);

        // PB1-28 步驟 3
        var res = await _rig.SetStatusAsync(c, t1, c.Draft);
        await ConversionQuantityRig.ConflictAsync(res, "這張單據已經轉換過了");
        (await _rig.StatusAsync(c, t1)).Should().Be($"opt_{c.Void}");
    }

    [Fact]
    public async Task HeaderConversion_RevertCancelledWhenNoOtherActive_Passes()
    {
        var c = await _rig.SetupAsync();
        var key = await _rig.DefineAsync(c, headerOnly: true);
        var s = await _rig.NewSourceAsync(c, "H-002", 1);
        var t1 = await _rig.ConvertAsync(s, key);
        await ConversionQuantityRig.OkAsync(await _rig.SetStatusAsync(c, t1, c.Void));

        await ConversionQuantityRig.OkAsync(await _rig.SetStatusAsync(c, t1, c.Draft));
    }

    [Fact]
    public async Task QuantityStage_PreExistingOverage_UntouchedNotBlocked()
    {
        var c = await _rig.SetupAsync();
        var key = await _rig.DefineAsync(c);
        var s = await _rig.NewSourceAsync(c, "PO-0113", 10);
        var rc = await _rig.ConvertAsync(s, key, (s.LineId, 8));
        // 已知限制 6：pb1 之前就超轉的資料（直接改庫，來源數量 5、已轉 8）
        _rig.ForceSourceQty(c, s, 5);

        // 改目標表頭別的欄位、改同一列的別的欄位：沒有讓情況變糟，照存
        await ConversionQuantityRig.OkAsync(await _rig.SetTargetTitleAsync(c, rc, "改標題"));
        await ConversionQuantityRig.OkAsync(await _rig.SetTargetLineTitleAsync(c, rc, 0, "改列標題"));
        // 再加量就擋
        await ConversionQuantityRig.ConflictAsync(await _rig.SetTargetQtyAsync(_rig.Sales, c, rc, 0, 9), null);
    }

    [Fact]
    public async Task QuantityStage_SameSourceTwoRowsInOneRequest_SumsBeforeChecking()
    {
        var c = await _rig.SetupAsync();
        var key = await _rig.DefineAsync(c);
        var s = await _rig.NewSourceAsync(c, "PO-0114", 10);

        // 轉換一次帶兩列都指到第 1 列，合計剛好 10：放行
        var rc = await _rig.ConvertAsync(s, key, (s.LineId, 5), (s.LineId, 5));
        (await _rig.RemainingAsync(s)).Should().Be(0m);

        // 同一請求改兩列：4＋6＝10 放行；5＋6＝11 擋，訊息的合計是兩列加總
        await ConversionQuantityRig.OkAsync(await _rig.SetTargetQtysAsync(c, rc, (0, 4), (1, 6)));
        var res = await _rig.SetTargetQtysAsync(c, rc, (0, 5), (1, 6));
        await ConversionQuantityRig.ConflictAsync(res, "超過來源明細的數量：PO-0114 第 1 列共 10，轉出合計會是 11");
        (await _rig.TargetQtysAsync(c, rc)).Order().Should().Equal(4m, 6m);
    }

    [Fact]
    public async Task QuantityStage_ConvertExactlyRemaining_Passes()
    {
        var c = await _rig.SetupAsync();
        var key = await _rig.DefineAsync(c);
        var s = await _rig.NewSourceAsync(c, "PO-0115", 10);
        await _rig.ConvertAsync(s, key, (s.LineId, 4));

        // 轉換本身轉到剩餘 0：handler 已算過剩餘量，新階段不能雙重扣量再擋一次
        await _rig.ConvertAsync(s, key, (s.LineId, 6));
        (await _rig.RemainingAsync(s)).Should().Be(0m);
    }

    [Fact]
    public async Task QuantityStage_TargetQtyCleared_Passes()
    {
        var c = await _rig.SetupAsync();
        var key = await _rig.DefineAsync(c);
        var s = await _rig.NewSourceAsync(c, "PO-0116", 10);
        var rc = await _rig.ConvertAsync(s, key, (s.LineId, 8));
        _rig.ForceSourceQty(c, s, 5);

        // 清空數量當 0：已轉量變少，即使仍是舊的超量資料也不擋
        await ConversionQuantityRig.OkAsync(await _rig.SetTargetQtyAsync(_rig.Sales, c, rc, 0, null));
        (await _rig.RemainingAsync(s)).Should().Be(5m);
    }

    [Fact]
    public async Task QuantityStage_SourceLineDeleted_NotChecked()
    {
        var c = await _rig.SetupAsync();
        var key = await _rig.DefineAsync(c);
        var s = await _rig.NewSourceAsync(c, "PO-0117", 10);
        await _rig.ConvertAsync(s, key, (s.LineId, 8));

        // 來源整列刪除不在 D-06 範圍（數量變 0 也不報超量）；有下游時改由追溯守衛擋（s2e §4.7，訊息不是超量）
        (await ConversionQuantityRig.ConflictAsync(await _rig.DeleteSourceLineAsync(c, s), null)).Should().StartWith("還有下游單據（含已取消的），不能刪除：");
    }

    [Fact]
    public async Task Designer_FulfillsNewOrAdded_Rejected()   // 審查 M3：設計器新建帶 fulfills、或從沒有改成有值都擋（§4.5 D-F3）
    {
        var c = await _rig.SetupAsync();
        _rig.MarkTraceTotal(c);
        var created = await _rig.SaveWithFulfillsAsync(c, "cv-" + Guid.NewGuid().ToString("N")[..8], create: true);
        created.StatusCode.Should().Be(HttpStatusCode.BadRequest, await created.Content.ReadAsStringAsync());
        (await created.Content.ReadAsStringAsync()).Should().Contain("fulfillsFieldId");

        var key = await _rig.DefineAsync(c);
        var updated = await _rig.SaveWithFulfillsAsync(c, key, create: false);
        updated.StatusCode.Should().Be(HttpStatusCode.BadRequest, await updated.Content.ReadAsStringAsync());
        (await updated.Content.ReadAsStringAsync()).Should().Contain("fulfillsFieldId");
    }

    [Fact]
    public async Task Designer_LinesClearedWhileFulfillsKept_Rejected()   // #205：原本有 fulfills 的明細轉換，設計器改成只轉表頭等於清掉 fulfills，照 D-F3 擋
    {
        var c = await _rig.SetupAsync();
        _rig.MarkTraceTotal(c);
        var key = await _rig.DefineAsync(c);
        _rig.MarkFulfills(c, key);

        var res = await _rig.SaveHeaderOnlyAsync(c, key);
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, await res.Content.ReadAsStringAsync());
        (await res.Content.ReadAsStringAsync()).Should().Contain("fulfillsFieldId");
        _rig.FulfillsOf(key).Should().Be(c.LineQtyId);
    }

    [Fact]
    public async Task Designer_DeleteWithFulfills_TargetAppOpen_Rejected_ClosedAllowed()   // #240：不屬於整合的 fulfills 轉換，看目標模組所屬積木包開著與否
    {
        var c = await _rig.SetupAsync();
        _rig.MarkTraceTotal(c);
        var key = await _rig.DefineAsync(c);
        _rig.MarkFulfills(c, key);
        var app = _rig.AttachTargetToApp(c, AppStatus.Open);   // 等同積木包自己的（非整合）轉換：目標模組是它的成員

        var res = await _rig.Admin.DeleteAsync($"{Base}/conversions/{key}");
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, await res.Content.ReadAsStringAsync());
        (await res.Content.ReadAsStringAsync()).Should().Contain("fulfillsFieldId");
        _rig.FulfillsOf(key).Should().Be(c.LineQtyId);

        _rig.SetAppStatus(app, AppStatus.Closed);
        (await _rig.Admin.DeleteAsync($"{Base}/conversions/{key}")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Designer_DeleteWithFulfills_NoOwner_Allowed()   // #240：不屬於任何積木包或整合（直接改庫造出的）照舊可刪；沒有 fulfills 的也照舊可刪
    {
        var c = await _rig.SetupAsync();
        _rig.MarkTraceTotal(c);
        var key = await _rig.DefineAsync(c);
        _rig.MarkFulfills(c, key);

        var res = await _rig.Admin.DeleteAsync($"{Base}/conversions/{key}");
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());

        var plain = await _rig.DefineAsync(c);
        (await _rig.Admin.DeleteAsync($"{Base}/conversions/{plain}")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Designer_LinesClearedWithoutFulfills_Allowed()   // #205 對照：原本沒有 fulfills 的明細轉換照舊可改成只轉表頭
    {
        var c = await _rig.SetupAsync();
        var key = await _rig.DefineAsync(c);

        var res = await _rig.SaveHeaderOnlyAsync(c, key);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task QuantityStage_NoConversionModulesTouched_SingleQuery()
    {
        var c = await _rig.SetupAsync();
        var key = await _rig.DefineAsync(c);
        var s = await _rig.NewSourceAsync(c, "PO-0118", 10);
        var rc = await _rig.ConvertAsync(s, key, (s.LineId, 8));

        // 無關模組的寫入：結果正確、不呼叫帳本
        var other = await CreateModule(_rig.Admin);
        await Activate(_rig.Admin, other);
        var title = await TitleKey(_rig.Admin, other);
        var before = _app.Calls.Count;
        (await _rig.Admin.PostAsJsonAsync($"{Base}/modules/{other}/records",
            new { values = new Dictionary<string, object> { [title] = "無關" } })).StatusCode.Should().Be(HttpStatusCode.Created);
        // 只改來源表頭（不是任何轉換的目標表頭、目標明細、來源明細）也一樣
        await ConversionQuantityRig.OkAsync(await _rig.SetSourceTitleAsync(c, s, "PO-0118A"));
        _app.Calls.Count.Should().Be(before);

        // 對照：碰到目標明細就會走帳本
        await ConversionQuantityRig.OkAsync(await _rig.SetTargetQtyAsync(_rig.Sales, c, rc, 0, 9));
        _app.Calls.Count.Should().BeGreaterThan(before);
    }
}

/// <summary>轉換數量階段測試共用的四模組夾具（併發測試也用）。</summary>
internal sealed class ConversionQuantityRig(TestApp app)
{
    public const string WarehouseGroup = "warehouse";
    public const string KeeperUser = "keeper01";

    public HttpClient Admin { get; } = app.AsUser("admin");
    public HttpClient Sales { get; } = app.AsUser("sales01");
    public HttpClient Keeper { get; } = app.AsUser(KeeperUser);

    public sealed record Chain(
        string Src, string SrcLine, string Dst, string DstLine,
        string SrcTitle, string LineTitle, string LineQty, string DstTitle, string DstQty, string DstLineTitle, string DstStatus,
        long SrcTitleId, long LineTitleId, long LineQtyId, long DstTitleId, long DstQtyId, long DstFromId, long DstLineFromId, long DstLineTitleId,
        long Draft, long Void);

    public sealed record Source(long Id, long LineId);

    private static long Id(string key) => long.Parse(key[2..]);
    private static Dictionary<string, string> Zh(string s) => new() { ["zh-TW"] = s };

    private async Task<long> OptionAsync(long fieldId, string label) =>
        (await JsonOf(await Admin.PostAsJsonAsync($"{Base}/fields/{fieldId}/options", new { label = Zh(label), color = (string?)null })))
        .GetProperty("id").GetInt64();

    /// <param name="sourceDeniedGroup">這個群組對來源表頭與明細沒有任何權限。</param>
    /// <param name="sourceQtyHiddenGroup">這個群組看不到來源明細的數量欄位（欄位權限 Hidden）。</param>
    /// <param name="lineTrace">目標明細的追溯欄位用明細追溯參照（指向來源明細，pb1 D-17），否則是唯讀整數。設計器不能建明細追溯，
    /// 所以先建唯讀一般參照、再直接改庫成明細追溯（等同套件宣告的結果）。</param>
    /// <param name="sourceTitleHiddenGroup">這個群組看不到來源表頭的標題欄位（欄位權限 Hidden）。</param>
    /// <param name="lineSeqHiddenGroup">這個群組看不到來源明細的列次（自動編號）欄位（欄位權限 Hidden）。</param>
    public async Task<Chain> SetupAsync(string? sourceDeniedGroup = null, string? sourceQtyHiddenGroup = null, bool lineTrace = false,
        string? sourceTitleHiddenGroup = null, string? lineSeqHiddenGroup = null)
    {
        var src = await CreateModule(Admin);
        var srcLine = await CreateModule(Admin);
        var dst = await CreateModule(Admin);
        var dstLine = await CreateModule(Admin);
        await AddField(Admin, srcLine, "reference", new { refTarget = new { kind = "module", key = src }, relation = "detail" });
        var seq = await AddField(Admin, srcLine, "autonumber", new { format = "{0}", scope = "parent" });
        var qty = await AddField(Admin, srcLine, "decimal", new { scale = 2 });
        var dstFrom = await AddField(Admin, dst, "reference", new { refTarget = new { kind = "module", key = src }, readOnly = true });
        var status = await AddField(Admin, dst, "enum");
        var draft = await OptionAsync(status.Id, "草稿");
        var @void = await OptionAsync(status.Id, "作廢");
        await AddField(Admin, dstLine, "reference", new { refTarget = new { kind = "module", key = dst }, relation = "detail" });
        var dstQty = await AddField(Admin, dstLine, "decimal", new { scale = 2 });
        var dstLineFrom = lineTrace
            ? await AddField(Admin, dstLine, "reference", new { refTarget = new { kind = "module", key = src }, readOnly = true })
            : await AddField(Admin, dstLine, "integer", new { readOnly = true });
        if (lineTrace) MakeLineTrace(dstLineFrom.Id, srcLine);
        foreach (var m in new[] { src, srcLine, dst, dstLine }) await Activate(Admin, m);
        foreach (var m in new[] { dst, dstLine }) app.GrantBusinessGroups(m);
        foreach (var m in new[] { src, srcLine }) Grant(m, sourceDeniedGroup);
        if (sourceQtyHiddenGroup is not null) HideField(qty.Id, sourceQtyHiddenGroup);
        if (lineSeqHiddenGroup is not null) HideField(seq.Id, lineSeqHiddenGroup);

        var wf = await Admin.PutAsJsonAsync($"{Base}/modules/{dst}/workflow", new
        {
            statusFieldId = status.Id, initialOptionId = draft,
            states = new object[] { new { optionId = draft }, new { optionId = @void, readOnly = true, cancelled = true } },
            transitions = new[]
            {
                new { from = draft, to = @void, groupIds = Array.Empty<long>() },
                new { from = @void, to = draft, groupIds = Array.Empty<long>() }
            }
        });
        wf.StatusCode.Should().Be(HttpStatusCode.OK, await wf.Content.ReadAsStringAsync());

        var srcTitle = await TitleKey(Admin, src);
        if (sourceTitleHiddenGroup is not null) HideField(Id(srcTitle), sourceTitleHiddenGroup);
        var lineTitle = await TitleKey(Admin, srcLine);
        var dstTitle = await TitleKey(Admin, dst);
        var dstLineTitle = await TitleKey(Admin, dstLine);
        return new Chain(src, srcLine, dst, dstLine, srcTitle, lineTitle, qty.Key, dstTitle, dstQty.Key, dstLineTitle, status.Key,
            Id(srcTitle), Id(lineTitle), qty.Id, Id(dstTitle), dstQty.Id, dstFrom.Id, dstLineFrom.Id, Id(dstLineTitle), draft, @void);
    }

    /// <summary>同一個來源再建一組目標表頭與明細（s4p3 T-P48 (a)：同一來源列的兩條轉換到不同目標），回傳換成新目標的 Chain。</summary>
    public async Task<Chain> SecondTargetAsync(Chain c)
    {
        var dst = await CreateModule(Admin);
        var dstLine = await CreateModule(Admin);
        var dstFrom = await AddField(Admin, dst, "reference", new { refTarget = new { kind = "module", key = c.Src }, readOnly = true });
        var status = await AddField(Admin, dst, "enum");
        var draft = await OptionAsync(status.Id, "草稿");
        var @void = await OptionAsync(status.Id, "作廢");
        await AddField(Admin, dstLine, "reference", new { refTarget = new { kind = "module", key = dst }, relation = "detail" });
        var dstQty = await AddField(Admin, dstLine, "decimal", new { scale = 2 });
        var dstLineFrom = await AddField(Admin, dstLine, "integer", new { readOnly = true });
        foreach (var m in new[] { dst, dstLine }) await Activate(Admin, m);
        foreach (var m in new[] { dst, dstLine }) app.GrantBusinessGroups(m);
        var wf = await Admin.PutAsJsonAsync($"{Base}/modules/{dst}/workflow", new
        {
            statusFieldId = status.Id, initialOptionId = draft,
            states = new object[] { new { optionId = draft }, new { optionId = @void, readOnly = true, cancelled = true } },
            transitions = new[] { new { from = draft, to = @void, groupIds = Array.Empty<long>() } }
        });
        wf.StatusCode.Should().Be(HttpStatusCode.OK, await wf.Content.ReadAsStringAsync());
        var dstTitle = await TitleKey(Admin, dst);
        var dstLineTitle = await TitleKey(Admin, dstLine);
        return c with
        {
            Dst = dst, DstLine = dstLine, DstTitle = dstTitle, DstQty = dstQty.Key, DstLineTitle = dstLineTitle, DstStatus = status.Key,
            DstTitleId = Id(dstTitle), DstQtyId = dstQty.Id, DstFromId = dstFrom.Id, DstLineFromId = dstLineFrom.Id, DstLineTitleId = Id(dstLineTitle),
            Draft = draft, Void = @void
        };
    }

    /// <summary>同一個目標再接第二種來源（表頭與明細）：目標表頭多一個追溯欄位，明細共用同一個整數追溯欄位。回傳換成新來源的 Chain。</summary>
    public async Task<Chain> SecondSourceAsync(Chain c)
    {
        var src = await CreateModule(Admin);
        await Activate(Admin, src);
        Grant(src, null);
        var from = await AddField(Admin, c.Dst, "reference", new { refTarget = new { kind = "module", key = src }, readOnly = true });
        var title = await TitleKey(Admin, src);
        return await SecondLineAsync(c with { Src = src, SrcTitle = title, SrcTitleId = Id(title), DstFromId = from.Id });
    }

    /// <summary>來源表頭再加一種明細，共用同一個目標與追溯欄位。回傳換成新明細的 Chain。</summary>
    public async Task<Chain> SecondLineAsync(Chain c)
    {
        var line = await CreateModule(Admin);
        await AddField(Admin, line, "reference", new { refTarget = new { kind = "module", key = c.Src }, relation = "detail" });
        var qty = await AddField(Admin, line, "decimal", new { scale = 2 });
        await Activate(Admin, line);
        Grant(line, null);
        var title = await TitleKey(Admin, line);
        return c with { SrcLine = line, LineTitle = title, LineTitleId = Id(title), LineQty = qty.Key, LineQtyId = qty.Id };
    }

    /// <summary>除了 mis 與 <paramref name="except"/> 之外的群組都給全部動作（同 <see cref="TestApp.GrantBusinessGroups"/>）。</summary>
    private void Grant(string moduleKey, string? except)
    {
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        var code = db.Set<Module>().Single(m => m.Key == moduleKey).ProgramCode;
        foreach (var group in db.Set<PermissionGroup>().Where(g => g.Key != "mis" && g.Key != except).ToList())
            db.Set<GroupProgramPrivilege>().Add(new GroupProgramPrivilege
            {
                GroupId = group.Id, ProgramCode = code, CanRead = true, CanAdd = true, CanEdit = true,
                CanDelete = true, CanPrint = true, CanAmt = true
            });
        db.SaveForTests();
    }

    /// <summary>在 <paramref name="holder"/>（省略＝目標明細）再加一個指向來源明細的明細追溯欄位（不是轉換的追溯欄位），回傳欄位 Id。</summary>
    public async Task<long> AddLineTraceFieldAsync(Chain c, string? holder = null)
    {
        var field = await AddField(Admin, holder ?? c.DstLine, "reference", new { refTarget = new { kind = "module", key = c.Src }, readOnly = true });
        MakeLineTrace(field.Id, c.SrcLine);
        return field.Id;
    }

    /// <summary>這個群組對來源表頭與明細的資料範圍是「自己的」。</summary>
    public void ScopeSourceToOwn(Chain c, string groupKey)
    {
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        var group = db.Set<PermissionGroup>().Single(g => g.Key == groupKey);
        foreach (var m in db.Set<Module>().Where(m => m.Key == c.Src || m.Key == c.SrcLine).ToList())
            db.Set<ModuleDataScope>().Add(new ModuleDataScope { ModuleId = m.Id, GroupId = group.Id, Scope = DataScope.Own });
        db.SaveForTests();
    }

    private void MakeLineTrace(long fieldId, string sourceLineModule)
    {
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        var field = db.Set<Field>().Single(f => f.Id == fieldId);
        field.Config = field.Config with
        {
            RefTarget = new ReferenceTarget(ReferenceTarget.ModuleKind, sourceLineModule), Relation = ReferenceRelation.LineTrace
        };
        db.SaveForTests();
    }

    private void HideField(long fieldId, string groupKey)
    {
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        var group = db.Set<PermissionGroup>().Single(g => g.Key == groupKey);
        db.Set<FieldPermission>().Add(new FieldPermission { GroupId = group.Id, FieldId = fieldId, Access = FieldAccess.Hidden });
        db.SaveForTests();
    }

    /// <summary>直接改庫把來源第 1 列的數量改掉（模擬 pb1 之前就存在的超量資料）。</summary>
    public void ForceSourceQty(Chain c, Source s, decimal qty)
    {
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        var line = db.Set<DynamicModules.Domain.Entities.Dynamic.Record>().Single(r => r.Id == s.LineId);
        var values = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(line.ValuesJson)!;
        values[c.LineQty] = JsonSerializer.SerializeToElement(qty);
        line.ValuesJson = JsonSerializer.Serialize(values);
        db.SaveForTests();
    }

    public async Task<string> DefineAsync(Chain c, bool headerOnly = false, decimal? tolerance = null, string? limit = null)
    {
        var key = "cv-" + Guid.NewGuid().ToString("N")[..8];
        var res = await Admin.PostAsJsonAsync($"{Base}/conversions", Body(c, key, headerOnly, active: true, tolerance, limit: limit));
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        return key;
    }

    /// <summary>設計器停用明細轉換（定義不變）。</summary>
    public async Task DeactivateAsync(Chain c, string key)
    {
        var res = await Admin.PutAsJsonAsync($"{Base}/conversions/{key}", Body(c, key, headerOnly: false, active: false));
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
    }

    /// <summary>設計器改明細轉換的上限檢查時機（s4p3 K-09），回傳原始回應。</summary>
    public Task<HttpResponseMessage> SetLimitAsync(Chain c, string key, string? limit) =>
        Admin.PutAsJsonAsync($"{Base}/conversions/{key}", Body(c, key, headerOnly: false, active: true, limit: limit));

    /// <summary>設計器改明細轉換的允許超轉比例（超轉容許設計 D-01），回傳原始回應。</summary>
    public Task<HttpResponseMessage> SetToleranceAsync(Chain c, string key, decimal? tolerance) =>
        Admin.PutAsJsonAsync($"{Base}/conversions/{key}", Body(c, key, headerOnly: false, active: true, tolerance));

    /// <summary>直接改庫把來源明細的數量欄位標成履約欄位（等同套件宣告的結果；設計器不能建）。</summary>
    public void MarkTraceTotal(Chain c)
    {
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        var f = db.Set<DynamicModules.Domain.Entities.Dynamic.Field>().Single(x => x.Id == c.LineQtyId);
        f.Config = f.Config with { TraceTotal = new DynamicModules.Domain.ValueObjects.TraceTotalConfig("none", null, null, [new("test-src", "x")]) };
        db.SaveForTests();
    }

    /// <summary>直接改庫替明細轉換加上 fulfills（等同套件或整合宣告的結果；設計器不能建）。</summary>
    public void MarkFulfills(Chain c, string key)
    {
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        var cv = db.Set<DynamicModules.Domain.Entities.Dynamic.Conversion>().Single(x => x.Key == key);
        cv.Definition = cv.Definition with { Lines = cv.Definition.Lines! with { FulfillsFieldId = c.LineQtyId } };
        db.SaveForTests();
    }

    /// <summary>直接改庫建一個積木包帳、把目標表頭模組登記成它的成員（等同積木包自己宣告的轉換），回傳積木包代號。</summary>
    public string AttachTargetToApp(Chain c, AppStatus status)
    {
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        var key = "app-" + Guid.NewGuid().ToString("N")[..8];
        var dst = db.Set<Module>().Single(m => m.Key == c.Dst).Id;
        db.Set<App>().Add(new App
        {
            Key = key, NameI18n = new I18nText([KeyValuePair.Create("zh-TW", key)]), PackageVersion = "1.0.0", FormatVersion = 15,
            Source = "test", Status = status, RowVersion = Guid.NewGuid().ToString(), Modules = [new AppModule { Code = "dst", ModuleId = dst }]
        });
        db.SaveForTests();
        return key;
    }

    public void SetAppStatus(string key, AppStatus status)
    {
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        db.Set<App>().Single(a => a.Key == key).Status = status;
        db.SaveForTests();
    }

    /// <summary>讀轉換目前的 fulfills 欄位。</summary>
    public long? FulfillsOf(string key)
    {
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        return db.Set<DynamicModules.Domain.Entities.Dynamic.Conversion>().Single(x => x.Key == key).Definition.Lines?.FulfillsFieldId;
    }

    /// <summary>設計器把轉換改成只轉表頭（Lines 為 null），回傳原始回應。</summary>
    public Task<HttpResponseMessage> SaveHeaderOnlyAsync(Chain c, string key) =>
        Admin.PutAsJsonAsync($"{Base}/conversions/{key}", Body(c, key, headerOnly: true, active: true));

    /// <summary>設計器送出帶 fulfillsFieldId 的明細轉換（新建或更新），回傳原始回應。</summary>
    public Task<HttpResponseMessage> SaveWithFulfillsAsync(Chain c, string key, bool create) => create
        ? Admin.PostAsJsonAsync($"{Base}/conversions", Body(c, key, headerOnly: false, active: true, fulfills: c.LineQtyId))
        : Admin.PutAsJsonAsync($"{Base}/conversions/{key}", Body(c, key, headerOnly: false, active: true, fulfills: c.LineQtyId));

    private static object Body(Chain c, string key, bool headerOnly, bool active, decimal? tolerance = null, long? fulfills = null, string? limit = null)
    {
        object definition = headerOnly
            ? new
            {
                sourceStates = Array.Empty<long>(),
                header = new { sourceFieldId = c.DstFromId, copy = new[] { new { from = c.SrcTitleId, to = c.DstTitleId } } }
            }
            : new
            {
                sourceStates = Array.Empty<long>(),
                header = new { sourceFieldId = c.DstFromId, copy = new[] { new { from = c.SrcTitleId, to = c.DstTitleId } } },
                lines = new
                {
                    sourceModuleKey = c.SrcLine, targetModuleKey = c.DstLine, sourceLineFieldId = c.DstLineFromId,
                    quantity = new { from = c.LineQtyId, to = c.DstQtyId },
                    copy = new[] { new { from = c.LineTitleId, to = c.DstLineTitleId } },
                    tolerancePercent = tolerance, fulfillsFieldId = fulfills, limit
                }
            };
        return new { key, name = Zh("轉換"), sourceModuleKey = c.Src, targetModuleKey = c.Dst, active, definition };
    }

    public async Task<Source> NewSourceAsync(Chain c, string title, decimal qty)
    {
        var res = await Admin.PostAsJsonAsync($"{Base}/modules/{c.Src}/records", new
        {
            values = new Dictionary<string, object> { [c.SrcTitle] = title },
            details = new Dictionary<string, object[]>
            {
                [c.SrcLine] = [new { values = new Dictionary<string, object> { [c.LineTitle] = "六角螺絲", [c.LineQty] = qty } }]
            }
        });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        var body = await JsonOf(res);
        return new Source(body.GetProperty("id").GetInt64(), body.GetProperty("details").GetProperty(c.SrcLine)[0].GetProperty("id").GetInt64());
    }

    /// <summary>以 admin 轉換，回傳目標表頭 Id。</summary>
    public async Task<long> ConvertAsync(Source s, string key, params (long LineId, decimal Qty)[] lines)
    {
        var res = await Admin.PostAsJsonAsync($"{Base}/records/{s.Id}/conversions/{key}/convert", new
        {
            lines = lines.Length == 0 ? null : lines.Select(l => new { sourceLineId = l.LineId, quantity = l.Qty }).ToArray()
        });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        return (await JsonOf(res)).GetProperty("id").GetInt64();
    }

    public async Task<JsonElement> GetAsync(long id) => await JsonOf(await Admin.GetAsync($"{Base}/records/{id}"));

    private static string Rv(JsonElement r) => r.GetProperty("rowVersion").GetString()!;

    private static JsonElement Row(JsonElement record, string lineModule, int index) =>
        record.GetProperty("details").GetProperty(lineModule).EnumerateArray().OrderBy(r => r.GetProperty("id").GetInt64()).ElementAt(index);

    public Task<HttpResponseMessage> SetTargetQtyAsync(HttpClient client, Chain c, long targetId, int row, decimal? qty) =>
        SetTargetRowsAsync(client, c, targetId, [(row, c.DstQty, qty)]);

    public Task<HttpResponseMessage> SetTargetQtysAsync(Chain c, long targetId, params (int Row, decimal Qty)[] rows) =>
        SetTargetRowsAsync(Sales, c, targetId, rows.Select(r => (r.Row, c.DstQty, (object?)r.Qty)).ToArray());

    public Task<HttpResponseMessage> SetTargetLineTitleAsync(Chain c, long targetId, int row, string title) =>
        SetTargetRowsAsync(Sales, c, targetId, [(row, c.DstLineTitle, title)]);

    private async Task<HttpResponseMessage> SetTargetRowsAsync(HttpClient client, Chain c, long targetId, (int Row, string Key, object? Value)[] changes)
    {
        var record = await GetAsync(targetId);
        var rows = changes.Select(ch =>
        {
            var r = Row(record, c.DstLine, ch.Row);
            return (object)new
            {
                id = r.GetProperty("id").GetInt64(), values = new Dictionary<string, object?> { [ch.Key] = ch.Value }, rowVersion = Rv(r)
            };
        }).ToArray();
        return await client.PutAsJsonAsync($"{Base}/records/{targetId}",
            new { values = new { }, rowVersion = Rv(record), details = new Dictionary<string, object[]> { [c.DstLine] = rows } });
    }

    /// <summary>同一請求刪掉第 <paramref name="deleteRow"/> 列、把第 <paramref name="setRow"/> 列數量改成 <paramref name="qty"/>。</summary>
    public async Task<HttpResponseMessage> DeleteTargetRowAndSetQtyAsync(Chain c, long targetId, int deleteRow, int setRow, decimal qty)
    {
        var record = await GetAsync(targetId);
        var del = Row(record, c.DstLine, deleteRow);
        var set = Row(record, c.DstLine, setRow);
        return await Sales.PutAsJsonAsync($"{Base}/records/{targetId}", new
        {
            values = new { }, rowVersion = Rv(record),
            details = new Dictionary<string, object[]>
            {
                [c.DstLine] =
                [
                    new { id = del.GetProperty("id").GetInt64(), rowVersion = Rv(del), _delete = true },
                    new { id = set.GetProperty("id").GetInt64(), values = new Dictionary<string, object?> { [c.DstQty] = qty }, rowVersion = Rv(set) }
                ]
            }
        });
    }

    public async Task<IReadOnlyList<long>> TargetLineIdsAsync(Chain c, long targetId) =>
        (await GetAsync(targetId)).GetProperty("details").GetProperty(c.DstLine).EnumerateArray()
        .Select(r => r.GetProperty("id").GetInt64()).ToList();

    public async Task DeleteRecordAsync(long id)
    {
        var res = await Admin.DeleteAsync($"{Base}/records/{id}?rowVersion={Rv(await GetAsync(id))}");
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
    }

    /// <summary>
    /// 平台目前沒有「還原刪除」的入口：在一個 scope 內把記錄改回未刪除、經 UnitOfWork 提交（進寫入日誌），
    /// 再單獨跑數量階段，驗它的還原分支（防禦性，供日後還原功能或其他寫入路徑）。
    /// </summary>
    public async Task<DynamicModules.Application.Common.ServiceResult?> RestoreThroughStageAsync(IReadOnlyCollection<long> ids)
    {
        using var scope = app.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<DynamicDbContext>();
        foreach (var r in db.Set<DynamicModules.Domain.Entities.Dynamic.Record>().Where(r => ids.Contains(r.Id)).ToList()) r.DeleteFlag = false;
        await sp.GetRequiredService<IUnitOfWork>().CommitAsync(default);
        return await sp.GetRequiredService<ConversionQuantityStage>().RunAsync(default);
    }

    public async Task<HttpResponseMessage> SetTargetTitleAsync(Chain c, long targetId, string title)
    {
        var record = await GetAsync(targetId);
        return await Sales.PutAsJsonAsync($"{Base}/records/{targetId}",
            new { values = new Dictionary<string, object> { [c.DstTitle] = title }, rowVersion = Rv(record) });
    }

    public async Task<HttpResponseMessage> SetSourceTitleAsync(Chain c, Source s, string title)
    {
        var record = await GetAsync(s.Id);
        return await Sales.PutAsJsonAsync($"{Base}/records/{s.Id}",
            new { values = new Dictionary<string, object> { [c.SrcTitle] = title }, rowVersion = Rv(record) });
    }

    public async Task<HttpResponseMessage> SetStatusAsync(Chain c, long targetId, long optionId, HttpClient? client = null)
    {
        var record = await GetAsync(targetId);
        return await (client ?? Admin).PutAsJsonAsync($"{Base}/records/{targetId}",
            new { values = new Dictionary<string, object> { [c.DstStatus] = $"opt_{optionId}" }, rowVersion = Rv(record) });
    }

    public async Task<HttpResponseMessage> SetSourceQtyAsync(Chain c, Source s, decimal? qty)
    {
        var record = await GetAsync(s.Id);
        var line = Row(record, c.SrcLine, 0);
        return await Sales.PutAsJsonAsync($"{Base}/records/{s.Id}", new
        {
            values = new { }, rowVersion = Rv(record),
            details = new Dictionary<string, object[]>
            {
                [c.SrcLine] = [new { id = s.LineId, values = new Dictionary<string, object?> { [c.LineQty] = qty }, rowVersion = Rv(line) }]
            }
        });
    }

    public async Task<HttpResponseMessage> DeleteSourceLineAsync(Chain c, Source s)
    {
        var record = await GetAsync(s.Id);
        var line = Row(record, c.SrcLine, 0);
        return await Sales.PutAsJsonAsync($"{Base}/records/{s.Id}", new
        {
            values = new { }, rowVersion = Rv(record),
            details = new Dictionary<string, object[]> { [c.SrcLine] = [new { id = s.LineId, rowVersion = Rv(line), _delete = true }] }
        });
    }

    public async Task<IReadOnlyList<decimal>> TargetQtysAsync(Chain c, long targetId) =>
        (await GetAsync(targetId)).GetProperty("details").GetProperty(c.DstLine).EnumerateArray()
        .OrderBy(r => r.GetProperty("id").GetInt64())
        .Select(r => r.GetProperty("values").TryGetProperty(c.DstQty, out var q) && q.ValueKind == JsonValueKind.Number ? q.GetDecimal() : 0m)
        .ToList();

    public async Task<decimal?> SourceQtyAsync(Chain c, Source s)
    {
        var line = Row(await GetAsync(s.Id), c.SrcLine, 0).GetProperty("values");
        return line.TryGetProperty(c.LineQty, out var q) && q.ValueKind == JsonValueKind.Number ? q.GetDecimal() : null;
    }

    public async Task<string?> StatusAsync(Chain c, long id) =>
        (await GetAsync(id)).GetProperty("values").GetProperty(c.DstStatus).GetString();

    /// <summary>記錄頁第一個轉換的第 1 列剩餘量。</summary>
    public async Task<decimal> RemainingAsync(Source s) =>
        (await JsonOf(await Admin.GetAsync($"{Base}/records/{s.Id}/conversions")))[0].GetProperty("lines")[0].GetProperty("remaining").GetDecimal();

    public static async Task OkAsync(HttpResponseMessage res) =>
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());

    /// <summary>斷言 409；<paramref name="expected"/> 不是 null 時訊息要完全相等。回傳訊息。</summary>
    public static async Task<string> ConflictAsync(HttpResponseMessage res, string? expected)
    {
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.Conflict, body);
        var message = JsonDocument.Parse(body).RootElement.GetProperty("message").GetString()!;
        if (expected is not null) message.Should().Be(expected);
        return message;
    }
}
