using System.Collections;

namespace Line.Framework.Types;

/// <summary>按 <see cref="IIndexable.Index"/> 排序的线程安全索引集合。</summary>
public class IndexList<T> : IEnumerable<T>
    where T : class, IIndexable
{
    private readonly Lock _lock = new();
    private readonly List<T> _items = new();

    public T this[int i]
    {
        get
        {
            lock (_lock)
            {
                int index = NormalizeIndex(i);
                return _items[index];
            }
        }
        set
        {
            if (value == null)
                throw new ArgumentNullException(nameof(value));
            lock (_lock)
            {
                int index = NormalizeIndex(i);
                T oldItem = _items[index];

                if (oldItem.Index == value.Index)
                {
                    _items[index] = value;
                }
                else
                {
                    _items.RemoveAt(index);
                    int insertIndex = _items.BinarySearch(value, _comparer);
                    if (insertIndex >= 0)
                        _items[insertIndex] = value;
                    else
                        _items.Insert(~insertIndex, value);
                }
            }
        }
    }

    public int Add(T value)
    {
        if (value == null)
            throw new ArgumentNullException(nameof(value));
        lock (_lock)
        {
            int index = _items.BinarySearch(value, _comparer);
            if (index >= 0)
                return index;

            int insertIndex = ~index;
            _items.Insert(insertIndex, value);
            return insertIndex;
        }
    }

    public int Count
    {
        get
        {
            lock (_lock)
                return _items.Count;
        }
    }

    private int NormalizeIndex(int i)
    {
        if (i >= 0 && i < _items.Count)
            return i;
        if (i < 0)
        {
            int idx = _items.Count + i;
            if (idx >= 0 && idx < _items.Count)
                return idx;
        }
        throw new IndexOutOfRangeException(
            $"Index {i} is out of range. Valid range: [{-_items.Count}, {_items.Count - 1}]"
        );
    }

    private static readonly ItemComparer _comparer = new();

    private sealed class ItemComparer : IComparer<T>
    {
        public int Compare(T x, T y) => x.Index.CompareTo(y.Index);
    }

    public void Remove(int i)
    {
        lock (_lock)
        {
            if (i < 0)
                i = _items.Count + i;
            _items.RemoveAt(i);
        }
    }

    public void Remove(T value)
    {
        lock (_lock)
            _items.Remove(value);
    }

    public void Clear()
    {
        lock (_lock)
            _items.Clear();
    }

    public bool Contains(T value)
    {
        if (value == null)
            return false;
        lock (_lock)
            return _items.BinarySearch(value, _comparer) >= 0;
    }

    public int IndexOf(T value)
    {
        if (value == null)
            return -1;
        lock (_lock)
            return _items.BinarySearch(value, _comparer);
    }

    public IEnumerator<T> GetEnumerator()
    {
        T[] snapshot;
        lock (_lock)
            snapshot = _items.ToArray();
        return ((IEnumerable<T>)snapshot).GetEnumerator();
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
