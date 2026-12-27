using System.Reflection;
using System.Text.Json;
using Emby.Naming.Common;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Drawing;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Drawing;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Providers;
using Microsoft.Extensions.Logging.Abstractions;
using ScopedImport;
#if JELLYFIN12
using Writer = MediaBrowser.Controller.Persistence.IItemPersistenceService;
#else
using Writer = MediaBrowser.Controller.Persistence.IItemRepository;
#endif

internal static class SeasonChecks
{
    private static void Check(bool value, string reason) { if (!value) throw new Exception(reason); }
    private static void Denied<E>(Action action) where E : Exception
    {
        try { action(); } catch (E) { return; }
        throw new Exception("Expected " + typeof(E).Name);
    }

    public static async Task Run()
    {
        var root = Path.GetFullPath(Path.Combine("artifacts", "season-fixture-" + Guid.NewGuid().ToString("N")));
        var tv = Path.Combine(root, "tv");
        var art = Path.Combine(root, "metadata");
        var seriesPath = Path.Combine(tv, "Example");
        var path = Path.Combine(seriesPath, "Season 04");
        Directory.CreateDirectory(path);
        Directory.CreateDirectory(art);
        var physical = new Folder { Id = Guid.NewGuid(), Path = tv };
        var libraryFolder = new CollectionFolder { Id = Guid.NewGuid(), PhysicalFolderIds = [physical.Id] };
        var series = new Series { Id = Guid.NewGuid(), ParentId = physical.Id, Name = "原剧名", Path = seriesPath,
            PresentationUniqueKey = "example", ProviderIds = new() { ["Tvdb"] = "123" } };
        var season = new Season { Id = Guid.NewGuid(), ParentId = series.Id, SeriesId = series.Id,
            Name = "Season 4", Path = path, IndexNumber = 4, PresentationUniqueKey = "example-4", SeriesPresentationUniqueKey = "example" };
        var other = new Season { Id = Guid.NewGuid(), ParentId = series.Id, SeriesId = series.Id, Name = "Season 1",
            IndexNumber = 1, Path = Path.Combine(seriesPath, "Season 01"), SeriesPresentationUniqueKey = "example" };
        Episode NewEpisode(int n)
        {
            var file = Path.Combine(path, $"S04E{n:00}.mkv");
            File.WriteAllBytes(file, [0]);
            return new Episode { Id = Guid.NewGuid(), Name = $"Original {n}", Overview = "Old", Path = file,
                SeriesId = series.Id, ParentId = season.Id, SeasonId = season.Id, IndexNumber = n, ParentIndexNumber = 4,
                VideoType = VideoType.VideoFile, SeriesPresentationUniqueKey = "example", PresentationUniqueKey = "ep" + n,
                ProviderIds = new() { ["Tvdb"] = n.ToString() }, ImageInfos = [new() { Type = ImageType.Primary, Path = "original.jpg" }] };
        }
        var first = NewEpisode(1);
        var second = NewEpisode(2);
        second.Name = "手工标题";
        second.LockedFields = [MetadataField.Name];
        var locked = NewEpisode(3);
        locked.IsLocked = true;
        var store = new BaseItem[] { physical, libraryFolder, series, season, other, first, second, locked }.ToDictionary(i => i.Id);
        var cache = new Dictionary<Guid, BaseItem>(store);
        var writes = new List<Guid>();
        var queued = new HashSet<Guid>();
        var owner = Guid.NewGuid();
        var clone = typeof(object).GetMethod("MemberwiseClone", BindingFlags.NonPublic | BindingFlags.Instance)!;
        BaseItem? Read(Guid id) => store.TryGetValue(id, out var item) ? (BaseItem)clone.Invoke(item, null)! : null;
        object? Forward(MethodInfo m, object?[]? a)
        {
            switch (m.Name)
            {
                case "RetrieveItem": return Read((Guid)a![0]!);
                case "GetItemList":
                    var q = (InternalItemsQuery)a![0]!;
                    return store.Values.Where(x => (q.Path == null || q.Path == x.Path)
                        && (q.ParentId == Guid.Empty || q.ParentId == x.ParentId)
                        && (!q.IndexNumber.HasValue || q.IndexNumber == x.IndexNumber)
                        && (q.IncludeItemTypes.Length == 0 || q.IncludeItemTypes.Any(t => t.ToString() == x.GetType().Name))).ToList();
                case "SaveItems":
                    var update = ((IReadOnlyList<BaseItem>)a![0]!).Single();
                    writes.Add(update.Id);
                    store[update.Id] = update;
                    return null;
                default: throw new Exception("Unexpected repository call " + m.Name);
            }
        }
        var repository = DispatchProxy.Create<IItemRepository, RepositoryGuard>();
        ((RepositoryGuard)(object)repository).Inner = Stub.Make<IItemRepository>(Forward);
#if JELLYFIN12
        var writer = DispatchProxy.Create<Writer, RepositoryGuard>();
        ((RepositoryGuard)(object)writer).Inner = Stub.Make<Writer>(Forward);
        ((RepositoryGuard)(object)writer).Lookup = repository;
#else
        var writer = repository;
#endif
        var options = new LibraryOptions { PreferredMetadataLanguage = "zh-cn", MetadataCountryCode = "CN" };
        var library = Stub.Make<ILibraryManager>((m, a) =>
        {
            switch (m.Name)
            {
                case "GetVirtualFolders": return new List<VirtualFolderInfo> { new() { ItemId = libraryFolder.Id.ToString(), Name = "Example",
                    Locations = [tv], CollectionType = CollectionTypeOptions.tvshows, LibraryOptions = options } };
                case "FindByPath": return cache.Values.SingleOrDefault(x => x.Path == (string)a![0]!);
                case "GetItemById": return cache.GetValueOrDefault((Guid)a![0]!);
                case "RegisterItem":
                    var item = (BaseItem)a![0]!;
                    cache[item.Id] = item;
                    return null;
                default: throw new Exception("Unexpected library call " + m.Name);
            }
        });
        var paths = Stub.Make<IServerApplicationPaths>((m, _) => m.Name == "get_InternalMetadataPath" ? art : throw new Exception(m.Name));
        var config = Stub.Make<IServerConfigurationManager>((m, _) => m.Name switch
        {
            "get_Configuration" => new ServerConfiguration(), "get_ApplicationPaths" => paths, _ => throw new Exception(m.Name)
        });
        BaseItem.FileSystem = Stub.Make<MediaBrowser.Model.IO.IFileSystem>((m, a) =>
            m.Name == "IsPathFile" ? Path.IsPathRooted((string)a![0]!) : throw new Exception(m.Name));
        BaseItem.Logger = NullLogger<BaseItem>.Instance;
        BaseItem.LibraryManager = library;
        BaseItem.ItemRepository = repository;
        BaseItem.ConfigurationManager = config;
        Video.RecordingsManager = Stub.Make<MediaBrowser.Controller.LiveTv.IRecordingsManager>((m, _) =>
            m.Name == "GetActiveRecordingInfo" ? null : throw new Exception(m.Name));
        var providerTriedWrite = false;
        var attempts = 0;
        IRemoteMetadataProvider<T, TInfo> Remote<T, TInfo>(bool translated)
            where T : BaseItem, IHasLookupInfo<TInfo>, new() where TInfo : ItemLookupInfo, new() =>
            Stub.Make<IRemoteMetadataProvider<T, TInfo>>((m, a) =>
            {
                if (m.Name == "get_Name") return translated ? "Fixture Chinese" : "Fixture English";
                if (m.Name != "GetMetadata") throw new Exception(m.Name);
                var info = (TInfo)a![0]!;
                Check(info.MetadataLanguage == "zh-cn" && info.MetadataCountryCode == "CN", "wrong language");
                Check((info is SeasonInfo si ? si.SeriesProviderIds : ((EpisodeInfo)(ItemLookupInfo)info).SeriesProviderIds)["Tvdb"] == "123", "missing series ID");
                attempts++;
                if (providerTriedWrite) writer.SaveItems([other], default);
                var result = new T { Name = translated ? "中文标题" : "English", Overview = translated ? "中文简介" : "English synopsis",
                    OriginalTitle = "Original", IndexNumber = info.IndexNumber, ParentIndexNumber = info.ParentIndexNumber };
                result.ProviderIds["New"] = "do not persist";
                return Task.FromResult(new MetadataResult<T> { Item = result, HasMetadata = true });
            });
        var images = Stub.Make<IRemoteImageProvider>((m, a) => m.Name switch
        {
            "get_Name" => "Fixture",
            "GetSupportedImages" => new[] { ImageType.Primary },
            "GetImages" => Task.FromResult<IEnumerable<RemoteImageInfo>>([new() { Type = ImageType.Primary, Language = "zh",
                Url = ((BaseItem)a![0]!).Id == second.Id ? "bad" : "good" }]),
            "GetImageResponse" => Task.FromResult(new HttpResponseMessage { Content = new ByteArrayContent((string)a![0]! == "bad"
                ? [0, 1] : Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAEAAAABACAIAAAAlC+aJAAAAT0lEQVR42u3PQQkAAAgEsGthZoPY0wi+hcEKLDX9WgQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQELgvIEVEtiFhZDQAAAABJRU5ErkJggg==")) }),
            _ => throw new Exception(m.Name)
        });
        var processor = Stub.Make<IImageProcessor>((m, a) => m.Name == "GetImageDimensions" && File.Exists((string)a![0]!)
            ? new ImageDimensions(64, 64) : throw new Exception(m.Name));
        var providers = new ProviderStub
        {
            RefreshQueue = queued, TvImages = [images],
            TvSources = item => item switch
            {
                Season => [Remote<Season, SeasonInfo>(false), Remote<Season, SeasonInfo>(true)],
                Episode => [Remote<Episode, EpisodeInfo>(false), Remote<Episode, EpisodeInfo>(true)],
                _ => throw new Exception("Unexpected native provider target " + item.Name)
            }
        };
        var importer = new Importer(library, repository, providers, null!, null!, new NamingOptions(),
#if JELLYFIN12
            writer,
#endif
            config, processor);
        SeasonPreview Preview() => importer.PreviewSeason(new(path), owner, default);
        async Task<JsonElement> Execute(SeasonPreview plan)
        {
            var accepted = JsonSerializer.SerializeToElement(importer.RefreshSeason(plan.PreviewId, owner));
            var id = accepted.GetProperty("OperationId").GetGuid();
            for (int n = 0; n < 500; n++)
            {
                var status = JsonSerializer.SerializeToElement(importer.Status(id));
                if (status.GetProperty("State").GetString() is "Rejected" or "Completed" or "Partial") return status;
                await Task.Delay(10);
            }
            throw new Exception("Season refresh did not finish");
        }
        Denied<InvalidOperationException>(() => importer.PreviewSeason(new(path), Guid.Empty, default));
        Denied<IOException>(() => importer.PreviewSeason(new(seriesPath), owner, default));
        queued.Add(first.Id);
        Denied<IOException>(() => Preview());
        queued.Clear();
        second.IndexNumber = 1;
        Denied<IOException>(() => Preview());
        second.IndexNumber = 2;
        var initial = Preview();
        Check(initial.Number == 4 && initial.Episodes == 3 && initial.Locked == 1 && initial.Language == "zh-cn" && writes.Count == 0, "incorrect preview");
        Denied<InvalidOperationException>(() => importer.RefreshSeason(initial.PreviewId, Guid.NewGuid()));
        first.DateLastSaved = DateTime.UtcNow;
        Check((await Execute(initial)).GetProperty("State").GetString() == "Rejected" && writes.Count == 0 && attempts == 0, "stale preview accepted");
        Denied<InvalidOperationException>(() => importer.RefreshSeason(initial.PreviewId, owner));
        providerTriedWrite = true;
        var rejected = await Execute(Preview());
        Check(rejected.GetProperty("State").GetString() == "Rejected" && writes.Count == 0 && attempts == 1,
            $"Expected one blocked provider attempt, got {attempts} attempts and {writes.Count} writes. {rejected}");
        providerTriedWrite = false;
        var final = await Execute(Preview());
        Check(final.GetProperty("State").GetString() == "Partial" && writes.SequenceEqual([season.Id, first.Id, second.Id]), final.ToString());
        Check(ReferenceEquals(store[series.Id], series) && ReferenceEquals(store[other.Id], other) && ReferenceEquals(store[locked.Id], locked), "scope escaped");
        Check(cache[first.Id].Name == "中文标题" && cache[first.Id].Overview == "中文简介" && !cache[first.Id].ProviderIds.ContainsKey("New"), "language or identity lost");
        Check(cache[second.Id].Name == "手工标题" && cache[second.Id].Overview == "中文简介", "lock ignored");
        Check(cache[first.Id].ImageInfos.Single().Path.StartsWith(art) && cache[second.Id].ImageInfos.Single().Path == "original.jpg", "invalid image policy");
        Check(!Directory.EnumerateFiles(tv, "*", SearchOption.AllDirectories).Any(p => !p.EndsWith(".mkv")), "file written to media");
        var fallback = new Episode { Name = "中文", Overview = "中文简介" };
        Importer.ApplySeasonMetadata(fallback, new Episode { Name = "Title", Overview = "Synopsis" }, "zh-Hans");
        Check(fallback.Name == "中文" && fallback.Overview == "中文简介", "English replaced Chinese");
        Importer.ApplySeasonMetadata(fallback, new Episode { Name = "Title", Overview = "Synopsis" }, "en");
        Check(fallback.Name == "Title" && fallback.Overview == "Synopsis", "language preference ignored");
        var before = RepositoryGuard.SeasonTarget.Of(store[first.Id]);
        var changed = Read(first.Id)!;
        changed.IndexNumber = 99;
        lock (RepositoryGuard.SaveGate)
        {
            Denied<RepositoryProtectionException>(() => RepositoryGuard.SaveSeasonItem(before, changed, writer, default));
            Denied<RepositoryProtectionException>(() => RepositoryGuard.SaveSeasonItem(before, other, writer, default));
            store[first.Id].DateLastSaved = DateTime.UtcNow.AddMinutes(1);
            Denied<RepositoryProtectionException>(() => RepositoryGuard.SaveSeasonItem(before, Read(first.Id)!, writer, default));
        }
        Check(writes.Count == 3, "an unapproved write was forwarded");
        Console.WriteLine("PASS: season preview, admin binding, stale/reused plans, queue, duplicate number, read-only providers, scoped writes, locks, Chinese fallback and image preservation.");
    }
}
