using System;
using System.Linq;
using System.Threading.Tasks;
using Jellyfin.Plugin.ExcelPlaylists.Services;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Playlists;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.ExcelPlaylists.Api;

/// <summary>
/// Manual trigger endpoints for playlist generation, plus read-only
/// helpers used by the sidebar configuration page (1.0.13).
/// </summary>
[ApiController]
[Authorize]
[Route("ExcelPlaylists")]
public class ExcelPlaylistController : ControllerBase
{
    private readonly IExcelPlaylistService _service;
    private readonly IUserManager _userManager;
    private readonly IPlaylistManager _playlistManager;
    private readonly ILibraryManager _libraryManager;

    public ExcelPlaylistController(
        IExcelPlaylistService service,
        IUserManager userManager,
        IPlaylistManager playlistManager,
        ILibraryManager libraryManager)
    {
        _service = service;
        _userManager = userManager;
        _playlistManager = playlistManager;
        _libraryManager = libraryManager;
    }

    /// <summary>
    /// Runs the Excel -> playlist sync immediately.
    /// </summary>
    [HttpPost("Sync")]
    public Task<SyncResultDto> Sync()
    {
        return _service.RunAsync();
    }

    /// <summary>
    /// Lists the server's users so the configuration page can offer a
    /// target-user dropdown.
    /// </summary>
    [HttpGet("Users")]
    public object GetUsers()
    {
        var users = _userManager.GetUsers()
            .Select(u => new
            {
                name = u.Username,
                id = u.Id.ToString("N")
            })
            .OrderBy(u => u.name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new { users };
    }

    /// <summary>
    /// Lists the playlists a user has, with item counts, so the configuration
    /// page can show what the plugin has created.
    /// </summary>
    [HttpGet("Playlists")]
    public object GetPlaylists([FromQuery] string? userName)
    {
        var target = string.IsNullOrWhiteSpace(userName)
            ? _userManager.GetFirstUser()
            : _userManager.GetUserByName(userName.Trim());

        if (target is null)
        {
            return new { userName = userName ?? string.Empty, playlists = Array.Empty<object>() };
        }

        var playlists = _playlistManager.GetPlaylists(target.Id)
            .Select(p => new
            {
                name = p.Name,
                id = p.Id.ToString("N"),
                items = p.LinkedChildren?.Count() ?? 0
            })
            .OrderBy(p => p.name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new { userName = target.Username, playlists };
    }

    /// <summary>
    /// Deletes a playlist by id so stale/test playlists can be removed from the
    /// configuration page. Only items that are actually playlists are deletable.
    /// </summary>
    [HttpPost("Playlists/{id}/Delete")]
    public IActionResult DeletePlaylist(string id)
    {
        if (!Guid.TryParse(id, out var playlistId))
        {
            return NotFound();
        }

        var item = _libraryManager.GetItemById(playlistId);
        if (item is null)
        {
            return NotFound();
        }

        if (item is not Playlist)
        {
            return BadRequest(new { error = "The item is not a playlist; refusing to delete it." });
        }

        _libraryManager.DeleteItem(item, new DeleteOptions
        {
            DeleteFileLocation = false,
            DeleteFromExternalProvider = false
        });

        return Ok(new { deleted = id });
    }

    /// <summary>
    /// Lightweight probe endpoint used to verify the plugin routes are registered.
    /// </summary>
    [HttpGet("Test")]
    public object Test()
    {
        return new
        {
            status = "ok",
            plugin = "Excel Playlists",
            version = typeof(Plugin).Assembly.GetName().Version?.ToString()
        };
    }
}