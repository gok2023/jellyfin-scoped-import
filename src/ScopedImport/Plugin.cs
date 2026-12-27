using System.Net;
using MediaBrowser.Common.Api;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace ScopedImport;

public sealed class Plugin(IApplicationPaths paths, IXmlSerializer serializer)
    : BasePlugin<BasePluginConfiguration>(paths, serializer), IHasWebPages
{
    public override string Name => "Scoped Import";
    public override Guid Id => new("347d2c09-78a1-4697-9c3d-e23566122144");
    public override string Description => "按路径追加缺失电影和剧集，或确认后仅重刮已入库的一季。";
    public IEnumerable<PluginPageInfo> GetPages() => [new() { Name = "ScopedImport", DisplayName = "定向入库",
        EmbeddedResourcePath = "ScopedImport.import.html", EnableInMainMenu = true, MenuSection = "server", MenuIcon = "add_to_queue" }];
}

public sealed record ImportRequest(string Path, Guid? LibraryId = null, bool? FetchTmdb = null, bool? FetchMetadata = null)
{
    public bool ShouldFetchMetadata => FetchMetadata ?? FetchTmdb ?? true;
}

[ApiController, Route("ScopedImport"), Authorize(Policy = Policies.RequiresElevation)]
public sealed class Controller(Importer importer, ILibraryManager library, IItemRepository repository
#if JELLYFIN12
    , IItemPersistenceService persistence
#endif
    ) : ControllerBase
{
    private bool Ready => repository is RepositoryGuard
#if JELLYFIN12
        && persistence is RepositoryGuard
#endif
        ;
    [AllowAnonymous, HttpGet("App")]
    public IActionResult App() => File(typeof(Plugin).Assembly.GetManifestResourceStream("ScopedImport.app.html")!, "text/html; charset=utf-8");

    [HttpGet("Libraries")]
    public IActionResult Libraries() => Ok(new { Ready,
        Version = "0.2.0.4", Libraries = library.GetVirtualFolders().Select(x => new { x.ItemId, x.Name, x.Locations, x.CollectionType }) });

    [HttpPost("PickFolder"), ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public Task<IActionResult> PickFolder([FromBody] FolderPickRequest request, CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows())
            return Task.FromResult<IActionResult>(StatusCode(503, new { Message = "当前服务器无法打开 Windows 文件夹选择窗口，请手动粘贴路径。" }));
        return PickFolderCore(request, cancellationToken, WindowsFolderDialog.Show);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    internal async Task<IActionResult> PickFolderCore(FolderPickRequest request, CancellationToken cancellationToken,
        Func<string, CancellationToken, string[]?> show)
    {
        var connection = HttpContext.Connection;
        var remote = connection.RemoteIpAddress;
        if (remote?.IsIPv4MappedToIPv6 == true) remote = remote.MapToIPv4();
        var local = connection.LocalIpAddress;
        if (local?.IsIPv4MappedToIPv6 == true) local = local.MapToIPv4();
        if (remote is null || (!IPAddress.IsLoopback(remote) && !remote.Equals(local)))
            return StatusCode(403, new { Message = "请在 Jellyfin 所在电脑打开此页面，或手动粘贴路径。" });

        var folder = library.GetVirtualFolders().FirstOrDefault(entry =>
            Guid.TryParse(entry.ItemId, out var id) && id == request.LibraryId
            && entry.CollectionType?.ToString().ToLowerInvariant() is "movies" or "tvshows");
        if (folder is null || request.LocationIndex < 0 || request.LocationIndex >= folder.Locations.Length)
            return BadRequest(new { Message = "媒体库目录已变更，请刷新页面后重试。" });
        return Ok(await FolderPicker.Pick(folder.Locations[request.LocationIndex], request.PreferredPath, cancellationToken,
            show));
    }

    [HttpPost("Import")]
    public IActionResult Import([FromBody] ImportRequest request)
    {
        if (!Ready) return StatusCode(503, new { Message = "只追加保护未启用；请使用与当前 Jellyfin 版本匹配的构建及原版仓储服务。" });
        try { return Accepted(importer.Start(request)); }
        catch (InvalidOperationException ex) { return Conflict(new { Message = ex.Message }); }
    }

    // Only an authenticated Jellyfin administrator may confirm their own short-lived preview.
    private Guid Administrator => Guid.TryParse(User.FindFirst("Jellyfin-UserId")?.Value, out var user) ? user : Guid.Empty;

    [HttpPost("Season/Preview"), ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public IActionResult PreviewSeason([FromBody] SeasonRequest request, CancellationToken cancellationToken)
    {
        if (!Ready) return StatusCode(503, new { Message = "仓储保护未启用，无法重刮。" });
        if (Administrator == Guid.Empty) return Forbid();
        try { return Ok(importer.PreviewSeason(request, Administrator, cancellationToken)); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ArgumentException or UnauthorizedAccessException)
        { return BadRequest(new { Message = ex.Message }); }
    }

    [HttpPost("Season/Refresh"), ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public IActionResult RefreshSeason([FromBody] SeasonConfirmation confirmation)
    {
        if (!Ready) return StatusCode(503, new { Message = "仓储保护未启用，无法重刮。" });
        if (Administrator == Guid.Empty) return Forbid();
        try { return Accepted(importer.RefreshSeason(confirmation.PreviewId, Administrator)); }
        catch (InvalidOperationException ex) { return Conflict(new { Message = ex.Message }); }
    }

    [HttpGet("Operations/{id:guid}"), ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public IActionResult Status(Guid id) => importer.Status(id) is { } state ? Ok(state) : NotFound(new OperationNotFoundResponse("ScopedImport.OperationNotFound", id,
        "记录已失效，原操作结果无法从该记录确认。"));

    [HttpGet("Audit")]
    public IActionResult Audit() => Ok(RepositoryGuard.Audit());
}

public sealed record OperationNotFoundResponse(string Code, Guid OperationId, string Message);

public sealed record FolderPickRequest(Guid LibraryId, int LocationIndex, string? PreferredPath = null);
