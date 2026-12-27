using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Providers;

namespace MetadataFixtures;

// No network. First source deliberately returns English without a result language.
public abstract class TvSource<T, TInfo>(bool translated) : IRemoteMetadataProvider<T, TInfo>
    where T : BaseItem, IHasLookupInfo<TInfo>, new() where TInfo : ItemLookupInfo, new()
{
    public string Name => translated ? "Lab-Chinese" : "Lab-English";
    public Task<MetadataResult<T>> GetMetadata(TInfo info, CancellationToken ct)
    {
        Fixture.VerifyPath(info.Path);
        ct.ThrowIfCancellationRequested();
        if (translated && (info.MetadataLanguage != "zh-cn" || info.MetadataCountryCode != "CN"))
            return Task.FromResult(new MetadataResult<T>());
        var number = info.IndexNumber;
        var item = new T
        {
            Name = translated ? $"中文标题 {number}" : $"English title {number}",
            Overview = translated ? $"中文简介 {number}" : $"English overview {number}",
            Tagline = translated ? "中文标语" : "English tagline",
            OriginalTitle = "Original title", IndexNumber = number, ParentIndexNumber = info.ParentIndexNumber,
            Genres = ["Fixture genre"], ProductionYear = 2025, CommunityRating = 8.5f
        };
        return Task.FromResult(new MetadataResult<T> { HasMetadata = true, Item = item, ResultLanguage = translated ? "zh-cn" : null });
    }
    public Task<IEnumerable<RemoteSearchResult>> GetSearchResults(TInfo i, CancellationToken ct) =>
        Task.FromResult<IEnumerable<RemoteSearchResult>>([]);
    public Task<HttpResponseMessage> GetImageResponse(string url, CancellationToken ct) => throw new NotSupportedException();
}

public sealed class SeasonEnglish() : TvSource<Season, SeasonInfo>(false);
public sealed class SeasonChinese() : TvSource<Season, SeasonInfo>(true);
public sealed class EpisodeEnglish() : TvSource<Episode, EpisodeInfo>(false);
public sealed class EpisodeChinese() : TvSource<Episode, EpisodeInfo>(true);

public sealed class TvImages : IRemoteImageProvider
{
    private const string Url = "https://fixture.invalid/primary.png";
    private const string Bad = "https://fixture.invalid/broken.png";
    public string Name => "Lab-Images";
    public bool Supports(BaseItem item) => item is Episode or Season;
    public IEnumerable<ImageType> GetSupportedImages(BaseItem item) => [ImageType.Primary];
    public Task<IEnumerable<RemoteImageInfo>> GetImages(BaseItem item, CancellationToken ct)
    {
        Fixture.VerifyPath(item.Path);
        return Task.FromResult<IEnumerable<RemoteImageInfo>>([new RemoteImageInfo
        {
            ProviderName = Name, Language = "zh", Type = ImageType.Primary, Width = 64, Height = 64,
            Url = item.Path.Contains("BadImage", StringComparison.Ordinal) && item is Episode ? Bad : Url
        }]);
    }
    public Task<HttpResponseMessage> GetImageResponse(string url, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("JELLYFIN_TARGETED_LAB")) || url is not (Url or Bad))
            throw new InvalidOperationException("Lab images only");
        // Synthetic, uniformly coloured 64 x 64 PNG.
        var response = new HttpResponseMessage { Content = new ByteArrayContent(url == Bad ? [0, 1, 2] :
            Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAEAAAABACAIAAAAlC+aJAAAAT0lEQVR42u3PQQkAAAgEsGthZoPY0wi+hcEKLDX9WgQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQELgvIEVEtiFhZDQAAAABJRU5ErkJggg==")) };
        response.Content.Headers.ContentType = new("image/png");
        return Task.FromResult(response);
    }
}
