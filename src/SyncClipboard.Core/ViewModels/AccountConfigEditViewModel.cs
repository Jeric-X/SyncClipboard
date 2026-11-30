using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SyncClipboard.Core.Attributes;
using SyncClipboard.Core.Commons;
using SyncClipboard.Core.I18n;
using SyncClipboard.Core.Interfaces;
using SyncClipboard.Core.Models.UserConfigs;
using SyncClipboard.Core.RemoteServer;
using SyncClipboard.Core.RemoteServer.Adapter;
using System.Collections.ObjectModel;
using System.Reflection;

namespace SyncClipboard.Core.ViewModels;

public partial class AccountConfigEditViewModel(
    AccountManager accountManager,
    RemoteClipboardServerFactory serverFactory,
    ConfigManager configManager,
    MainViewModel mainViewModel,
    ILogger logger) : ObservableObject
{
    private readonly AccountManager _accountManager = accountManager;
    private readonly RemoteClipboardServerFactory _serverFactory = serverFactory;
    private readonly ConfigManager _configManager = configManager;
    private readonly MainViewModel _mainViewModel = mainViewModel;
    private CancellationTokenSource? _testCancellationTokenSource;

    [ObservableProperty]
    private string accountType = "";

    [ObservableProperty]
    private string accountId = "";

    [ObservableProperty]
    private bool isLoading = false;

    [ObservableProperty]
    private bool? testResult = null; // null=未测试, true=成功, false=失败

    [ObservableProperty]
    private string? errorMessage;

    [ObservableProperty]
    private bool hasError = false;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasWarning))]
    private string? warningMessage;

    public bool HasWarning => !string.IsNullOrEmpty(WarningMessage);

    public bool ShowTestResult => TestResult.HasValue;
    public bool IsTestSuccess => TestResult == true;
    public bool IsTestFailure => TestResult == false;
    public bool IsTestPending => TestResult == null;
    public bool CanCancelTest => IsLoading && _testCancellationTokenSource != null;

    public ObservableCollection<PropertyInputViewModel> Properties { get; } = [];

    public void LoadProperties(AccountConfig accountConfig)
    {
        ResetTestState();
        AccountType = accountConfig.AccountType;
        AccountId = accountConfig.AccountId;
        Properties.Clear();

        if (string.IsNullOrEmpty(accountConfig.AccountType))
        {
            return;
        }

        var registeredType = _accountManager.GetRegisteredType(accountConfig.AccountType);
        if (registeredType == null)
        {
            return;
        }

        var sourceConfig = GetSourceConfig(accountConfig, registeredType);
        foreach (var property in GetEditableProperties(registeredType))
        {
            Properties.Add(CreatePropertyInput(property, sourceConfig));
        }

        ConfigureCustomName(sourceConfig);
    }

    private void ResetTestState()
    {
        TestResult = null;
        ErrorMessage = null;
        HasError = false;
        WarningMessage = null;
        NotifyTestResultPropertiesChanged();
    }

    private static IEnumerable<PropertyInfo> GetEditableProperties(Type registeredType)
    {
        var supportedTypes = new[] {
            typeof(string), typeof(int), typeof(uint), typeof(double), typeof(decimal), typeof(float), typeof(long), typeof(ulong), typeof(short), typeof(ushort), typeof(bool),
            typeof(int?), typeof(uint?), typeof(double?), typeof(decimal?), typeof(float?), typeof(long?), typeof(ulong?), typeof(short?), typeof(ushort?), typeof(bool?)
        };

        return registeredType.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(property => property.CanRead && property.CanWrite && supportedTypes.Contains(property.PropertyType));
    }

    private object? GetSourceConfig(AccountConfig accountConfig, Type registeredType)
    {
        if (!string.IsNullOrEmpty(accountConfig.AccountId))
        {
            var existingConfig = _accountManager.GetConfig(accountConfig.AccountType, accountConfig.AccountId);
            if (existingConfig is not null)
            {
                return existingConfig;
            }
        }

        try
        {
            return Activator.CreateInstance(registeredType);
        }
        catch
        {
            return null;
        }
    }

    private static PropertyInputViewModel CreatePropertyInput(PropertyInfo property, object? sourceConfig)
    {
        var displayAttribute = property.GetCustomAttribute<PropertyDisplayAttribute>();
        var propertyInput = new PropertyInputViewModel
        {
            PropertyName = property.Name,
            DisplayName = GetDisplayName(property, displayAttribute),
            PropertyType = property.PropertyType,
            InputType = GetPropertyInputType(property, displayAttribute),
            Description = GetDescriptionText(displayAttribute),
        };

        SetPropertyInputValue(property, propertyInput, sourceConfig);
        return propertyInput;
    }

    private static void SetPropertyInputValue(PropertyInfo property, PropertyInputViewModel propertyInput, object? sourceConfig)
    {
        if (sourceConfig is null)
        {
            return;
        }

        try
        {
            var value = property.GetValue(sourceConfig);
            if (value is not null)
            {
                propertyInput.SetTypedValue(value);
            }
        }
        catch
        {
        }
    }

    private void ConfigureCustomName(object? sourceConfig)
    {
        var customNameProp = Properties.FirstOrDefault(p => p.PropertyName == nameof(IAdapterConfig.CustomName));
        if (customNameProp != null && sourceConfig is IAdapterConfig)
        {
            customNameProp.DisplayName = TryGetLocalizedString(nameof(IAdapterConfig.CustomName)) ?? nameof(IAdapterConfig.CustomName);
            customNameProp.Description = TryGetLocalizedString("CustomNameDescription");
            UpdateCustomNameWatermark();

            // Subscribe to all other properties' changes to update watermark in real-time
            foreach (var prop in Properties)
            {
                if (prop.PropertyName != nameof(IAdapterConfig.CustomName))
                {
                    prop.PropertyChanged += (_, _) => UpdateCustomNameWatermark();
                }
            }
        }
    }

    private void UpdateCustomNameWatermark()
    {
        var customNameProp = Properties.FirstOrDefault(p => p.PropertyName == nameof(IAdapterConfig.CustomName));
        if (customNameProp == null)
            return;

        var configInstance = CreateConfigInstance();
        if (configInstance is IAdapterConfig adapterConfig)
        {
            customNameProp.Watermark = adapterConfig.NameSuggestion;
        }
    }

    private static string GetDisplayName(PropertyInfo property, PropertyDisplayAttribute? displayAttribute)
    {
        if (displayAttribute != null && !string.IsNullOrEmpty(displayAttribute.DisplayName))
        {
            var localizedName = TryGetLocalizedString(displayAttribute.DisplayName);
            return !string.IsNullOrEmpty(localizedName) ? localizedName : displayAttribute.DisplayName;
        }

        return property.Name;
    }

    private static string? GetDescriptionText(PropertyDisplayAttribute? displayAttribute)
    {
        if (displayAttribute?.Description != null)
        {
            var localizedDescription = TryGetLocalizedString(displayAttribute.Description);
            return !string.IsNullOrEmpty(localizedDescription) ? localizedDescription : displayAttribute.Description;
        }
        return null;
    }

    private static string? TryGetLocalizedString(string key)
    {
        try
        {
            var result = Strings.ResourceManager.GetString(key);
            if (!string.IsNullOrEmpty(result))
            {
                return result;
            }
        }
        catch { }
        return null;
    }

    private static PropertyInputType GetPropertyInputType(PropertyInfo property, PropertyDisplayAttribute? displayAttribute)
    {
        var baseType = Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType;

        if (baseType == typeof(bool))
            return PropertyInputType.Boolean;

        if (baseType == typeof(int) || baseType == typeof(uint) || baseType == typeof(long) || baseType == typeof(ulong) || baseType == typeof(short) || baseType == typeof(ushort))
            return PropertyInputType.Integer;

        if (baseType == typeof(double) || baseType == typeof(decimal) || baseType == typeof(float))
            return PropertyInputType.Decimal;

        if (displayAttribute?.IsPassword == true)
            return PropertyInputType.Password;

        return PropertyInputType.Text;
    }

    private void NotifyTestResultPropertiesChanged()
    {
        OnPropertyChanged(nameof(ShowTestResult));
        OnPropertyChanged(nameof(IsTestSuccess));
        OnPropertyChanged(nameof(IsTestFailure));
        OnPropertyChanged(nameof(IsTestPending));
        OnPropertyChanged(nameof(CanCancelTest));
    }

    private object? CreateConfigInstance()
    {
        var configType = _accountManager.GetRegisteredType(AccountType);
        if (configType == null)
        {
            return null;
        }

        var configInstance = Activator.CreateInstance(configType);
        if (configInstance == null)
        {
            return null;
        }

        foreach (var property in Properties)
        {
            try
            {
                var propertyInfo = configType.GetProperty(property.PropertyName);
                if (propertyInfo != null && propertyInfo.CanWrite)
                {
                    var value = property.GetTypedValue();
                    propertyInfo.SetValue(configInstance, value);
                }
            }
            catch
            {
                return null;
            }
        }

        return configInstance;
    }

    private bool ValidateProperties()
    {
        bool isValid = true;
        foreach (var property in Properties)
        {
            if (!property.IsValid)
            {
                property.ErrorMessage = Strings.PleaseEnterValidValue;
                isValid = false;
            }
            else
            {
                property.ErrorMessage = null;
            }
        }

        if (!isValid)
        {
            ErrorMessage = Strings.CheckAndCorrectErrors;
            HasError = true;
        }

        return isValid;
    }

    [RelayCommand]
    private async Task TestConnection()
    {
        // 如果已经在测试中，先取消之前的测试
        _testCancellationTokenSource?.Cancel();
        _testCancellationTokenSource?.Dispose();

        _testCancellationTokenSource = new CancellationTokenSource();
        var cancellationToken = _testCancellationTokenSource.Token;

        IsLoading = true;
        TestResult = null;
        ErrorMessage = null;
        HasError = false;
        WarningMessage = null;

        NotifyTestResultPropertiesChanged();

        // 验证属性有效性
        if (!ValidateProperties())
        {
            IsLoading = false;
            TestResult = false;
            NotifyTestResultPropertiesChanged();
            return;
        }

        try
        {
            var adapter = _serverFactory.CreateAdapter(AccountType)
                ?? throw new InvalidOperationException(Strings.NoAdapterFound);
            using var disposableAdapter = adapter as IDisposable;
            var configInstance = CreateConfigInstance() ?? throw new InvalidOperationException(Strings.CannotCreateConfigInstance);
            var syncConfig = _configManager.GetConfig<SyncConfig>();
            adapter.SetConfig(configInstance, syncConfig);
            adapter.SetProxy(ProxyManager.CurrentProxy);
            WarningMessage = await adapter.TestConfigurationAsync(cancellationToken);
            TestResult = true;
        }
        catch (OperationCanceledException)
        {
            TestResult = false;
            ErrorMessage = Strings.TestCancelled;
            HasError = true;
        }
        catch (Exception ex)
        {
            logger.Write(nameof(TestConnection), ex.ToString());
            TestResult = false;
            ErrorMessage = ex is InvalidOperationException
                ? ex.Message
                : string.Format(Strings.TestConnectionError, ex.Message);
            HasError = true;
        }
        finally
        {
            _testCancellationTokenSource?.Dispose();
            _testCancellationTokenSource = null;
            IsLoading = false;
            NotifyTestResultPropertiesChanged();
        }
    }

    [RelayCommand]
    private void CancelTest()
    {
        _testCancellationTokenSource?.Cancel();
    }

    [RelayCommand]
    private void Confirm()
    {
        // 清除之前的错误信息
        ErrorMessage = null;
        HasError = false;
        WarningMessage = null;

        // 验证所有属性的格式正确性
        if (!ValidateProperties())
        {
            return; // 验证失败，不继续执行
        }

        try
        {
            var configInstance = CreateConfigInstance() ?? throw new InvalidOperationException(Strings.CannotCreateConfigInstance);
            _accountManager.SetConfig(AccountId, AccountType, configInstance);
            _mainViewModel.NavigateToLastLevel();
        }
        catch (Exception ex)
        {
            // 显示错误信息
            ErrorMessage = string.Format(Strings.SaveConfigFailed, ex.Message);
            HasError = true;
        }
    }

    public Dictionary<string, object?> GetPropertyValues()
    {
        var values = new Dictionary<string, object?>();
        foreach (var property in Properties)
        {
            values[property.PropertyName] = property.GetTypedValue();
        }
        return values;
    }
}
