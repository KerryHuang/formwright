using DynamicModules.WebAPI.Ops;
using FluentAssertions;

namespace DynamicModules.WebAPITests.Ops;

/// <summary>審查 M1（r2）：可信的前端資產清單只來自建置產物 wwwroot/assets 第一層的 .js、.mjs；沒有 wwwroot 時是空集合。</summary>
public class ClientAssetCatalogTests
{
    [Fact]
    public void ListsTopLevelScriptsOnly()
    {
        var root = Path.Combine(Path.GetTempPath(), $"fw-assets-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "assets", "sub"));
            foreach (var f in new[] { "index-AbCdEf12.js", "worker-Zz9Yy8Xx.mjs", "index-AbCdEf12.css", "sub/inner-AbCdEf12.js" })
                File.WriteAllText(Path.Combine(root, "assets", f), "");
            File.WriteAllText(Path.Combine(root, "top.js"), "");

            new ClientAssetCatalog(root).Files.Should().BeEquivalentTo(["index-AbCdEf12.js", "worker-Zz9Yy8Xx.mjs"]);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("/nonexistent-fw-webroot")]
    public void NoWebRoot_Empty(string? root) => new ClientAssetCatalog(root).Files.Should().BeEmpty();
}
