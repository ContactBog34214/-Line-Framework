using System.Collections;

namespace Line.Framework.Types;

/// <summary>
/// 长数组
/// </summary>
/// <typeparam name="数据类型"></typeparam>
public class LongArray<T> : IEnumerable<T>
{
    private const int PageSize = 1 << 20; // 每页 1,048,576 个元素（1M）
    private readonly List<T[]> _pages;
    private readonly Lock _lock = new();

    public IEnumerator<T> GetEnumerator()
    {
        // 按页读取，绝不分配与 Length 等长的连续副本：Length 可能超过单数组上限。
        for (long i = 0; i < Length; i++)
        {
            T value;
            lock (_lock)
                value = GetUnlocked(i);
            yield return value;
        }
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    /// <summary>
    /// 数组长度
    /// </summary>
    public long Length { get; }

    public LongArray(long length)
    {
        if (length < 0)
            throw new ArgumentOutOfRangeException(nameof(length));
        Length = length;
        long pageCount = (length + PageSize - 1) / PageSize;
        _pages = new List<T[]>((int)pageCount);
        for (long i = 0; i < pageCount; i++)
        {
            int size = (int)Math.Min(PageSize, length - i * PageSize);
            _pages.Add(new T[size]);
        }
    }

    private T GetUnlocked(long index)
    {
        if (index < 0 || index >= Length)
            throw new IndexOutOfRangeException();
        int pageIndex = (int)(index / PageSize);
        int offset = (int)(index % PageSize);
        return _pages[pageIndex][offset];
    }

    public T this[long index]
    {
        get
        {
            lock (_lock)
                return GetUnlocked(index);
        }
        set
        {
            lock (_lock)
            {
                if (index < 0 || index >= Length)
                    throw new IndexOutOfRangeException();
                int pageIndex = (int)(index / PageSize);
                int offset = (int)(index % PageSize);
                _pages[pageIndex][offset] = value;
            }
        }
    }
}
