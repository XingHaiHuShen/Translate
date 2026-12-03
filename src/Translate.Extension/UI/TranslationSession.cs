namespace Translate.Extension;

internal sealed record UiState(string Text, UiTarget? Target, bool Busy = false, UiTranslation? Result = null, string Message = "");

/// <summary>One source/target pair and its current reply, shared by the Home row and its full-text page.</summary>
internal sealed class TranslationSession(ITranslateUiRuntime runtime, string text, UiTarget? target)
{
    private readonly object _gate = new();
    private UiState _state = new(text, target);
    private CancellationTokenSource? _active;

    public UiState Read() { lock (_gate) return _state; }
    public event Action? Changed;

    public void Begin(int debounceMs = 0, UiEngine? selectedEngine = null)
    {
        CancellationTokenSource source;
        UiState start;
        lock (_gate)
        {
            if (_state.Busy || _state.Target is null || string.IsNullOrWhiteSpace(_state.Text)) return;
            _active = source = new CancellationTokenSource();
            _state = start = _state with { Busy = true, Message = "" };
        }
        try { Changed?.Invoke(); }
        finally { _ = RunAsync(start, source, debounceMs, selectedEngine); }
    }

    public void Cancel()
    {
        CancellationTokenSource? source;
        lock (_gate)
        {
            if (_active is null) return;
            source = _active;
            _active = null;
            _state = _state with { Busy = false, Message = "已取消本次翻译。" };
        }
        try { source.Cancel(); }
        catch (ObjectDisposedException) { /* A completed operation already released the token. */ }
        Changed?.Invoke();
    }

    private async Task RunAsync(UiState initial, CancellationTokenSource source, int delay, UiEngine? selectedEngine)
    {
        UiTranslation? result = null;
        string error = "";
        try
        {
            // Never run HTTP setup or credential access on an SDK callback thread.
            await Task.Yield();
            if (delay > 0) await Task.Delay(delay, source.Token).ConfigureAwait(false);
            source.Token.ThrowIfCancellationRequested();
            result = await runtime.TranslateAsync(initial.Text, initial.Target!.Value, selectedEngine, source.Token).ConfigureAwait(false);
            if (!result.Success) error = result.Error;
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested) { }
        catch (Exception) { error = "翻译失败。请检查引擎配置后重试。"; }
        finally
        {
            bool current;
            lock (_gate)
            {
                current = ReferenceEquals(_active, source);
                if (current)
                {
                    _active = null;
                    _state = _state with { Busy = false,
                        Result = result is { Success: true } ? result : _state.Result,
                        Message = result is { Success: true } ? "" : string.IsNullOrWhiteSpace(error) ? "未收到可用译文。" : error };
                }
            }
            source.Dispose();
            if (current) Changed?.Invoke();
        }
    }
}
