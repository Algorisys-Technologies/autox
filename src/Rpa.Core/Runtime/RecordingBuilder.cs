using Rpa.Core.Drivers;
using Rpa.Core.Flows;
using Rpa.Core.Selectors;

namespace Rpa.Core.Runtime;

/// <summary>Something the user did while recording, already resolved to a selector.</summary>
public abstract record RecordedEvent(DateTime At);

/// <param name="Role">Role of the clicked element, for labels.</param>
/// <param name="Name">Name of the clicked element, for labels.</param>
public sealed record RecordedClick(DateTime At, Selector Target, MouseButton Button, bool Double, string? Role, string? Name) : RecordedEvent(At);

/// <summary>Printable characters typed into <see cref="Target"/>. '\b' is a backspace.</summary>
public sealed record RecordedText(DateTime At, Selector Target, string Text, string? Name) : RecordedEvent(At);

/// <summary>A non-text key or shortcut (Enter, Tab, Ctrl+S, F5, ...) in the window <see cref="Window"/>.</summary>
public sealed record RecordedKeys(DateTime At, WindowMatch Window, string Keys) : RecordedEvent(At);

/// <summary>
/// Turns recorded events into flow steps that read like a hand-written flow:
/// keystrokes into one field become one typeText (backspaces applied), a click that only focused a field
/// before typing into it is dropped (typeText focuses by itself), and consecutive keys in one window
/// become one press step.
/// </summary>
public static class RecordingBuilder
{
    public static List<FlowStep> Build(IEnumerable<RecordedEvent> events)
    {
        var list = events.OrderBy(e => e.At).ToList();
        var steps = new List<FlowStep>();
        var typed = new HashSet<string>();
        for (var i = 0; i < list.Count; i++)
        {
            switch (list[i])
            {
                case RecordedClick c:
                {
                    // A plain click followed by typing into the same element only set focus.
                    var next = list.Skip(i + 1).FirstOrDefault();
                    if (c.Button == MouseButton.Left && !c.Double && next is RecordedText t && SameTarget(t.Target, c.Target)) continue;
                    steps.Add(new ClickStep
                    {
                        Label = $"{(c.Double ? "Double-click" : c.Button == MouseButton.Right ? "Right-click" : "Click")} {Describe(c.Role, c.Name)}",
                        Target = c.Target,
                        Double = c.Double,
                        Button = c.Button.ToString().ToLowerInvariant(),
                    });
                    break;
                }

                case RecordedText t:
                {
                    var text = new System.Text.StringBuilder();
                    var j = i;
                    for (; j < list.Count && list[j] is RecordedText more && SameTarget(more.Target, t.Target); j++)
                    {
                        foreach (var ch in more.Text)
                        {
                            if (ch == '\b') { if (text.Length > 0) text.Length--; }
                            else text.Append(ch);
                        }
                    }
                    i = j - 1;
                    // A later run into a field typed earlier continues it (after arrows, Ctrl+V, ...): do not clear.
                    var key = t.Target.ToJson();
                    var again = !typed.Add(key);
                    steps.Add(new TypeTextStep { Label = $"Type into {Describe("field", t.Name)}", Target = t.Target, Text = text.ToString(), ClearFirst = !again });
                    break;
                }

                case RecordedKeys k:
                {
                    var keys = new List<string> { k.Keys };
                    var j = i + 1;
                    for (; j < list.Count && list[j] is RecordedKeys more && SameWindow(more.Window, k.Window); j++) keys.Add(more.Keys);
                    i = j - 1;
                    steps.Add(new PressStep { Label = $"Press {string.Join(" ", keys)}", Keys = string.Join(" ", keys), Window = k.Window });
                    break;
                }
            }
        }
        return steps;
    }

    public static Flow BuildFlow(string name, IEnumerable<RecordedEvent> events) => new() { Name = name, Steps = Build(events) };

    private static string Describe(string? role, string? name) =>
        string.IsNullOrWhiteSpace(name) ? role ?? "element" : $"{role ?? "element"} '{(name.Length > 40 ? name[..40] + "…" : name)}'";

    private static bool SameTarget(Selector a, Selector b) => a.ToJson() == b.ToJson();
    private static bool SameWindow(WindowMatch a, WindowMatch b) => a == b;
}
