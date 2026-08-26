namespace TorrentBot.Adapters.Telegram.Verbosity;

public sealed class ProgressThrottler : IDisposable
{
    private readonly TimeSpan _minInterval;
    private DateTimeOffset _lastEdit = DateTimeOffset.MinValue;
    private string? _pendingText;
    private Func<string, CancellationToken, Task>? _editAction;
    private CancellationTokenSource? _cts;
    private Task? _flushTask;
    private Task _sendTail = Task.CompletedTask;
    private readonly object _gate = new();

    public ProgressThrottler(TimeSpan? minInterval = null)
    {
        _minInterval = minInterval ?? TimeSpan.FromSeconds(1);
    }

    public void Configure(Func<string, CancellationToken, Task> editAction, CancellationToken ct)
    {
        lock (_gate)
        {
            _editAction = editAction;
            _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        }
    }

    public void Submit(string text, bool immediate = false)
    {
        lock (_gate)
        {
            _pendingText = text;

            if (immediate || _lastEdit == DateTimeOffset.MinValue)
            {
                FlushInternal();
                return;
            }

            var elapsed = DateTimeOffset.UtcNow - _lastEdit;
            if (elapsed >= _minInterval)
            {
                FlushInternal();
                return;
            }

            _flushTask ??= ScheduleFlushAsync(elapsed);
        }
    }

    public async Task FlushAsync()
    {
        Task? task;
        lock (_gate)
        {
            task = _flushTask;
        }
        if (task is not null)
        {
            await task.ConfigureAwait(false);
        }

        FlushInternal();

        Task sendTail;
        lock (_gate)
        {
            sendTail = _sendTail;
        }
        await sendTail.ConfigureAwait(false);
    }

    private Task ScheduleFlushAsync(TimeSpan delay)
    {
        var remaining = _minInterval - delay;
        if (remaining < TimeSpan.FromMilliseconds(50))
        {
            remaining = TimeSpan.FromMilliseconds(50);
        }

        return Task.Run(async () =>
        {
            try
            {
                await Task.Delay(remaining, _cts?.Token ?? CancellationToken.None).ConfigureAwait(false);
                FlushInternal();
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                lock (_gate)
                {
                    _flushTask = null;
                }
            }
        });
    }

    private void FlushInternal()
    {
        string? text;
        Func<string, CancellationToken, Task>? action;
        CancellationToken ct;
        lock (_gate)
        {
            text = _pendingText;
            _pendingText = null;
            action = _editAction;
            ct = _cts?.Token ?? CancellationToken.None;
            if (text is null || action is null) return;
            _lastEdit = DateTimeOffset.UtcNow;
        }

        lock (_gate)
        {
            _sendTail = _sendTail.ContinueWith(
                _ => SendEditAsync(action, text, ct),
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default).Unwrap();
        }
    }

    private static async Task SendEditAsync(
        Func<string, CancellationToken, Task> action,
        string text,
        CancellationToken ct)
    {
        try
        {
            await action(text, ct).ConfigureAwait(false);
        }
        catch
        {
            // Progress output must never fail the command itself.
        }
    }

    public void Dispose()
    {
        _cts?.Cancel();
        _cts?.Dispose();
    }
}
