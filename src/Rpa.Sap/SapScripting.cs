namespace Rpa.Sap;

/// <summary>The parts of the SAP GUI Scripting API the steps use. <see cref="SapGuiCom"/> is the real one.</summary>
public interface ISapGui
{
    IReadOnlyList<ISapConnection> Connections();
    /// <summary>Opens an SAP Logon entry by its description and waits for the first session.</summary>
    ISapConnection OpenConnection(string description);
}

public interface ISapConnection
{
    string Description { get; }
    IReadOnlyList<ISapSession> Sessions();
}

public interface ISapSession
{
    /// <summary>The element with this scripting id, or null when it does not exist (now).</summary>
    ISapComponent? FindById(string id);
    void StartTransaction(string code);
    /// <summary>The current transaction code, e.g. "VA01".</summary>
    string Transaction { get; }
}

/// <summary>Any GUI element. Property and method names are those of the SAP GUI Scripting API (case-insensitive).</summary>
public interface ISapComponent
{
    /// <summary>GuiButton, GuiTextField, GuiCTextField, GuiTab, GuiGridView, GuiStatusbar, ...</summary>
    string Type { get; }
    object? Get(string property);
    void Set(string property, object? value);
    object? Call(string method, params object?[] args);
    /// <summary>A property that is a collection (e.g. a grid's ColumnOrder), as a list.</summary>
    IReadOnlyList<object?> GetList(string property);
}

/// <summary>SAP virtual keys for <c>sendVKey</c>.</summary>
public static class SapKeys
{
    private static readonly Dictionary<string, int> Named = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Enter"] = 0, ["Back"] = 3, ["Exit"] = 15, ["Cancel"] = 12, ["Save"] = 11,
    };

    /// <summary>"Enter", "F8", "Shift+F3", "Ctrl+F1", "Ctrl+Shift+F5", "Back", "Save", or a number.</summary>
    public static int Parse(string keys)
    {
        var k = keys.Trim();
        if (int.TryParse(k, out var n) && n >= 0) return n;
        if (Named.TryGetValue(k, out n)) return n;
        var parts = k.Split('+', StringSplitOptions.TrimEntries);
        var key = parts[^1];
        var mods = parts[..^1].Select(m => m.ToLowerInvariant()).ToHashSet();
        if (key.Length >= 2 && key[0] is 'F' or 'f' && int.TryParse(key[1..], out var f) && f is >= 1 and <= 12
            && mods.IsSubsetOf(["shift", "ctrl", "control"]))
        {
            var ctrl = mods.Contains("ctrl") || mods.Contains("control");
            var shift = mods.Contains("shift");
            return f + (ctrl && shift ? 36 : ctrl ? 24 : shift ? 12 : 0);
        }
        throw new FormatException($"Unknown SAP key '{keys}'. Use Enter, F1-F12 with Shift/Ctrl, Back, Exit, Cancel, Save, or a VKey number.");
    }

    /// <summary>The name for a VKey number, for readable flows (rpa sap-import).</summary>
    public static string Name(int vkey) => vkey switch
    {
        0 => "Enter",
        >= 1 and <= 12 => $"F{vkey}",
        >= 13 and <= 24 => $"Shift+F{vkey - 12}",
        >= 25 and <= 36 => $"Ctrl+F{vkey - 24}",
        >= 37 and <= 48 => $"Ctrl+Shift+F{vkey - 36}",
        _ => vkey.ToString(System.Globalization.CultureInfo.InvariantCulture),
    };
}
