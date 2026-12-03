using System.Numerics;

namespace Line.Framework.Types;

public struct Coord2(Vector2 offset, Vector2 scale) : IEquatable<Coord2>
{
    /// <summary>
    /// 偏移值
    /// </summary>
    public Vector2 Offset { get; set; } = offset;

    /// <summary>
    /// 缩放
    /// </summary>
    public Vector2 Scale { get; set; } = scale;

    public static Coord2 operator +(Coord2 a, Coord2 b) =>
        new(a.Offset + b.Offset, a.Scale + b.Scale);

    public static Coord2 operator -(Coord2 a, Coord2 b) =>
        new(a.Offset - b.Offset, a.Scale - b.Scale);

    public static Coord2 operator *(Coord2 a, float b) => new(a.Offset * b, a.Scale * b);

    public static Coord2 operator /(Coord2 a, float b) => new(a.Offset / b, a.Scale / b);

    public readonly bool Equals(Coord2 other)
    {
        return other.Offset == Offset && other.Scale == Scale;
    }
}
