namespace Sunder.Agent.Execution.Common;

/// <summary>A bounded tail of a command's output in the order the target observed it.</summary>
internal sealed class CommandOutputWindow
{
    private readonly char[] _buffer;
    private readonly object _gate = new();
    private long _end;
    private volatile bool _started;
    private bool _complete;
    private TaskCompletionSource? _changed;

    internal CommandOutputWindow(int capacity)
    {
        if (capacity is < 2 or > ProcessExecutionLimits.MaximumOutputLength)
            throw new ArgumentOutOfRangeException(nameof(capacity));
        _buffer = new char[capacity];
    }

    // A command may be silent, or may still be waiting for the workspace writer.
    internal bool HasStarted => _started;
    internal void MarkStarted() => _started = true;

    internal void Append(ReadOnlySpan<char> text)
    {
        if (text.IsEmpty) return;
        lock (_gate)
        {
            if (_complete) return;
            var next = checked(_end + text.Length);
            var retained = text.Length > _buffer.Length ? text[^_buffer.Length..] : text;
            var index = (int)((next - retained.Length) % _buffer.Length);
            var contiguous = Math.Min(retained.Length, _buffer.Length - index);
            retained[..contiguous].CopyTo(_buffer.AsSpan(index));
            retained[contiguous..].CopyTo(_buffer);
            _end = next;
            _changed?.TrySetResult();
            _changed = null;
        }
    }

    internal void Complete()
    {
        lock (_gate)
        {
            _complete = true;
            _changed?.TrySetResult();
            _changed = null;
        }
    }

    internal Task WaitForOutputAsync(long offset, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (offset < 0 || offset > _end) throw new ArgumentOutOfRangeException(nameof(offset));
            if (offset < _end || _complete) return Task.CompletedTask;
            _changed ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
            return _changed.Task.WaitAsync(cancellationToken);
        }
    }

    // Absolute UTF-16 offsets stay valid as the ring wraps. Returning the actual
    // start lets a reconnecting reader distinguish dropped output from a gapless read.
    internal CommandOutputPage Read(long offset, int maximumCharacters)
    {
        if (maximumCharacters < 2) throw new ArgumentOutOfRangeException(nameof(maximumCharacters));
        lock (_gate)
        {
            if (offset < 0 || offset > _end) throw new ArgumentOutOfRangeException(nameof(offset));
            var start = Math.Max(offset, _end - _buffer.Length);
            if (start < _end && char.IsLowSurrogate(_buffer[(int)(start % _buffer.Length)])) start++;
            var count = (int)Math.Min(maximumCharacters, _end - start);
            if (count > 0 && char.IsHighSurrogate(_buffer[(int)((start + count - 1) % _buffer.Length)])) count--;
            var index = (int)(start % _buffer.Length);
            var contiguous = Math.Min(count, _buffer.Length - index);
            var text = string.Concat(_buffer.AsSpan(index, contiguous), _buffer.AsSpan(0, count - contiguous));
            return new(start, start + count, _end, text, _complete);
        }
    }
}

internal sealed record CommandOutputPage(long StartOffset, long NextOffset, long EndOffset, string Text, bool IsComplete = false);
