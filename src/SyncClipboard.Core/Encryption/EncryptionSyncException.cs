using SyncClipboard.Core.I18n;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;

namespace SyncClipboard.Core.Encryption;

internal sealed class LocalKeyException(bool saving, Exception inner) : IOException("Local key operation failed.", inner)
{
    internal bool Saving => saving;
}

// A connection can be healthy while the account needs local action.
internal sealed class EncryptionSyncException(EncryptionStatus status, bool storage)
    : InvalidOperationException(DescribeBlock(status, storage))
{
    internal static string DescribeBlock(EncryptionStatus status, bool storage) => status switch
    {
        EncryptionStatus.Setup when storage => Strings.EncryptionStoragePaused,
        EncryptionStatus.Setup => Strings.EncryptionSetupPaused,
        EncryptionStatus.ModeMismatch when storage => Strings.EncryptionStorageMismatch,
        EncryptionStatus.ModeMismatch => Strings.EncryptionModeMismatchPaused,
        EncryptionStatus.Locked => Strings.EncryptionLockedPaused,
        EncryptionStatus.WaitingForKeychain => EncryptionKeyStoreText.Waiting,
        _ => Strings.EncryptionError
    };

    internal static string DescribeAction(Exception error, bool storage, string fallback) => error switch
    {
        LocalKeyException { Saving: true } => EncryptionKeyStoreText.RememberFailed,
        LocalKeyException => Strings.EncryptionKeyCleanupFailed,
        _ when Classify(error) == EncryptionIssue.AccessDenied => Strings.EncryptionAuthError,
        CryptographicException or InvalidDataException or FormatException when storage => Strings.EncryptionStorageVerificationFailed,
        CryptographicException => Strings.EncryptionInvalidPassword,
        _ => fallback
    };

    internal static EncryptionIssue Classify(Exception ex) => ex switch
    {
        HttpRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden }
            or Amazon.S3.AmazonS3Exception { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden }
            => EncryptionIssue.AccessDenied,
        InvalidDataException or JsonException => EncryptionIssue.InvalidConfig,
        _ => EncryptionIssue.Unavailable
    };

    internal static string DescribeFailure(EncryptionIssue issue) => issue switch
    {
        EncryptionIssue.AccessDenied => Strings.EncryptionAuthError,
        EncryptionIssue.InvalidConfig => Strings.EncryptionConfigError,
        _ => Strings.EncryptionError
    };
}

internal static class EncryptionKeyStoreText
{
    public static string Waiting => OperatingSystem.IsMacOS() ? Strings.EncryptionKeychainWaiting
        : OperatingSystem.IsLinux() ? Strings.EncryptionKeyringWaiting : Strings.EncryptionLocalKeyAccess;

    public static string Hint => OperatingSystem.IsMacOS() ? Strings.EncryptionKeychainHint
        : OperatingSystem.IsLinux() ? Strings.EncryptionKeyringHint : Strings.EncryptionLocalKeyHint;

    public static string Remember => OperatingSystem.IsMacOS() ? Strings.EncryptionKeychainRemember
        : OperatingSystem.IsLinux() ? Strings.EncryptionKeyringRemember : Strings.EncryptionWindowsRemember;

    public static string Remembered => OperatingSystem.IsMacOS() ? Strings.EncryptionKeychainRemembered
        : OperatingSystem.IsLinux() ? Strings.EncryptionKeyringRemembered : Strings.EncryptionWindowsRemembered;

    public static string RememberFailed => OperatingSystem.IsMacOS() ? Strings.EncryptionKeychainRememberFailed
        : OperatingSystem.IsLinux() ? Strings.EncryptionKeyringRememberFailed : Strings.EncryptionWindowsRememberFailed;
}
