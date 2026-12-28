using System.Net;

namespace SyncClipboard.Server.Core.CredentialChecker;

public static class AuthenticationSource
{
    public static IPAddress? GetIpAddress(HttpContext context)
    {
        var address = context.Connection.RemoteIpAddress;
        return address?.IsIPv4MappedToIPv6 == true ? address.MapToIPv4() : address;
    }
}
