using System.Runtime.CompilerServices;
using TickForge.Core.Domain;

namespace TickForge.Core.Engine;

/// <summary>
/// Lock-free fixed-size ring buffer for Time &amp; Sales prints with optimistic SeqLock snapshot reads.
/// </summary>
public sealed class TapeRingBuffer
{
    public const int Capacity = 256;
    private readonly TapePrint[] _ring = new TapePrint[Capacity];
    private long _totalWritten;
    private int _seqVersion;

    public void Clear()
    {
        int v = _seqVersion;
        Volatile.Write(ref _seqVersion, v + 1);
        Array.Clear(_ring);
        _totalWritten = 0;
        Volatile.Write(ref _seqVersion, v + 2);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Push(in TapePrint print)
    {
        int v = _seqVersion;
        Volatile.Write(ref _seqVersion, v + 1);
        long idx = _totalWritten;
        _ring[idx & (Capacity - 1)] = print;
        _totalWritten = idx + 1;
        Volatile.Write(ref _seqVersion, v + 2);
    }

    /// <summary>
    /// Copies the newest prints (most recent at index 0) into <paramref name="dest"/>.
    /// </summary>
    public int CopyLatest(Span<TapePrint> dest)
    {
        if (dest.IsEmpty) return 0;

        for (int attempt = 0; attempt < 256; attempt++)
        {
            int v1 = Volatile.Read(ref _seqVersion);
            if ((v1 & 1) != 0)
            {
                if (attempt > 16) Thread.Yield(); else Thread.SpinWait(4);
                continue;
            }

            long total = _totalWritten;
            int count = (int)Math.Min(dest.Length, Math.Min(total, Capacity));
            for (int i = 0; i < count; i++)
            {
                long pos = total - 1 - i;
                dest[i] = _ring[pos & (Capacity - 1)];
            }

            Thread.MemoryBarrier();
            if (Volatile.Read(ref _seqVersion) == v1)
                return count;
            if (attempt > 16) Thread.Yield();
        }

        return 0;
    }
}

/// <summary>
/// Thread-safe bounded ring buffer for connection, risk, and execution diagnostics.
/// </summary>
public sealed class EventLogBuffer
{
    private const int Capacity = 200;
    private readonly object _lock = new();
    private readonly Queue<string> _entries = new(Capacity);

    public void Add(string message)
    {
        string line = $"[{DateTimeOffset.UtcNow:HH:mm:ss}] {message}";
        lock (_lock)
        {
            if (_entries.Count >= Capacity)
                _entries.Dequeue();
            _entries.Enqueue(line);
        }
    }

    public void CopyLatest(List<string> dest)
    {
        dest.Clear();
        lock (_lock)
        {
            foreach (string entry in _entries)
                dest.Add(entry);
        }
        dest.Reverse();
    }
}
