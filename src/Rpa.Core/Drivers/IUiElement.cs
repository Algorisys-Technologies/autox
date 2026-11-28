namespace Rpa.Core.Drivers;

/// <summary>An element exposed by one driver. Implementations wrap UIA elements, HWNDs, hooked text runs, etc.</summary>
public interface IUiElement
{
    /// <summary>Name of the driver that produced this element.</summary>
    string Driver { get; }

    ElementInfo Info { get; }

    IEnumerable<IUiElement> Children();

    void Click(MouseButton button = MouseButton.Left, bool doubleClick = false);

    void SetText(string text);

    string? GetText();

    void Focus();
}

public enum MouseButton { Left, Right, Middle }

/// <summary>Thrown by drivers for actions they cannot perform on a given element.</summary>
public sealed class ActionNotSupportedException(string driver, string action)
    : NotSupportedException($"Driver '{driver}' does not support '{action}' on this element.");
