using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.TestSupport;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Ops;

/// <summary>
/// 公司識別跟著備份走（階段 5 設計 §11.1、R-05）：備份後換掉並清掉舊圖，用那份備份的資料庫快照與附件開站，備份當下的 Logo、名稱、主色都回來。
/// 只跑 SQLite（直接把快照檔放回去；PostgreSQL 的還原要 pg_restore，附件那一半與資料庫種類無關）。
/// </summary>
public class BrandBackupTests
{
    private static async Task Upload(TestApp app, string variant, byte[] bytes)
    {
        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        (await app.AsUser().PostAsync($"{Base}/system/brand/logo?variant={variant}", new MultipartFormDataContent { { file, "file", "logo.png" } })).EnsureSuccessStatusCode();
    }

    private static async Task Identity(TestApp app, string siteName, string primaryColor) =>
        (await app.AsUser().PutAsJsonAsync($"{Base}/system/theme", new { mode = "system", style = "signature", siteName, primaryColor })).EnsureSuccessStatusCode();

    [Fact]
    public async Task Restored_LogosNameAndColor_AreTheBackedUpOnes()
    {
        if (TestDatabase.IsPostgres) return;
        using var app = new BackupTests.BackupApp();
        var (light, dark) = (LogoBytes.Png(50, 20), LogoBytes.Png(60, 20));
        await Upload(app, "light", light);
        await Upload(app, "dark", dark);
        await Identity(app, "示範科技", "#0E7C66");
        await BackupTests.Worker(app).TickAsync(CancellationToken.None);
        var run = (await BackupTests.Runs(app)).Should().ContainSingle().Subject;
        run.Status.Should().Be(BackupRunStatus.Succeeded, run.ErrorDetail);

        // 備份之後換掉、清掉舊圖：還原只能靠備份裡的檔
        await Upload(app, "light", LogoBytes.Png(70, 20));
        (await app.AsUser().DeleteAsync($"{Base}/system/brand/logo?variant=dark")).EnsureSuccessStatusCode();
        await Identity(app, "換過的名稱", "#112233");
        (await JsonOf(await app.AsUser().PostAsync($"{Base}/attachments/sweep?graceMinutes=0", null))).GetProperty("deleted").GetInt32().Should().Be(2);

        var database = Path.Combine(app.Root, "restored.db");
        File.Copy(Path.Combine(app.Root, "sets", run.SetName!, "database.sqlite"), database);
        using var restored = new TestApp(sharedConnectionString: $"Data Source={database};Pooling=False");
        foreach (var line in await File.ReadAllLinesAsync(Path.Combine(app.Root, "sets", run.SetName!, "attachments.txt")))
        {
            var id = line.Split('\t')[0];
            var relative = Path.Combine(id[..2], id[2..4], id);
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(restored.AttachmentRoot, relative))!);
            File.Copy(Path.Combine(app.Root, "attachments", relative), Path.Combine(restored.AttachmentRoot, relative));
        }

        var anonymous = restored.AsUser(null);
        foreach (var (variant, bytes) in new[] { ("light", light), ("dark", dark) })
        {
            var res = await anonymous.GetAsync($"{Base}/brand/logo?variant={variant}");
            res.StatusCode.Should().Be(HttpStatusCode.OK, variant);
            (await res.Content.ReadAsByteArrayAsync()).Should().Equal(bytes, variant);
        }
        var theme = await JsonOf(await anonymous.GetAsync($"{Base}/theme"));
        theme.GetProperty("siteName").GetString().Should().Be("示範科技");
        theme.GetProperty("brand").GetProperty("primaryColor").GetString().Should().Be("#0E7C66");
    }
}
