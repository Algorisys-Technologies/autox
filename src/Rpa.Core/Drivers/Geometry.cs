namespace Rpa.Core.Drivers;

/// <summary>Screen rectangle in physical pixels.</summary>
public readonly record struct Rect(int X, int Y, int Width, int Height)
{
    public static readonly Rect Empty = new(0, 0, 0, 0);
    public bool IsEmpty => Width <= 0 || Height <= 0;
    public (int X, int Y) Center => (X + Width / 2, Y + Height / 2);
    public bool Contains(int x, int y) => x >= X && y >= Y && x < X + Width && y < Y + Height;
    public override string ToString() => $"[{X},{Y} {Width}x{Height}]";
}
