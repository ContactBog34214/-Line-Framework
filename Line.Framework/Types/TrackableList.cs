using System.Collections;
using System.Collections.Generic;

namespace Line.Framework.Types;

/// <summary>带脏标记的线程安全列表。</summary>
public class TrackableList<T> : IEnumerable<T>
{
    private readonly Lock _lock = new();
    private readonly List<T> _list;
    private bool _dirty;

    public bool IsDirty
    {
        get
        {
            lock (_lock)
                return _dirty;
        }
        private set
        {
            lock (_lock)
                _dirty = value;
        }
    }

    public void Add(T item)
    {
        lock (_lock)
        {
            _list.Add(item);
            _dirty = true;
        }
    }

    public void AddRange(IEnumerable<T> items)
    {
        // 先物化输入：若 items 是另一个 TrackableList（甚至互相对 AddRange），
        // 不能在持有目标锁时去枚举对方的锁。
        List<T> copy = items is null ? [] : new List<T>(items);
        lock (_lock)
        {
            _list.AddRange(copy);
            _dirty = true;
        }
    }

    public bool Remove(T item)
    {
        lock (_lock)
        {
            if (_list.Remove(item))
            {
                _dirty = true;
                return true;
            }
            return false;
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _list.Clear();
            _dirty = true;
        }
    }

    public T this[int index]
    {
        get
        {
            lock (_lock)
                return _list[index];
        }
        set
        {
            lock (_lock)
            {
                _list[index] = value;
                _dirty = true;
            }
        }
    }

    /// <summary>获取内部只读快照（线程安全）。</summary>
    public IReadOnlyList<T> AsReadOnly()
    {
        lock (_lock)
            return _list.ToArray();
    }

    public void ResetDirty()
    {
        lock (_lock)
            _dirty = false;
    }

    public IEnumerator<T> GetEnumerator()
    {
        T[] snapshot;
        lock (_lock)
            snapshot = _list.ToArray();
        return ((IEnumerable<T>)snapshot).GetEnumerator();
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public int Count
    {
        get
        {
            lock (_lock)
                return _list.Count;
        }
    }

    public static implicit operator List<T>(TrackableList<T> values)
    {
        lock (values._lock)
            return [.. values._list];
    }

    public static implicit operator TrackableList<T>(List<T> values)
    {
        TrackableList<T> r = new(values);
        r.IsDirty = false;
        return r;
    }

    public TrackableList(List<T> values = null)
    {
        _list = values ?? new();
        _dirty = false;
    }
}
