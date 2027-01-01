using System.Diagnostics.CodeAnalysis;
using SyncClipboard.Shared.Models;
using SyncClipboard.Shared.Profiles.Models;
using SyncClipboard.Shared.Utilities;

namespace SyncClipboard.Shared.Profiles;

public sealed class InvalidAttachmentNameException(PathTooLongException? cause = null) : ArgumentException(
    cause is null ? "The attachment name is not valid on this device." : "The attachment path is too long for this device.", cause);

public abstract class Profile
{
    protected string? Hash;
    protected long? Size;
    protected readonly SemaphoreSlim _hashInitLock = new(1, 1);
    public string? TransferDataHash { get; protected set; }

    public abstract ProfileType Type { get; }
    public abstract string DisplayText { get; }
    public abstract string ShortDisplayText { get; }
    public abstract Task<bool> IsLocalDataValid(bool quick, CancellationToken token);

    /// <summary>
    /// 检查本地数据或传输文件是否至少有一份完整可用；不保证数据已完成本地化。
    /// quick 为 true 时仅检查数据是否存在，不验证内容完整性。
    /// </summary>
    public abstract Task<bool> IsDataComplete(bool quick, CancellationToken token);

    public abstract Task<ProfileDto> ToProfileDto(CancellationToken token);
    protected abstract Task ComputeHash(CancellationToken token);
    protected abstract Task ComputeSize(CancellationToken token);
    public bool HasKnownSize => Size is not null;

    public async ValueTask<long> GetSize(CancellationToken token)
    {
        if (Size is not null)
        {
            return Size.Value;
        }

        await _hashInitLock.WaitAsync(token);
        try
        {
            if (Size is not null)
            {
                return Size.Value;
            }

            await ComputeSize(token);
            return Size ?? 0;
        }
        finally
        {
            _hashInitLock.Release();
        }
    }

    public async ValueTask<string> GetHash(CancellationToken token)
    {
        if (Hash is not null)
        {
            return Hash;
        }

        await _hashInitLock.WaitAsync(token);
        try
        {
            if (Hash is not null)
            {
                return Hash;
            }

            await ComputeHash(token);
            return Hash ?? string.Empty;
        }
        finally
        {
            _hashInitLock.Release();
        }
    }
    public abstract Task<ProfilePersistentInfo> Persist(string persistentDir, CancellationToken token);
    /// <summary>
    /// 准备可供本地使用的数据；不验证内容完整性，所需验证由调用方负责。
    /// </summary>
    public abstract Task<ProfileLocalInfo> Localize(string localDir, CancellationToken token);

    /// <summary>
    /// 验证并尝试准备完整的本地数据；没有可用数据时返回 false，默认保留原路径信息。
    /// </summary>
    /// <param name="clearInvalidLocalPaths">失败后是否清空无效的本地路径，供后续下载替换数据；不删除磁盘文件。</param>
    public abstract Task<bool> TryLocalize(
        string localDir, bool clearInvalidLocalPaths = false, CancellationToken token = default);
    public abstract void CopyTo(Profile target);

    public abstract bool HasTransferData { get; }
    /// <summary>
    /// 验证并准备传输文件，返回文件路径及对应的 SHA-256；无需传输文件时返回 null。
    /// </summary>
    public abstract Task<FileHashInfo?> PrepareTransferData(string persistentDir, CancellationToken token);
    public abstract Task SetTransferData(string path, bool verify, CancellationToken token);

    /// <summary>
    /// 绑定调用方已核对 SHA-256 的文件；verify 仅控制 Profile 语义验证。
    /// </summary>
    public abstract Task SetTransferData(FileHashInfo file, bool verify, CancellationToken token);

    public async Task SetAndMoveTransferData(string persistentDir, string path, CancellationToken token)
    {
        await SetTransferData(path, true, token);
        MoveTransferData(persistentDir);
    }

    /// <summary>
    /// 验证 Profile 语义并移动调用方已核对 SHA-256 的文件。
    /// </summary>
    public async Task SetAndMoveTransferData(string persistentDir, FileHashInfo file, CancellationToken token)
    {
        await SetTransferData(file, true, token);
        MoveTransferData(persistentDir);
    }

    /// <summary>
    /// 将 SetTransferData 已验证的文件移入持久化目录。
    /// </summary>
    public abstract void MoveTransferData(string persistentDir);

    /// <summary>
    /// 仅根据现有元数据计算接收传输文件的保存路径，不验证数据或创建目录。
    /// 不支持传输文件时返回 null。
    /// </summary>
    /// <exception cref="InvalidAttachmentNameException">附件名称不适用于当前设备。</exception>
    public abstract string? GetTransferDataSavePath(string persistentDir);

    // A valid name on the sending device may be unusable on this file system.
    // Keep the original name for history and identity until the file is needed.
    protected string GetTransferPath(string persistentDir, string name)
    {
        if (string.IsNullOrEmpty(name) || name is "." or ".." || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            (OperatingSystem.IsWindows() && IsReservedWindowsName(name)))
            throw new InvalidAttachmentNameException();
        return Path.Combine(QueryGetWorkingDir(persistentDir, Type, Hash ?? string.Empty), name);
    }

    private static bool IsReservedWindowsName(string name)
    {
        if (name.EndsWith('.') || name.EndsWith(' '))
            return true;

        // Windows resolves device names even with an extension or spaces before the first dot.
        var stem = name.Split('.', 2)[0].TrimEnd(' ').ToUpperInvariant();
        return stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
            (stem.Length == 4 && stem[..3] is "COM" or "LPT" && "123456789¹²³".Contains(stem[3]));
    }

    public async Task<string> GetProfileId(CancellationToken token)
    {
        return GetProfileId(Type, await GetHash(token));
    }

    public static string GetProfileId(ProfileType type, string hash)
    {
        return $"{type}-{hash}";
    }

    public static bool ParseProfileId(string profileId, out ProfileType type, [NotNullWhen(true)] out string? hash)
    {
        var parts = profileId.Split('-', 2);
        if (parts.Length != 2)
        {
            type = ProfileType.None;
            hash = null;
            return false;
        }

        if (!Enum.TryParse(parts[0], out type))
        {
            type = ProfileType.None;
            hash = null;
            return false;
        }

        hash = parts[1];
        return true;
    }

    public static async Task<bool> Same(Profile? lhs, Profile? rhs, CancellationToken token)
    {
        if (ReferenceEquals(lhs, rhs))
        {
            return true;
        }
        if (lhs is null)
        {
            return rhs is null;
        }
        if (rhs is null)
        {
            return false;
        }
        if (lhs.GetType() != rhs.GetType())
        {
            return false;
        }

        var lHash = await lhs.GetHash(token);
        var rHash = await rhs.GetHash(token);
        return string.Equals(lHash, rHash, StringComparison.OrdinalIgnoreCase);
    }

    public override bool Equals(object? obj)
    {
        throw new NotSupportedException("Use Profile.Same to compare two profiles.");
    }

    public override int GetHashCode()
    {
        throw new NotImplementedException();
    }

    public string CreateWorkingDir(string persistentDir, string hash)
    {
        return CreateWorkingDir(persistentDir, Type, hash);
    }

    public static string CreateWorkingDir(string persistentDir, ProfileType type, string hash)
    {
        var profileDir = QueryGetWorkingDir(persistentDir, type, hash);
        if (!Directory.Exists(profileDir))
            Directory.CreateDirectory(profileDir);
        return profileDir;
    }

    public static string QueryGetWorkingDir(string persistentDir, ProfileType type, string hash)
    {
        return Path.Combine(persistentDir, GetWorkingDirName(type, hash));
    }

    public static string GetWorkingDirName(ProfileType type, string hash)
    {
        if (hash.Contains(Path.DirectorySeparatorChar) || hash.Contains(Path.AltDirectorySeparatorChar))
        {
            throw new ArgumentException("Hash contains invalid path characters.", nameof(hash));
        }

        return $"{type}_{hash}";
    }

    [return: NotNullIfNotNull(nameof(fullPath))]
    protected static string? GetPersistentPath(string workingDir, string? fullPath)
    {
        if (fullPath is null)
        {
            return null;
        }

        var relativePath = Path.GetRelativePath(workingDir, fullPath);

        // 如果相对路径以..开头，说明fullPath不在workingDir的子目录中，返回完整路径
        if (relativePath.StartsWith(".."))
        {
            return fullPath;
        }

        return relativePath;
    }

    [return: NotNullIfNotNull(nameof(persistentPath))]
    public static string? GetFullPath(string workingDir, string? persistentPath)
    {
        if (persistentPath is null)
        {
            return null;
        }

        if (Path.IsPathRooted(persistentPath))
        {
            return persistentPath;
        }
        return Path.Combine(workingDir, persistentPath);
    }

    [return: NotNullIfNotNull(nameof(persistentPath))]
    public static string? GetFullPath(string persistentDir, ProfileType type, string hash, string? persistentPath)
    {
        var workingDir = QueryGetWorkingDir(persistentDir, type, hash);
        return GetFullPath(workingDir, persistentPath);
    }

    public static Profile Create(string persistentDir, ProfilePersistentInfo persistentEntity)
    {
        var workingDir = QueryGetWorkingDir(persistentDir, persistentEntity.Type, persistentEntity.Hash);
        var entity = persistentEntity with
        {
            TransferDataFile = GetFullPath(workingDir, persistentEntity.TransferDataFile),
            FilePaths = persistentEntity.FilePaths.Select(path => GetFullPath(workingDir, path)).ToArray(),
        };

        return persistentEntity.Type switch
        {
            ProfileType.Text => new TextProfile(entity),
            ProfileType.File => new FileProfile(entity),
            ProfileType.Image => new ImageProfile(entity),
            ProfileType.Group => new GroupProfile(entity),
            _ => throw new NotSupportedException($"Unsupported profile type from Persistent: {entity.Type}"),
        };
    }

    public static Profile Create(ProfileDto dto)
    {
        return dto.Type switch
        {
            ProfileType.Text => new TextProfile(dto),
            ProfileType.File => dto.DataName is not null && ImageTool.FileIsImage(dto.DataName)
                ? new ImageProfile(dto)
                : new FileProfile(dto),
            ProfileType.Image => new ImageProfile(dto),
            ProfileType.Group => new GroupProfile(dto),
            _ => throw new NotSupportedException($"Unsupported profile type from ProfileDto: {dto.Type}"),
        };
    }
}
