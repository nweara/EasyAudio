namespace EasyEffectsWin.Dsp;

/// <summary>Simple growable FIFO of floats used by effects that introduce processing latency (RNNoise, SoundTouch).</summary>
internal sealed class FloatQueue
{
    private float[] _buffer = new float[4096];
    private int _head;
    private int _count;

    public int Count => _count;

    public void Clear()
    {
        _head = 0;
        _count = 0;
    }

    public void Append(ReadOnlySpan<float> data)
    {
        if (data.IsEmpty)
        {
            return;
        }

        EnsureCapacity(_count + data.Length);

        var tail = (_head + _count) % _buffer.Length;
        var first = Math.Min(data.Length, _buffer.Length - tail);
        data[..first].CopyTo(_buffer.AsSpan(tail));
        if (first < data.Length)
        {
            data[first..].CopyTo(_buffer.AsSpan(0));
        }

        _count += data.Length;
    }

    /// <summary>Copies up to destination.Length samples out of the queue in FIFO order. Returns the number copied.</summary>
    public int Pop(Span<float> destination)
    {
        var n = Math.Min(destination.Length, _count);
        if (n == 0)
        {
            return 0;
        }

        var first = Math.Min(n, _buffer.Length - _head);
        _buffer.AsSpan(_head, first).CopyTo(destination[..first]);
        if (first < n)
        {
            _buffer.AsSpan(0, n - first).CopyTo(destination[first..]);
        }

        _head = (_head + n) % _buffer.Length;
        _count -= n;
        return n;
    }

    private void EnsureCapacity(int needed)
    {
        if (needed <= _buffer.Length)
        {
            return;
        }

        var newSize = _buffer.Length;
        while (newSize < needed)
        {
            newSize *= 2;
        }

        var newBuffer = new float[newSize];
        var n = Pop(newBuffer.AsSpan(0, _count));
        _buffer = newBuffer;
        _head = 0;
        _count = n;
    }
}
