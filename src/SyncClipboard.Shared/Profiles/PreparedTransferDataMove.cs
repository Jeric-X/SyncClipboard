namespace SyncClipboard.Shared.Profiles;

/// <summary>
/// 已完成验证的传输文件。调用 MoveTo 才写入历史目录，取消移动时释放临时解压目录。
/// </summary>
public sealed class PreparedTransferDataMove : IDisposable
{
    private Action<string>? _move;
    private Action? _discard;

    internal PreparedTransferDataMove(Action<string> move, Action? discard = null)
    {
        _move = move;
        _discard = discard;
    }

    public void MoveTo(string persistentDir)
    {
        ObjectDisposedException.ThrowIf(_move is null, this);
        _move(persistentDir);
        _move = null;
        _discard = null;
    }

    public void Dispose()
    {
        _move = null;
        _discard?.Invoke();
        _discard = null;
    }
}
