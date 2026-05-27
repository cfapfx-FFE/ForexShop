namespace ForexShop.Regime.Math;

/// <summary>
/// Fixed-capacity ring buffer of doubles. O(1) push, deterministic iteration in chronological
/// order (oldest first). Not thread-safe; RegimeService is single-threaded.
/// </summary>
public sealed class CircularBuffer
{
    private readonly double[] _buf;
    private int _head;       // next write slot
    private int _count;

    public int Capacity { get; }
    public int Count => _count;
    public bool IsFull => _count == Capacity;

    public CircularBuffer(int capacity)
    {
        if (capacity <= 0) throw new ArgumentOutOfRangeException(nameof(capacity));
        Capacity = capacity;
        _buf = new double[capacity];
    }

    public void Push(double value)
    {
        _buf[_head] = value;
        _head = (_head + 1) % Capacity;
        if (_count < Capacity) _count++;
    }

    /// <summary>Index 0 = oldest, Count-1 = newest.</summary>
    public double this[int i]
    {
        get
        {
            if ((uint)i >= (uint)_count) throw new IndexOutOfRangeException();
            var start = _count < Capacity ? 0 : _head;
            return _buf[(start + i) % Capacity];
        }
    }

    /// <summary>Copy contents into a fresh array, oldest first. Allocates.</summary>
    public double[] ToArrayOldestFirst()
    {
        var arr = new double[_count];
        for (int i = 0; i < _count; i++) arr[i] = this[i];
        return arr;
    }

    public void Reset() { _head = 0; _count = 0; }
}
