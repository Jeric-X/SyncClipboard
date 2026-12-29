using SharpHook.Data;
using SyncClipboard.Shared.Attributes;

namespace SyncClipboard.Core.Models.UserConfigs;

[ConfigKey(ConfigKey, ConfigStorage.SyncClipboard)]
public record ProgramConfig
{
    public const string ConfigKey = "Program";

    public bool DeleteTempFilesOnStartUp { get; set; } = true;
    public uint TempFileRemainDays { get; set; } = 1;
    public uint LogRemainDays { get; set; } = 8;
    public bool CheckUpdateOnStartUp { get; set; } = true;
    public bool CheckUpdateForBeta { get; set; } = false;
    public bool AutoDownloadUpdate { get; set; } = false;
    public string Language { get; set; } = "";
    public string Font { get; set; } = "";
    public bool HideWindowOnStartup { get; set; } = false;
    public bool StartUpAsAdministrator { get; set; } = false;
    public bool DiagnoseMode { get; set; } = false;
    public bool LogClipboardContent { get; set; } = false;
    public bool DiagnosePageAutoRefresh { get; set; } = false;
    public LinuxMode LinuxInputMode { get; set; } = LinuxMode.AutoXRecord;
    public string Theme { get; set; } = "";
}
