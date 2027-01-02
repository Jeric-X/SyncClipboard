using SyncClipboard.Core.Models.UserConfigs;

namespace SyncClipboard.Core.ViewModels;

public class PageDefinition(string name, string title, string? fontIcon = null)
{
    public object? NavigationParameter { get; init; }
    public string Name { get; set; } = name;
    public string Title { get; set; } = title;
    public string? FontIcon { get; set; } = fontIcon ?? "\uE115";

    public static readonly PageDefinition SyncSetting = new("SyncSetting", I18n.Strings.Syncing, "\uEBD3");
    public static readonly PageDefinition ServerConfig = new("ServerConfig", I18n.Strings.Server, "\uE753");
    public static readonly PageDefinition CliboardAssistant = new("CliboardAssistant", I18n.Strings.Assistant, "\uF406");
    public static readonly PageDefinition HistorySetting = new("HistorySetting", I18n.Strings.ClipboardHistory, "\uE1D3");
    public static readonly PageDefinition ServiceStatus = new("ServiceStatus", I18n.Strings.Status, "\uE9D2");
    public static readonly PageDefinition SystemSetting = new("SystemSetting", I18n.Strings.SystemSettings, "\uE115");
    public static readonly PageDefinition AdvancedSetting = new("AdvancedSetting", I18n.Strings.Advanced);
    public static readonly PageDefinition About = new("About", I18n.Strings.About, "\uE946");
    public static readonly PageDefinition Diagnose = new("Diagnose", I18n.Strings.Diagnose, "\uE9D9");
    public static readonly PageDefinition License = new("License", I18n.Strings.License);
    public static readonly PageDefinition NextCloudLogIn = new("NextCloudLogIn", I18n.Strings.UseNextcloud);
    public static readonly PageDefinition AddAccount = new("AddAccount", I18n.Strings.AddAccount);
    public static readonly PageDefinition DefaultAddAccount = new("AccountConfigEdit", I18n.Strings.EditAccountConfig);
    public static readonly PageDefinition EncryptionSettings = new("EncryptionSettings", I18n.Strings.EndToEndEncryption);
    public static readonly PageDefinition NetworkAccountSwitch = new("NetworkAccountSwitch", I18n.Strings.AutoSwitchAccount);
    public static readonly PageDefinition CurrentNetworkStatus = new("CurrentNetworkStatus", I18n.Strings.CurrentNetworkStatus);
    public static readonly PageDefinition FileSyncFilterSetting =
        new("SyncFilterSetting", I18n.Strings.FileSyncFilter) { NavigationParameter = FileFilterConfig.ConfigKey };
    public static readonly PageDefinition TextSyncFilterSetting =
        new("SyncFilterSetting", I18n.Strings.TextSyncFilter) { NavigationParameter = TextFilterConfig.ConfigKey };
    public static readonly PageDefinition ClipboardOwnerFilterSetting = new("ClipboardOwnerFilterSetting", I18n.Strings.ClipboardOwnerFilter);
    public static readonly PageDefinition SyncContentControl = new("SyncContentControl", I18n.Strings.SyncContentControl);
    public static readonly PageDefinition Hotkey = new("Hotkey", I18n.Strings.Hotkeys, "\uE144");
    public static readonly PageDefinition HotkeyBlacklist = new("HotkeyBlacklist", "全局快捷键例外程序");
    public static readonly PageDefinition ClipboardAcquisitionRules = new("ClipboardAcquisitionRules", I18n.Strings.ClipboardAcquisitionRules);

    public override bool Equals(object? obj)
    {
        if (obj == null)
            return false;
        if (obj is not PageDefinition pageObj)
            return false;

        return this.Name == pageObj.Name;
    }

    public override int GetHashCode()
    {
        return Name.GetHashCode();
    }
}
