namespace Mmo.Shared.Rpc;

/// <summary>每批一个实例。客户端时间为 Stopwatch ticks，服务端耗时由回执独立记录。</summary>
public class PushProgress
{
    private TaskCompletionSource _written;
    public void EnableWriteSignal() => _written = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task WriteFinished => _written.Task;
    public void FinishWrite() => _written?.TrySetResult();

    public int Lane { get; init; }
    public bool WriteAttempted { get; set; }
    public long Started, Encoded, BeforeLock, Acquired, Written, Read, Decoded, Resumed;
}
