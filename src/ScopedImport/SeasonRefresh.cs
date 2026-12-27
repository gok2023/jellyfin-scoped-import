using System.Collections.Concurrent;
using System.Diagnostics;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Entities;
using SeasonTarget = ScopedImport.RepositoryGuard.SeasonTarget;

namespace ScopedImport;

public sealed record SeasonRequest(string Path, Guid? LibraryId = null);
public sealed record SeasonConfirmation(Guid PreviewId);
public sealed record SeasonPreview(Guid PreviewId, string Library, string Series, Guid SeasonId, int Number, string Path,
    int Episodes, int Locked, int VirtualEpisodes, string? Language, string? Country, DateTime ExpiresUtc);

public sealed partial class Importer
{
    private sealed record SeasonPlan(SeasonPreview Preview, Guid LibraryId, SeasonTarget Series, SeasonTarget[] Targets);
    private readonly ConcurrentDictionary<Guid, SeasonPlan> previews = new();

    private static SeasonLink LinkToSeason(Season season) =>
        new(season.Id, season.IndexNumber is int n ? $"{season.SeriesName} 第 {n} 季" : season.Name);

    public SeasonPreview PreviewSeason(SeasonRequest request, Guid administrator, CancellationToken ct)
    {
        if (administrator == Guid.Empty) throw new InvalidOperationException("请使用管理员账户登录。");
        if (!gate.Wait(0)) throw new InvalidOperationException("已有任务正在处理，请等待完成。");
        try
        {
            var plan = InspectSeason(request, ct).Plan;
            previews[administrator] = plan;
            return plan.Preview;
        }
        finally { gate.Release(); }
    }

    public object RefreshSeason(Guid previewId, Guid administrator)
    {
        if (!previews.TryGetValue(administrator, out var plan) || plan.Preview.PreviewId != previewId
            || !previews.TryRemove(new KeyValuePair<Guid, SeasonPlan>(administrator, plan)) || plan.Preview.ExpiresUtc <= DateTime.UtcNow)
            throw new InvalidOperationException("预览已失效或已使用，请重新核对要重刮的季。");
        return Enqueue("SeasonRefresh", op => RunSeasonRefresh(plan, op));
    }

    private (SeasonPlan Plan, LibraryOptions Options) InspectSeason(SeasonRequest request, CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        using var readOnly = RepositoryGuard.ReadOnlyScope();
        var (path, folder, root, kind, physical) = ResolveTarget(new(request.Path, request.LibraryId));
        var seriesPath = Path.GetDirectoryName(path)!;
        if (kind != "tvshows" || !Directory.Exists(path) || !Same(Path.GetDirectoryName(seriesPath) ?? "", root)
            || library.FindByPath(seriesPath, true) is not Series series || series.ParentId != physical.Id || series.IsVirtualItem
            || !Same(series.Path, seriesPath) || library.FindByPath(path, true) is not Season season
            || season.IndexNumber is not int number || number < 0 || season.SeriesId != series.Id
            || season.ParentId != series.Id || season.IsVirtualItem || !Same(season.Path, path))
            throw new IOException("请选择电视剧或动漫库下已入库的单个季目录，例如“剧名\\Season 04”。");

        var parent = SeasonTarget.Of(VerifiedRow(series));
        var selected = SeasonTarget.Of(VerifiedRow(season));
        if (string.IsNullOrWhiteSpace(parent.Key) || selected.SeriesKey != parent.Key)
            throw new IOException("季与剧目的展示关联不一致，请先核实。");
        var sameNumber = repository.GetItemList(new InternalItemsQuery
        {
            ParentId = series.Id, IndexNumber = number, IncludeItemTypes = [BaseItemKind.Season],
            GroupByPresentationUniqueKey = false, Limit = 2
        });
        if (sameNumber.Count != 1 || sameNumber[0].Id != season.Id)
            throw new IOException("同一剧目下的季编号不唯一，无法安全重刮。");

        var rows = repository.GetItemList(new InternalItemsQuery
        {
            ParentId = season.Id, IncludeItemTypes = [BaseItemKind.Episode],
            GroupByPresentationUniqueKey = false, Limit = 10001
        });
        if (rows.Count > 10000) throw new IOException("季内条目数量超过上限。");
        var targets = new List<SeasonTarget> { selected };
        var numbers = new HashSet<int>();
        var virtualEpisodes = 0;
        foreach (var row in rows.OrderBy(i => i.IndexNumber).ThenBy(i => i.Id))
        {
            ct.ThrowIfCancellationRequested();
            if (watch.Elapsed > TimeSpan.FromSeconds(120)) throw new IOException("核对单季条目超时。");
            if (row is not Episode ep || ep.ParentId != season.Id || ep.SeasonId != season.Id || ep.SeriesId != series.Id
                || ep.ParentIndexNumber != number) throw new IOException("单集的季号或父级不一致，已停止。");
            if (ep.IsVirtualItem) { virtualEpisodes++; continue; }
            if (ep.IndexNumber is not int index || index < 0 || !numbers.Add(index)
                || ep.IndexNumberEnd is int end && end != index || ep.ExtraType.HasValue
                || ep.VideoType != VideoType.VideoFile || string.IsNullOrEmpty(ep.Path)
                || !Same(Path.GetDirectoryName(ep.Path) ?? "", path) || !Same(Full(ep.Path), ep.Path)
                || ep.Path[2..].Contains(':') || UnsupportedMedia(ep.Path) || !Emby.Naming.Video.VideoResolver.IsVideoFile(ep.Path, naming)
                || Check(ep.Path).HasFlag(FileAttributes.Directory))
                throw new IOException($"季内存在重号、无编号、跨集或路径异常的单集：{ep.Name}");
            var stored = (Episode)VerifiedRow(ep);
            if (stored.SeriesPresentationUniqueKey != parent.Key || stored.AdditionalParts.Length > 0
                || stored.LocalAlternateVersions.Length > 0 || stored.LinkedAlternateVersions.Length > 0
                || stored.PrimaryVersionId is not null)
                throw new IOException($"单集归组或展示关联不明确，已停止：{ep.Name}");
            targets.Add(SeasonTarget.Of(stored));
        }
        if (targets.Count == 1) throw new IOException("这一季没有已入库的实体单集，请先定向入库。");
        if (targets.All(t => t.Locked)) throw new IOException("本季及单集均已锁定，不会更改。");
        EnsureIdle(parent.Id, targets.Select(t => t.Id));
        var options = folder.LibraryOptions;
        var preview = new SeasonPreview(Guid.NewGuid(), folder.Name, series.Name, season.Id, number, path,
            targets.Count - 1, targets.Count(t => t.Locked), virtualEpisodes,
            FirstSetting(season.PreferredMetadataLanguage, series.PreferredMetadataLanguage, options.PreferredMetadataLanguage, configuration.Configuration.PreferredMetadataLanguage),
            FirstSetting(season.PreferredMetadataCountryCode, series.PreferredMetadataCountryCode, options.MetadataCountryCode, configuration.Configuration.MetadataCountryCode),
            DateTime.UtcNow.AddMinutes(5));
        return (new(preview, Guid.Parse(folder.ItemId), parent, targets.ToArray()), options);
    }

    private BaseItem VerifiedRow(BaseItem row)
    {
        var byPath = repository.GetItemList(new InternalItemsQuery { Path = row.Path, GroupByPresentationUniqueKey = false, Limit = 2 });
        if (row.Id == Guid.Empty || row.OwnerId != Guid.Empty || row.IsVirtualItem || byPath.Count != 1 || byPath[0].Id != row.Id
            || library.FindByPath(row.Path, null)?.Id != row.Id || library.GetItemById(row.Id) is not { } cached
            || repository.RetrieveItem(row.Id) is not { } stored || stored.Id != row.Id || stored.IsVirtualItem || cached.IsVirtualItem
            || RepositoryGuard.Identity.Of(row) != RepositoryGuard.Identity.Of(stored)
            || RepositoryGuard.Identity.Of(cached) != RepositoryGuard.Identity.Of(stored))
            throw new IOException("条目路径、归属或宿主与仓储身份不一致：" + row.Name);
        return stored;
    }

    private void EnsureIdle(Guid seriesId, IEnumerable<Guid> ids)
    {
        var queue = providers.GetRefreshQueue();
        if (ids.Append(seriesId).Any(id => queue.Contains(id) || providers.GetRefreshProgress(id).HasValue))
            throw new IOException("Jellyfin 正在刷新这部剧或所选季，请等待完成后重新预览。");
    }

    private BaseItem Current(SeasonTarget target)
    {
        if (repository.RetrieveItem(target.Id) is not { } stored || SeasonTarget.Of(stored) != target
            || library.GetItemById(target.Id) is not { } cached || cached.IsVirtualItem || cached.IsLocked != target.Locked
            || RepositoryGuard.Identity.Of(cached) != target.Identity)
            throw new RepositoryProtectionException("条目已变更或消失，停止重刮。请重新核对这一季。");
        return stored;
    }

    private async Task RunSeasonRefresh(SeasonPlan confirmed, Operation op)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(15));
        var ct = deadline.Token;
        State(op, "Planning", "正在复核已确认的季和单集");
        var (plan, options) = InspectSeason(new(confirmed.Preview.Path, confirmed.LibraryId), ct);
        if (plan.Series != confirmed.Series || !plan.Targets.SequenceEqual(confirmed.Targets)
            || plan.Preview.Language != confirmed.Preview.Language || plan.Preview.Country != confirmed.Preview.Country)
            throw new IOException("预览后目标或首选语言发生变化，请重新预览。");

        var season = plan.Targets[0];
        lock (op)
        {
            op.Total = plan.Targets.Length;
            op.Seasons.Add(new(season.Id, $"{plan.Preview.Series} 第 {plan.Preview.Number} 季"));
        }
        var incomplete = 0;
        foreach (var target in plan.Targets)
        {
            ct.ThrowIfCancellationRequested();
            EnsureIdle(plan.Series.Id, [season.Id, target.Id]);
            var label = target.Id == season.Id ? $"第 {plan.Preview.Number} 季" : $"第 {target.Identity.Number} 集";
            State(op, "Metadata", $"单季重刮 {op.Processed + 1}/{op.Total}，正在获取{label}的文字和图片");
            if (target.Locked)
            {
                lock (op) { op.Skipped.Add(target.Identity.Path!); op.Warnings.Add(label + "已锁定，保留原状。"); op.Processed++; }
                continue;
            }

            var item = Current(target);
            var parent = (Series)Current(plan.Series);
            var folder = (Season)Current(season);
            var language = FirstSetting(item.PreferredMetadataLanguage, plan.Preview.Language);
            var country = FirstSetting(item.PreferredMetadataCountryCode, plan.Preview.Country);
            var data = await LookupMetadata(item, parent, folder, options, language, country, op, ct);
            var art = await GetSeasonImages(item, options, language, op, ct);
            ct.ThrowIfCancellationRequested();
            Check(item.Path);
            EnsureIdle(plan.Series.Id, [season.Id, target.Id]);
            lock (RepositoryGuard.SaveGate)
            {
                // Only edit a fresh repository object. A provider never receives the save candidate.
                Current(plan.Series);
                var latestSeason = (Season)Current(season);
                var update = Current(target);
                if (ReferenceEquals(update, library.GetItemById(target.Id)) || ReferenceEquals(update, item))
                    throw new RepositoryProtectionException("仓储未提供独立条目，无法安全保存。");
                var fields = ApplySeasonMetadata(update, data, language);
                if (art.Count > 0)
                    update.ImageInfos = [.. update.ImageInfos.Where(old => !art.Any(a => a.Type == old.Type)), .. art];
                if (fields.Count != 0 || art.Count != 0)
                {
                    if (update is Episode ep && !string.IsNullOrWhiteSpace(latestSeason.Name)
                        && season != plan.Targets[0] && !update.LockedFields.Contains(MetadataField.Name))
                        ep.SeasonName = latestSeason.Name;
                    if (fields.Contains(nameof(BaseItem.OfficialRating))) update.OnMetadataChanged();
                    update.DateLastSaved = DateTime.UtcNow;
                    RepositoryGuard.SaveSeasonItem(target, update,
#if JELLYFIN12
                        persistence,
#else
                        repository,
#endif
                        ct);
                    lock (op) op.Updated.Add(new { update.Id, Type = update.GetType().Name, update.Name, Label = label,
                        Fields = fields, Images = art.Select(a => a.Type.ToString()).ToArray() });
                    library.RegisterItem(update);
                    if (target.Id == season.Id) season = SeasonTarget.Of(repository.RetrieveItem(season.Id)!);
                }
                else lock (op) op.Skipped.Add(target.Identity.Path!);
                if (fields.Count == 0 || art.Count == 0)
                {
                    incomplete++;
                    lock (op) op.Warnings.Add(label + (fields.Count == 0 ? "未取得可用文字，保留原文字。" : "")
                        + (art.Count == 0 ? "未取得可用图片，保留原图片。" : ""));
                }
                if (IsChinese(language) && (!HasChineseText(update.Name) || !HasChineseText(update.Overview)))
                    lock (op) op.Warnings.Add(label + "的标题或简介仍缺少中文，请检查提供器和翻译。");
                lock (op) op.Processed++;
            }
        }
        State(op, incomplete == 0 ? "Completed" : op.Updated.Count > 0 ? "Partial" : "Rejected",
            $"第 {plan.Preview.Number} 季重刮结束，已检查 {op.Processed} 项" + (incomplete == 0 ? "。" : $"，{incomplete} 项没有取得完整文字或图片，详见记录。"));
    }

    // Explicit allowlist: no item/parent identity, user data, people, streams, paths,
    // provider identifiers, sort overrides, or lock settings are obtained from a provider.
    internal static List<string> ApplySeasonMetadata(BaseItem item, BaseItem? data, string? language)
    {
        var fields = new List<string>();
        if (data is null || item.IsLocked || item is not (Season or Episode) || data.GetType() != item.GetType()) return fields;
        bool Localized(string? old, string? value) => !string.IsNullOrWhiteSpace(value)
            && (!IsChinese(language) || !HasChineseText(old) || HasChineseText(value));
        void Copy(string field, bool available, Action assign, MetadataField? locked = null)
        {
            if (!available || locked.HasValue && item.LockedFields.Contains(locked.Value)) return;
            assign();
            fields.Add(field);
        }
        Copy(nameof(item.Name), Localized(item.Name, data.Name), () => item.Name = data.Name, MetadataField.Name);
        Copy(nameof(item.Overview), Localized(item.Overview, data.Overview), () => item.Overview = data.Overview, MetadataField.Overview);
        Copy(nameof(item.Tagline), Localized(item.Tagline, data.Tagline), () => item.Tagline = data.Tagline);
        Copy(nameof(item.OriginalTitle), !string.IsNullOrWhiteSpace(data.OriginalTitle), () => item.OriginalTitle = data.OriginalTitle);
#if JELLYFIN12
        Copy(nameof(item.OriginalLanguage), !string.IsNullOrWhiteSpace(data.OriginalLanguage), () => item.OriginalLanguage = data.OriginalLanguage);
#endif
        Copy(nameof(item.HomePageUrl), !string.IsNullOrWhiteSpace(data.HomePageUrl), () => item.HomePageUrl = data.HomePageUrl);
        Copy(nameof(item.OfficialRating), !string.IsNullOrWhiteSpace(data.OfficialRating), () => item.OfficialRating = data.OfficialRating, MetadataField.OfficialRating);
        Copy(nameof(item.CommunityRating), data.CommunityRating.HasValue, () => item.CommunityRating = data.CommunityRating);
        Copy(nameof(item.CriticRating), data.CriticRating.HasValue, () => item.CriticRating = data.CriticRating);
        Copy(nameof(item.ProductionYear), data.ProductionYear.HasValue, () => item.ProductionYear = data.ProductionYear);
        Copy(nameof(item.PremiereDate), data.PremiereDate.HasValue, () => item.PremiereDate = data.PremiereDate);
        Copy(nameof(item.EndDate), data.EndDate.HasValue, () => item.EndDate = data.EndDate);
        Copy(nameof(item.Genres), data.Genres.Length > 0, () => item.Genres = data.Genres, MetadataField.Genres);
        Copy(nameof(item.Studios), data.Studios.Length > 0, () => item.Studios = data.Studios, MetadataField.Studios);
        Copy(nameof(item.Tags), data.Tags.Length > 0, () => item.Tags = data.Tags, MetadataField.Tags);
        Copy(nameof(item.ProductionLocations), data.ProductionLocations.Length > 0,
            () => item.ProductionLocations = data.ProductionLocations, MetadataField.ProductionLocations);
        return fields;
    }
}
