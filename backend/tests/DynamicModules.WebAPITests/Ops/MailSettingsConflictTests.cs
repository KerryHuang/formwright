using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DynamicModules.Application.Dynamic.MailService;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using static DynamicModules.WebAPITests.Ops.AlertKit;

namespace DynamicModules.WebAPITests.Ops;

/// <summary>寄信設定兩人同時編輯（#601）：後存的收到 409 stale，先存的內容不被蓋掉；版本不透露密碼有沒有換。</summary>
[Trait("Category", "Postgres")]
public sealed class MailSettingsConflictTests(Xunit.Abstractions.ITestOutputHelper output)
{
    private static async Task StaleAsync(HttpResponseMessage res)
    {
        var text = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.Conflict, text);
        JsonSerializer.Deserialize<JsonElement>(text).GetProperty("code").GetString().Should().Be("stale");
    }

    [Theory]
    [InlineData(true)]    // 已經有設定
    [InlineData(false)]   // 還沒設定過，兩人同時第一次存
    public async Task 兩人讀到同一版_先後儲存_後存的409且不蓋掉(bool configured)
    {
        using var app = App(new FakeMailSender());
        if (configured) (await PutMail(app)).EnsureSuccessStatusCode();
        var version = await MailVersion(app);

        (await PutMail(app, b => { b["host"] = "first.test.invalid"; b["version"] = version; })).EnsureSuccessStatusCode();
        await StaleAsync(await PutMail(app, b => { b["host"] = "second.test.invalid"; b["password"] = "other-pw"; b["version"] = version; }));

        var row = (await MailRow(app))!;
        row.Host.Should().Be("first.test.invalid");
        // 重新讀到最新版本後就存得進去
        (await PutMail(app, b => b["host"] = "second.test.invalid")).EnsureSuccessStatusCode();
        (await MailRow(app))!.Host.Should().Be("second.test.invalid");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task 同時送出_只有一個成功_留下的是成功那份(bool configured)
    {
        using var app = AtOnceApp(new FakeMailSender());
        if (configured) (await PutMail(app)).EnsureSuccessStatusCode();
        var version = await MailVersion(app);

        var hosts = Enumerable.Range(0, 6).Select(i => $"h{i}.test.invalid").ToList();
        var results = await AtOnce(hosts, h => PutMail(app, b => { b["host"] = h; b["version"] = version; }), output.WriteLine);

        var won = results.Select((r, i) => (r, i)).Where(x => x.r.IsSuccessStatusCode).ToList();
        won.Should().ContainSingle();
        foreach (var lost in results.Where(r => !r.IsSuccessStatusCode)) await StaleAsync(lost);
        (await MailRow(app))!.Host.Should().Be(hosts[won[0].i]);
    }

    [Fact]
    public async Task 只換密碼_別人手上的版本也過期()
    {
        using var app = App(new FakeMailSender());
        (await PutMail(app)).EnsureSuccessStatusCode();
        var version = await MailVersion(app);
        (await PutMail(app, b => { b["password"] = "new-pw"; b["version"] = version; })).EnsureSuccessStatusCode();
        var protectedPassword = (await MailRow(app))!.PasswordProtected;

        await StaleAsync(await PutMail(app, b => { b["password"] = ""; b["version"] = version; }));

        (await MailRow(app))!.PasswordProtected.Should().Be(protectedPassword);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("abc")]
    public async Task 沒帶版本400_帶錯409_都不寫入(string? version)
    {
        using var app = App(new FakeMailSender());
        (await PutMail(app)).EnsureSuccessStatusCode();

        var res = await PutMail(app, b => { b["host"] = "x.test.invalid"; b["version"] = version; });

        res.StatusCode.Should().Be(version is null ? HttpStatusCode.BadRequest : HttpStatusCode.Conflict);
        (await MailRow(app))!.Host.Should().Be("smtp.test.invalid");
    }

    /// <summary>
    /// 版本過期、欄位也填錯：先說內容已被別人改過（409），不能先回欄位錯誤讓人改完再送才知道（#601 第二輪）。版本沒過期的欄位錯誤仍是 400。
    /// </summary>
    [Theory]
    [InlineData("port")]
    [InlineData("security")]
    [InlineData("plaintextAuth")]
    public async Task 版本過期又有欄位錯誤_先回409(string mistake)
    {
        using var app = App(new FakeMailSender());
        (await PutMail(app)).EnsureSuccessStatusCode();
        var old = await MailVersion(app);
        (await PutMail(app, b => b["host"] = "first.test.invalid")).EnsureSuccessStatusCode();
        var protectedPassword = (await MailRow(app))!.PasswordProtected;
        void Mistake(Dictionary<string, object?> b)
        {
            b["password"] = "another-pw";
            if (mistake == "port") b["port"] = 0;
            else b["security"] = mistake == "security" ? "nope" : "none";
        }

        await StaleAsync(await PutMail(app, b => { Mistake(b); b["version"] = old; }));
        (await PutMail(app, Mistake)).StatusCode.Should().Be(HttpStatusCode.BadRequest, "版本是最新的就照常回欄位錯誤");

        var row = (await MailRow(app))!;
        (row.Host, row.PasswordProtected).Should().Be(("first.test.invalid", protectedPassword));
    }

    /// <summary>版本只由修改時間算：其他內容不同（含密碼）版本相同，看版本推不出改了什麼。</summary>
    [Fact]
    public void 版本不含任何欄位內容()
    {
        var at = new DateTime(2026, 12, 30, 1, 2, 3, DateTimeKind.Utc);
        var plain = new MailSettings { Host = "a.test.invalid", ModifiedUtc = at };
        var changed = new MailSettings { Host = "b.test.invalid", UserName = "ops", PasswordProtected = "secret", ModifiedUtc = at };
        MailSettingsVersion.Of(changed).Should().Be(MailSettingsVersion.Of(plain));
        MailSettingsVersion.Of(null).Should().Be("0");
    }

    /// <summary>時鐘沒走或倒退時，下一次的版本仍然不同。</summary>
    [Fact]
    public void 同一刻連存兩次_版本仍不同()
    {
        var now = new DateTime(2026, 12, 30, 1, 2, 3, DateTimeKind.Utc);
        var row = new MailSettings { ModifiedUtc = MailSettingsVersion.Next(new MailSettings(), now) };
        MailSettingsVersion.Next(row, now).Should().BeAfter(row.ModifiedUtc!.Value);
        MailSettingsVersion.Next(row, now.AddMinutes(-5)).Should().BeAfter(row.ModifiedUtc!.Value);
    }
}
