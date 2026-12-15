namespace DiskMap.Core.Tests;

/// <summary>A generic folder name carries the project or app it belongs to.</summary>
public class ItemNameTests
{
    [Theory]
    [InlineData(@"C:\code\my-app\node_modules", "my-app (node_modules)")]
    [InlineData(@"C:\code\my-app\node_modules\left-pad\node_modules", "my-app (node_modules)")]
    [InlineData(@"C:\code\my-app\node_modules\.cache", "my-app (.cache)")]
    [InlineData(@"C:\Users\me\AppData\Local\Spotify\Browser\Cache", "Spotify (Cache)")]
    [InlineData(@"C:\Users\me\AppData\Local\Spotify\Data", "Spotify (Data)")]
    [InlineData(@"C:\Users\me\AppData\Roaming\Code\GPUCache\", "Code (GPUCache)")]
    [InlineData(@"C:\ProgramData\Acme\cache", "Acme (cache)")]
    [InlineData(@"D:\work\api\build", "api (build)")]
    [InlineData(@"C:\Users\me\.gradle\caches", ".gradle (caches)")]
    [InlineData(@"C:\Users\me\Downloads\movie.mkv", "movie.mkv")]
    [InlineData(@"C:\Users\me\AppData\Local\Temp\.net", ".net")]
    [InlineData(@"D:\cache", "cache")]
    public void NamesTheOwnerOfAGenericFolder(string path, string expected) =>
        Assert.Equal(expected, CanonicalPath.ItemName(path));
}
