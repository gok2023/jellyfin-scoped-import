using System.Security.Cryptography;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Providers;

namespace ScopedImport;

public sealed partial class Importer
{
    private const int MaxImageBytes = 24 * 1024 * 1024;

    // The normal Jellyfin image saver may replace or remove files alongside media.
    // Download through the selected providers but only store validated internal artwork.
    private async Task<List<ItemImageInfo>> GetSeasonImages(BaseItem item, LibraryOptions options, string? language,
        Operation op, CancellationToken ct)
    {
        var result = new List<ItemImageInfo>();
        if (imageProcessor is null) return result;
        using var readOnly = RepositoryGuard.ReadOnlyScope();
        var query = new ImageRefreshOptions(new ResolutionDirectory())
        {
            ImageRefreshMode = MetadataRefreshMode.FullRefresh, IsAutomated = false, ReplaceAllImages = true
        };
        var settings = options.GetTypeOptions(item.GetType().Name) ?? new TypeOptions { Type = item.GetType().Name };
        var images = new List<(IRemoteImageProvider Provider, RemoteImageInfo Info)>();
        var id = item.Id;
        var directory = item.GetInternalMetadataPath();
        foreach (var provider in providers.GetImageProviders(item, query).OfType<IRemoteImageProvider>())
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var supported = provider.GetSupportedImages(item).Where(settings.IsEnabled).ToHashSet();
                if (supported.Count == 0) continue;
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(30));
                var candidates = await provider.GetImages(item, timeout.Token);
                timeout.Token.ThrowIfCancellationRequested();
                foreach (var image in candidates.Take(1000))
                {
                    if (supported.Contains(image.Type) && !string.IsNullOrWhiteSpace(image.Url)
                        && image.Type is ImageType.Primary or ImageType.Backdrop or ImageType.Thumb or ImageType.Banner
                            or ImageType.Art or ImageType.Logo or ImageType.Box or ImageType.BoxRear or ImageType.Disc or ImageType.Menu
                        && !(image.Width < settings.GetMinWidth(image.Type)))
                        images.Add((provider, image));
                }
            }
            catch (Exception ex) when (ProviderFailure(ex, ct))
            {
                lock (op) op.Warnings.Add($"{provider.Name} 未能查询图片（{ex.GetType().Name}）：{item.Name}");
            }
        }

        foreach (var group in images.GroupBy(i => i.Info.Type))
        {
            var limit = group.Key == ImageType.Backdrop ? settings.GetLimit(group.Key) : 1;
            var found = 0;
            // Stable sorting retains Jellyfin's provider order for equally preferred images.
            foreach (var (provider, info) in group.OrderBy(i => ImageLanguageRank(i.Info.Language, language))
                .DistinctBy(i => i.Info.Url).Take(limit + 3))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeout.CancelAfter(TimeSpan.FromSeconds(30));
                    using var response = await provider.GetImageResponse(info.Url, timeout.Token);
                    response.EnsureSuccessStatusCode();
                    var image = await StoreImage(id, directory, response.Content, group.Key, settings.GetMinWidth(group.Key), timeout.Token);
                    if (result.Any(other => other.Type == group.Key && Same(other.Path, image.Path))) continue;
                    result.Add(image);
                    if (++found >= limit) break;
                }
                catch (Exception ex) when (ProviderFailure(ex, ct))
                {
                    lock (op) op.Warnings.Add($"{provider.Name} 的 {group.Key} 图片不可用（{ex.GetType().Name}）：{item.Name}");
                }
            }
        }
        return result;
    }

    private static bool ProviderFailure(Exception ex, CancellationToken ct) =>
        !ct.IsCancellationRequested && ex is not (OutOfMemoryException or UnauthorizedAccessException
            or System.Security.SecurityException or RepositoryProtectionException or NfoSafetyException);

    private static int ImageLanguageRank(string? actual, string? preferred)
    {
        if (string.IsNullOrWhiteSpace(preferred)) return 0;
        if (string.IsNullOrWhiteSpace(actual)) return 2;
        if (Same(actual, preferred)) return 0;
        return Same(actual.Split('-', '_')[0], preferred.Split('-', '_')[0]) ? 1 : 3;
    }

    private async Task<ItemImageInfo> StoreImage(Guid id, string directory, HttpContent content, ImageType type, int minWidth, CancellationToken ct)
    {
        if (content.Headers.ContentLength > MaxImageBytes) throw new InvalidDataException("图片过大。");
        await using var source = await content.ReadAsStreamAsync(ct);
        using var bytes = new MemoryStream();
        var block = new byte[65536];
        while (await source.ReadAsync(block, ct) is int count && count > 0)
        {
            if (bytes.Length + count > MaxImageBytes) throw new InvalidDataException("图片过大。");
            bytes.Write(block, 0, count);
        }
        var extension = ImageExtension(bytes.GetBuffer().AsSpan(0, (int)bytes.Length));
        bytes.Position = 0;
        var hash = Convert.ToHexString(SHA256.HashData(bytes));
        var root = Full(configuration.ApplicationPaths.InternalMetadataPath);
        var key = id.ToString("N");
        if (!Same(Full(directory), Path.Combine(root, "library", key[..2], key))
            || library.GetVirtualFolders().SelectMany(l => l.Locations).Any(p => Same(directory, Full(p)) || Below(directory, Full(p))))
            throw new RepositoryProtectionException("目标不是独立的 Jellyfin 内部图片目录。");
        Check(root);
        foreach (var part in new[] { "library", key[..2], key })
        {
            root = Path.Combine(root, part);
            Directory.CreateDirectory(root);
            Check(root);
        }
        var path = Path.Combine(root, $"scopedimport-{hash.ToLowerInvariant()}{extension}");
        var created = false;
        try
        {
            if (!File.Exists(path))
            {
                await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                created = true;
                bytes.Position = 0;
                await bytes.CopyToAsync(output, ct);
            }
            else
            {
                Check(path);
                using var input = File.OpenRead(path);
                if (input.Length != bytes.Length || Convert.ToHexString(SHA256.HashData(input)) != hash)
                    throw new InvalidDataException("已有内部图片校验失败。");
            }
            var size = imageProcessor!.GetImageDimensions(path);
            if (size.Width <= 0 || size.Width < minWidth || size.Height <= 0 || (long)size.Width * size.Height > 64000000)
                throw new InvalidDataException("图片尺寸无效。");
            ct.ThrowIfCancellationRequested();
            return new ItemImageInfo { Type = type, Path = path, DateModified = File.GetLastWriteTimeUtc(path), Width = size.Width, Height = size.Height };
        }
        catch
        {
            if (created) File.Delete(path);
            throw;
        }
    }

    private static string ImageExtension(ReadOnlySpan<byte> image)
    {
        if (image is [0xff, 0xd8, 0xff, .., 0xff, 0xd9]) return ".jpg";
        if (image is [137, 80, 78, 71, 13, 10, 26, 10, .., 73, 69, 78, 68, 174, 66, 96, 130]) return ".png";
        if (image.Length > 12 && image[..4].SequenceEqual("RIFF"u8) && image[8..12].SequenceEqual("WEBP"u8)) return ".webp";
        if (image.StartsWith("GIF87a"u8) || image.StartsWith("GIF89a"u8)) return ".gif";
        throw new InvalidDataException("不是支持的图片文件。");
    }
}
