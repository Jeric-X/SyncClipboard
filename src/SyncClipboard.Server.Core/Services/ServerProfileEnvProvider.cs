using SyncClipboard.Server.Core.Services.History;

namespace SyncClipboard.Server.Core.Services;

public class ServerEnvProvider(IWebHostEnvironment env) : IProfileEnv
{
    public string GetHistoryPersistentDir() => this.GetUserHistoryDir(HistoryService.HARD_CODED_USER_ID);

    public string GetPersistentDir() => Path.Combine(GetDataRootPath(), "users");

    public string GetDataRootPath()
    {
        return Path.Combine(env.ContentRootPath, "server");
    }

    public string GetDbDir()
    {
        return Path.Combine(GetDataRootPath(), "data");
    }
}