namespace SyncClipboard.Server.Core.Attributes;

// Probes need the current mode before the client knows which header to send.
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
internal sealed class SyncRequestAttribute(bool requireMode = true) : Attribute
{
    public bool RequireMode => requireMode;
}
