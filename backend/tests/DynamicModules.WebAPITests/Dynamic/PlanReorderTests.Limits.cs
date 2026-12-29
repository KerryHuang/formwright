using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using R = DynamicModules.WebAPITests.Dynamic.SalesRig;

namespace DynamicModules.WebAPITests.Dynamic;

public abstract partial class PlanReorderTests
{
    /// <summary>和採購無關的自訂套件：平台收得下的極大數量、兩種換算設定、沒有狀態流程的單據來源。</summary>
    [Trait("Category", "Postgres")]
    public sealed class Limits : PlanReorderTests
    {
        private async Task<long> ThingAsync(string name, decimal min, params (string Label, object? Value)[] more) =>
            await CreateAsync(RefillPackage.Thing, await ByLabelAsync(RefillPackage.Thing, [("名稱", name), ("下限", min), .. more]));

        private async Task MoveAsync(long thing, decimal qty) => await CreateAsync(RefillPackage.Move, await ByLabelAsync(RefillPackage.Move, ("耗材", thing), ("數量", qty)));

        private async Task<long> ComingAsync(long thing, decimal qty) => await CreateAsync(RefillPackage.Coming,
            await ByLabelAsync(RefillPackage.Coming, ("耗材", thing), ("數量", qty), ("到貨狀態", await Rig.OptionAsync(RefillPackage.Coming, "到貨狀態", "未到"))));

        private Task<HttpResponseMessage> TopUpAsync() => Admin.PostAsJsonAsync($"{Base}/modules/{RefillPackage.Run}/records", new { values = new { } });

        private async Task<Dictionary<long, Dictionary<string, JsonElement>>> RowsAsync() =>
            (await LinesOfAsync(R.Id(await R.OkAsync(await TopUpAsync())), RefillPackage.RunLine)).ToDictionary(x => x["耗材"].GetInt64());

        /// <summary>平台收得下 15 位有效數字：乘上小數位後超過浮點數能精確表示的範圍，仍要逐位相同，不能誤判成索引不完整。</summary>
        [Fact]
        public async Task LargeQuantities_ComparedExactly()
        {
            await RefillPackage.OpenAsync(Admin, RefillPackage.WithDocuments);
            decimal[] amounts = [123456789012345m, 123456789012.345m, 999999999999.999m, 0.001m, 1000000000000000m];
            var things = new Dictionary<long, decimal>();
            foreach (var amount in amounts)
            {
                var id = await ThingAsync($"量 {amount}", 5);
                await ComingAsync(id, amount);
                things[id] = amount;
            }
            var rows = await RowsAsync();
            foreach (var (id, amount) in things) rows[id]["在途量"].GetDecimal().Should().Be(amount);

            // 收發帳的核對走同一種比較；存量遠高於下限，不列出但要算得完
            foreach (var (id, amount) in things) await MoveAsync(id, amount);
            (await RowsAsync()).Keys.Should().Equal(things.Single(t => t.Value == 0.001m).Key);
        }

        /// <summary>加總超過能精確表示的上限：說出是哪一份資料、整次不執行；排程留下同一句原因。單據來源與餘額來源都一樣。</summary>
        [Theory]
        [InlineData(true, "在途單")]
        [InlineData(false, "收發帳")]
        public async Task SumOverflow_NamedAndRolledBack(bool documents, string module)
        {
            await RefillPackage.OpenAsync(Admin, RefillPackage.WithDocuments);
            var (fine, thing) = (await ThingAsync("試紙", 5), await ThingAsync("墊片", 5));
            for (var i = 0; i < 10; i++)
                if (documents) await ComingAsync(thing, 1000000000000000m);
                else await MoveAsync(thing, 1000000000000000m);
            (await RejectedAsync(await TopUpAsync(), HttpStatusCode.Conflict, "PlanAmountOverflow")).Should().Contain($"「{module}」");
            (await ListAsync(RefillPackage.Run)).Should().BeEmpty();
            (await ListAsync(RefillPackage.Ask)).Should().BeEmpty();

            await ScheduleAsync("admin", key: RefillPackage.PlanKey);
            At(4, "06:10");
            await TickAsync();
            var run = (await ListAsync(RefillPackage.Run)).Should().ContainSingle().Subject;
            run.GetProperty("values").GetProperty((await KeysAsync(RefillPackage.Run))["原因"]).GetString().Should().Contain($"「{module}」").And.NotContain("墊片");
            (await ListAsync(RefillPackage.Ask)).Should().BeEmpty();
            fine.Should().NotBe(thing);
        }

        /// <summary>各自都收得下、加起來超過 15 位有效數字：記不進執行紀錄的欄位，也是加總超出範圍，不能四捨五入後照存。</summary>
        [Fact]
        public async Task SumBeyondFieldPrecision_Rejected()
        {
            await RefillPackage.OpenAsync(Admin, RefillPackage.WithDocuments);
            var thing = await ThingAsync("墊片", 5);
            await ComingAsync(thing, 123456789012345m);
            await ComingAsync(thing, 0.001m);
            (await RejectedAsync(await TopUpAsync(), HttpStatusCode.Conflict, "PlanAmountOverflow")).Should().Contain("「在途單」");
            (await ListAsync(RefillPackage.Run)).Should().BeEmpty();
        }

        /// <summary>兩種產出讀同一份換算表、但用不同的換算欄位：各算各的，不能拿第一種的來用。</summary>
        [Fact]
        public async Task EachOutput_UsesItsOwnRatio()
        {
            await RefillPackage.OpenAsync(Admin, RefillPackage.WithTwoRatios);
            async Task<long> UnitOfAsync(string name) => await CreateAsync(RefillPackage.Unit, await ByLabelAsync(RefillPackage.Unit, ("名稱", name), ("小數位", 0), ("啟用", true)));
            var (piece, box) = (await UnitOfAsync("個"), await UnitOfAsync("箱"));
            async Task<long> KindAsync(string name, string kind)
            {
                var id = await ThingAsync(name, 24, ("類別", await Rig.OptionAsync(RefillPackage.Thing, "類別", kind)), ("基準單位", piece), ("申請單位", box));
                await CreateAsync(RefillPackage.Pack, await ByLabelAsync(RefillPackage.Pack, ("耗材", id), ("單位", box), ("甲換算", 24), ("乙換算", 12), ("啟用", true)));
                return id;
            }
            var (a, b) = (await KindAsync("試紙", "甲"), await KindAsync("墊片", "乙"));
            var rows = await RowsAsync();
            rows.ToDictionary(r => r.Key, r => (r.Value["建議量"].GetDecimal(), r.Value["單位"].GetInt64(), r.Value["申請數量"].GetDecimal()))
                .Should().BeEquivalentTo(new Dictionary<long, (decimal, long, decimal)> { [a] = (24, box, 1), [b] = (24, box, 2) });
        }

        /// <summary>計入的狀態放在一般下拉欄位（沒有狀態流程保護）：那個欄位與計入的選項不能停用，其他選項照常。</summary>
        [Fact]
        public async Task StateField_WithoutWorkflow_Protected()
        {
            await RefillPackage.OpenAsync(Admin, RefillPackage.WithDocuments);
            var state = (await Rig.FieldsAsync(RefillPackage.Coming)).Single(f => f.GetProperty("label").GetProperty("zh-TW").GetString() == "到貨狀態");
            var id = state.GetProperty("id").GetInt64();
            var options = state.GetProperty("options").EnumerateArray().ToDictionary(o => o.GetProperty("label").GetProperty("zh-TW").GetString()!, o => o);
            Task<HttpResponseMessage> OffAsync(string option) => Admin.PutAsJsonAsync($"{Base}/options/{options[option].GetProperty("id").GetInt64()}",
                new { label = options[option].GetProperty("label"), color = (string?)null, active = false });
            (await RejectedAsync(await Admin.PutAsJsonAsync($"{Base}/fields/{id}/status", new { status = "inactive" }), HttpStatusCode.Conflict, "PlanFieldInUse")).Should().Contain("耗材補充").And.Contain("到貨狀態");
            await RejectedAsync(await OffAsync("未到"), HttpStatusCode.Conflict, "PlanFieldInUse");
            await OkAsync(await OffAsync("作廢"));
            var check = await R.OkAsync(await Admin.GetAsync($"{Base}/fields/{id}/delete-check"), HttpStatusCode.OK);
            check.GetProperty("blockers").EnumerateArray().Select(b => b.GetProperty("kind").GetString()).Should().Contain("plan");
        }
    }
}
