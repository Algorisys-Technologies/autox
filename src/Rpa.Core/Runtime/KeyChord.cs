namespace Rpa.Core.Runtime;

/// <summary>
/// A key combination such as <c>Enter</c>, <c>Ctrl+S</c>, <c>Ctrl+Shift+Tab</c> or <c>Alt+F4</c>.
/// Several chords are separated by spaces: <c>"Tab Tab Enter"</c>. Key names are case-insensitive.
/// Codes are Windows virtual-key codes; the platform layer sends them.
/// </summary>
public sealed record KeyChord(IReadOnlyList<ushort> Modifiers, ushort Key, string Text)
{
    public const ushort VK_SHIFT = 0x10, VK_CONTROL = 0x11, VK_MENU = 0x12, VK_LWIN = 0x5B;

    private static readonly Dictionary<string, ushort> ModifierNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ctrl"] = VK_CONTROL, ["control"] = VK_CONTROL, ["shift"] = VK_SHIFT, ["alt"] = VK_MENU, ["win"] = VK_LWIN,
    };

    private static readonly Dictionary<string, ushort> KeyNames = BuildKeyNames();

    private static Dictionary<string, ushort> BuildKeyNames()
    {
        var d = new Dictionary<string, ushort>(StringComparer.OrdinalIgnoreCase)
        {
            ["enter"] = 0x0D, ["return"] = 0x0D, ["tab"] = 0x09, ["esc"] = 0x1B, ["escape"] = 0x1B, ["space"] = 0x20,
            ["backspace"] = 0x08, ["delete"] = 0x2E, ["del"] = 0x2E, ["insert"] = 0x2D, ["ins"] = 0x2D,
            ["home"] = 0x24, ["end"] = 0x23, ["pageup"] = 0x21, ["pgup"] = 0x21, ["pagedown"] = 0x22, ["pgdn"] = 0x22,
            ["left"] = 0x25, ["up"] = 0x26, ["right"] = 0x27, ["down"] = 0x28,
            ["apps"] = 0x5D, ["menu"] = 0x5D, ["pause"] = 0x13, ["printscreen"] = 0x2C, ["capslock"] = 0x14,
            ["plus"] = 0xBB, ["minus"] = 0xBD, ["comma"] = 0xBC, ["period"] = 0xBE,
        };
        for (var i = 1; i <= 24; i++) d[$"f{i}"] = (ushort)(0x6F + i);       // F1 = 0x70
        for (var c = 'A'; c <= 'Z'; c++) d[c.ToString()] = c;                 // VK_A..VK_Z = 'A'..'Z'
        for (var c = '0'; c <= '9'; c++) d[c.ToString()] = c;                 // VK_0..VK_9 = '0'..'9'
        for (var i = 0; i <= 9; i++) d[$"num{i}"] = (ushort)(0x60 + i);
        return d;
    }

    /// <summary>Parses one chord, e.g. <c>Ctrl+Shift+S</c>.</summary>
    public static KeyChord Parse(string chord)
    {
        var parts = chord.Split('+', StringSplitOptions.TrimEntries);
        if (parts.Length == 0 || parts.Any(p => p.Length == 0))
            throw new FormatException($"Invalid key chord '{chord}'. Examples: Enter, Ctrl+S, Alt+F4.");
        var mods = new List<ushort>();
        foreach (var p in parts[..^1])
        {
            if (!ModifierNames.TryGetValue(p, out var m)) throw new FormatException($"Unknown modifier '{p}' in '{chord}'. Use Ctrl, Shift, Alt or Win.");
            if (!mods.Contains(m)) mods.Add(m);
        }
        var last = parts[^1];
        if (!KeyNames.TryGetValue(last, out var key))
            throw new FormatException($"Unknown key '{last}' in '{chord}'. Examples: Enter, Tab, Esc, F5, A, Delete, PageDown.");
        return new KeyChord(mods, key, chord);
    }

    /// <summary>Parses a space-separated sequence: <c>"Tab Tab Ctrl+S"</c>.</summary>
    public static IReadOnlyList<KeyChord> ParseSequence(string keys) =>
        keys.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(Parse).ToList();

    /// <summary>Name for a virtual-key code, as Parse accepts it, or null if it has none.</summary>
    public static string? NameOf(ushort vk) =>
        KeyNames.Where(kv => kv.Value == vk).Select(kv => kv.Key)
            .OrderBy(n => n.Length == 1 ? 0 : 1).ThenBy(n => n.Length).FirstOrDefault() is { } n
            ? char.ToUpperInvariant(n[0]) + n[1..]
            : null;
}
