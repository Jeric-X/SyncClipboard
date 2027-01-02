namespace SyncClipboard.Core.Interfaces;

public enum PollStatus
{
    StoppedDueToNetworkIssues,
    Resumed,
    EncryptionRequired
}