using System.Net.Http.Headers;
using System.Text;

namespace SyncClipboard.Core.Utilities.Web;

internal static class BasicAuthentication
{
    public static AuthenticationHeaderValue CreateHeader(string userName, string password)
    {
        var bytes = Encoding.UTF8.GetBytes($"{userName}:{password}");
        return new AuthenticationHeaderValue("Basic", Convert.ToBase64String(bytes));
    }
}
