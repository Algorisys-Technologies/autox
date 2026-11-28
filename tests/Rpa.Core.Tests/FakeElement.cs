using Rpa.Core.Drivers;

namespace Rpa.Core.Tests;

internal sealed class FakeElement(ElementInfo info, params FakeElement[] children) : IUiElement
{
    public string Driver => "fake";
    public ElementInfo Info => info;
    public IEnumerable<IUiElement> Children() => children;
    public void Click(MouseButton button = MouseButton.Left, bool doubleClick = false) { }
    public void SetText(string text) { }
    public string? GetText() => info.Text;
    public void Focus() { }

    public static FakeElement E(string role, string? name = null, string? cls = null, params FakeElement[] children) =>
        new(new ElementInfo { Role = role, Name = name, ClassName = cls }, children);
}
