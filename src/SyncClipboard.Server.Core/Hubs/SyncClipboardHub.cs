using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using SyncClipboard.Server.Core.CredentialChecker;
using SyncClipboard.Server.Core.Log;
using SyncClipboard.Server.Core.Models;
using System.Security.Claims;

namespace SyncClipboard.Server.Core.Hubs;

public interface ISyncClipboardClient
{
    Task RemoteProfileChanged(ProfileDto profile);
    Task RemoteHistoryChanged(HistoryRecordDto historyRecordDto);
    Task EncryptionChanged();
    Task EncryptedProfileChanged(ProfileDto profile);
    Task EncryptedHistoryChanged(HistoryRecordDto historyRecordDto);
}

[SkipRequestLogging]
[Authorize]
[AllowLegacySyncBeforePasswordChange]
public class SyncClipboardHub(ICredentialChecker checker) : Hub<ISyncClipboardClient>
{
    public override Task OnConnectedAsync()
    {
        if (checker is DatabaseCredentialChecker credentials)
        {
            var versionId = Context.User?.FindFirstValue(WebAuthentication.CredentialVersionClaim);
            var revoked = credentials.GetCredentialRevocation(Context.UserIdentifier, versionId);
            var registration = revoked.Register(Context.Abort);
            Context.ConnectionAborted.Register(registration.Dispose);
        }
        return base.OnConnectedAsync();
    }
}
