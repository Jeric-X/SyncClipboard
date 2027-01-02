using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using SyncClipboard.Server.Core.Exceptions;
using SyncClipboard.Server.Core.Hubs;
using SyncClipboard.Server.Core.Log;
using SyncClipboard.Server.Core.Models;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.AspNetCore.Authorization;
using SyncClipboard.Server.Core.Services.History;
using SyncClipboard.Server.Core.Services;
using SyncClipboard.Server.Core.Swagger;
using SyncClipboard.Shared.Utilities;

namespace SyncClipboard.Server.Core.Controllers;

[ApiController]
[Authorize]
[AllowLegacySyncBeforePasswordChange]
[Tags(ApiTags.Clipboard)]
public class SyncClipboardController(
    IHubContext<SyncClipboardHub, ISyncClipboardClient> _hubContext,
    CurrentClipboardStore _clipboard,
    PendingUploadStore _uploads,
    HistoryService _historyService) : ControllerBase
{
    private static bool InvalidFileName(string name)
    {
        return name is "" or "." or ".." || name.Contains('\\') || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
            || (OperatingSystem.IsWindows() && (name.EndsWith('.') || name.EndsWith(' ')));
    }

    [SkipRequestLogging]
    [Tags(ApiTags.Server)]
    [HttpGet("api/time")]
    public DateTimeOffset GetServerTime()
    {
        return DateTimeOffset.Now;
    }

    [Tags(ApiTags.Server)]
    [HttpGet("api/version")]
    public IActionResult GetVersion()
    {
        return Ok(SyncClipboardProperty.AppVersion);
    }

    [Tags(ApiTags.Server)]
    [HttpGet("api/capabilities")]
    public ActionResult<ServerCapabilitiesDto> GetCapabilities()
    {
        return Ok(new ServerCapabilitiesDto { HistorySync = true, HistoryTags = true, HistoryTitle = true });
    }

    [SkipRequestLogging]
    [AcceptVerbs("PROPFIND")]
    [Route("")]
    [ApiExplorerSettings(IgnoreApi = true)]
    public IActionResult PropfindRoot()
    {
        return Ok();
    }

    [SkipRequestLogging]
    [AcceptVerbs("PROPFIND", "MKCOL")]
    [Route("file")]
    [ApiExplorerSettings(IgnoreApi = true)]
    public IActionResult FileFolderEnsure()
    {
        _uploads.EnsureFolder(User.GetUserId());
        return Ok();
    }

    [SkipRequestLogging]
    [HttpDelete("file")]
    public IActionResult DeleteFileFolder(CancellationToken token)
    {
        _uploads.CleanExpired(User.GetUserId(), token);
        return Ok();
    }

    [SkipRequestLogging]
    [HttpHead("file/{fileName}")]
    [HttpGet("file/{fileName}")]
    public async Task<IActionResult> GetFileFromFolder(string fileName, CancellationToken token)
    {
        if (InvalidFileName(fileName))
        {
            return BadRequest();
        }

        try
        {
            var path = await _historyService.GetRecentTransferFile(User.GetUserId(), fileName, token);
            return await GetFileInternal(path, token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return BadRequest(ex.Message);
        }
    }

    [SkipRequestLogging]
    [HttpPut("file/{fileName}")]
    public async Task<IActionResult> PutFileToFolder(string fileName, CancellationToken token)
    {
        if (InvalidFileName(fileName))
        {
            return BadRequest();
        }

        try
        {
            await _uploads.UploadAsync(User.GetUserId(), fileName, Request.Body, token, _historyService.UploadUsage);
            return Ok();
        }
        catch (HistoryQuotaException ex)
        {
            return ex.ToResult();
        }
    }

    [SkipRequestLogging]
    [HttpGet("SyncClipboard.json")]
    public async Task<ActionResult<ProfileDto>> GetSyncProfile(CancellationToken token)
    {
        return Ok(await _clipboard.ReadAsync(User.GetUserId(), token));
    }

    [SkipRequestLogging]
    [HttpPut("SyncClipboard.json")]
    public async Task<IActionResult> PutSyncProfile([FromBody] ProfileDto dto, CancellationToken token)
    {
        try
        {
            dto = NormalizeProfile(dto);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(ex.Message);
        }

        var userId = User.GetUserId();
        using var update = await _clipboard.LockUpdateAsync(userId, token);
        var profile = await TryReuseProfileAsync(userId, dto, token);
        if (profile is null)
        {
            if (dto.HasData && (dto.DataName is null || InvalidFileName(dto.DataName)))
                return BadRequest("Invalid transfer data name.");

            profile = Profile.Create(dto with { TransferDataHash = null });
            var error = await AddToHistoryAsync(dto, profile, token);
            if (error is not null)
                return error;
        }

        await SaveAndNotifyCurrentProfile(profile, token);
        return Ok();
    }

    private static ProfileDto NormalizeProfile(ProfileDto? dto)
    {
        if (dto is null)
            throw new ArgumentException("dto cannot be null");

        var transferHash = Utility.NormalizeSHA256(dto.TransferDataHash);
        if (!dto.HasData && transferHash is not null)
            throw new ArgumentException("TransferDataHash cannot be set when HasData is false");

        return dto with
        {
            Hash = dto.Hash?.ToUpperInvariant() ?? string.Empty,
            TransferDataHash = transferHash
        };
    }

    private async Task<Profile?> TryReuseProfileAsync(string userId, ProfileDto dto, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(dto.Hash))
            return null;

        var profile = await _historyService.GetExistingProfileAsync(userId, dto.Type, dto.Hash, token);
        if (profile is not null && dto is { HasData: true, DataName: { } name, TransferDataHash: { } hash }
            && !InvalidFileName(name))
            _uploads.DiscardDuplicate(userId, name, hash, token);

        return profile;
    }

    private async Task<IActionResult?> AddToHistoryAsync(ProfileDto dto, Profile profile, CancellationToken token)
    {
        var userId = User.GetUserId();
        PendingUploadStore.Lease? upload = null;
        if (dto.HasData)
        {
            try
            {
                upload = _uploads.Acquire(userId, dto.DataName!, dto.TransferDataHash, token);
            }
            catch (InvalidOperationException ex)
            {
                return Conflict(ex.Message);
            }

            if (upload is null)
                return NotFound("Transfer data file not found");
        }
        else if (!await profile.IsLocalDataValid(false, token))
        {
            return BadRequest("Inline data does not match the profile hash.");
        }

        using (upload)
        {
            if (upload is not null && !await upload.VerifyAsync(token))
                return BadRequest("Uploaded file failed integrity verification.");

            try
            {
                await _historyService.AddProfile(userId, profile, token, upload?.File);
            }
            catch (HistoryQuotaException ex)
            {
                return ex.ToResult();
            }
            catch (HistoryTransferDataException ex)
            {
                return BadRequest(ex.Message);
            }
        }

        return null;
    }

    private async Task SaveAndNotifyCurrentProfile(Profile profile, CancellationToken token)
    {
        var profileDto = await profile.ToProfileDto(token);
        await _clipboard.SaveAsync(User.GetUserId(), profileDto, token);

        await _hubContext.Clients.User(User.GetUserId()).RemoteProfileChanged(profileDto);
    }

    private async Task<IActionResult> GetFileInternal(string? path, CancellationToken token)
    {
        if (string.IsNullOrEmpty(path) || !System.IO.File.Exists(path))
        {
            return NotFound();
        }
        new FileExtensionContentTypeProvider().TryGetContentType(path, out string? contentType);
        var bytes = await System.IO.File.ReadAllBytesAsync(path, token);
        return File(bytes, contentType ?? "application/octet-stream");
    }
}
