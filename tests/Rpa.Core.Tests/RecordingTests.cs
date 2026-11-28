using Rpa.Core.Drivers;
using Rpa.Core.Flows;
using Rpa.Core.Runtime;
using Rpa.Core.Selectors;

namespace Rpa.Core.Tests;

public class KeyChordTests
{
    [Theory]
    [InlineData("Enter", 0, 0x0D)]
    [InlineData("ctrl+s", 1, 'S')]
    [InlineData("Ctrl+Shift+Tab", 2, 0x09)]
    [InlineData("Alt+F4", 1, 0x73)]
    [InlineData("Shift + PageDown", 1, 0x22)]
    public void Parses(string text, int modifiers, int key)
    {
        var c = KeyChord.Parse(text);
        Assert.Equal(modifiers, c.Modifiers.Count);
        Assert.Equal(key, c.Key);
    }

    [Theory]
    [InlineData("Ctrl+")]
    [InlineData("Hyper+S")]
    [InlineData("Ctrl+NoSuchKey")]
    public void Rejects(string text) => Assert.Throws<FormatException>(() => KeyChord.Parse(text));

    [Fact]
    public void Sequence_and_names()
    {
        Assert.Equal(3, KeyChord.ParseSequence("Tab  Tab Enter").Count);
        Assert.Equal("Enter", KeyChord.NameOf(0x0D));
        Assert.Equal("F5", KeyChord.NameOf(0x74));
        Assert.Equal("A", KeyChord.NameOf('A'));
    }
}

public class RecordingBuilderTests
{
    private static readonly DateTime T0 = new(2026, 1, 1);
    private static Selector Sel(string id) => new() { Window = new WindowMatch { Title = "App" }, Paths = [new SelectorPath { Driver = "uia", Steps = [new SelectorStep { Match = new() { ["id"] = id } }] }] };
    private static readonly WindowMatch Win = new() { Title = "App" };

    [Fact]
    public void Focus_click_is_dropped_and_typing_merged_with_backspaces()
    {
        var steps = RecordingBuilder.Build(
        [
            new RecordedClick(T0, Sel("first"), MouseButton.Left, false, "edit", "First"),
            new RecordedText(T0.AddMilliseconds(100), Sel("first"), "Adq", "First"),
            new RecordedText(T0.AddMilliseconds(200), Sel("first"), "\ba", "First"),
            new RecordedKeys(T0.AddMilliseconds(300), Win, "Tab"),
            new RecordedText(T0.AddMilliseconds(400), Sel("last"), "Lovelace", "Last"),
            new RecordedClick(T0.AddMilliseconds(500), Sel("save"), MouseButton.Left, false, "button", "Save"),
            new RecordedKeys(T0.AddMilliseconds(600), Win, "Ctrl+S"),
            new RecordedKeys(T0.AddMilliseconds(700), Win, "Enter"),
        ]);

        Assert.Collection(steps,
            s => Assert.Equal("Ada", Assert.IsType<TypeTextStep>(s).Text),
            s => Assert.Equal("Tab", Assert.IsType<PressStep>(s).Keys),
            s => Assert.Equal("Lovelace", Assert.IsType<TypeTextStep>(s).Text),
            s => Assert.Equal("Click button 'Save'", Assert.IsType<ClickStep>(s).Label),
            s => Assert.Equal("Ctrl+S Enter", Assert.IsType<PressStep>(s).Keys));
    }

    [Fact]
    public void Later_typing_into_the_same_field_does_not_clear_it()
    {
        var steps = RecordingBuilder.Build(
        [
            new RecordedText(T0, Sel("first"), "Jon", "First"),
            new RecordedKeys(T0.AddMilliseconds(100), Win, "Left"),
            new RecordedText(T0.AddMilliseconds(200), Sel("first"), "h", "First"),
        ]);
        Assert.True(Assert.IsType<TypeTextStep>(steps[0]).ClearFirst);
        var second = Assert.IsType<TypeTextStep>(steps[2]);
        Assert.Equal("h", second.Text);
        Assert.False(second.ClearFirst);
    }

    [Fact]
    public void Double_and_right_clicks_are_kept()
    {
        var steps = RecordingBuilder.Build(
        [
            new RecordedClick(T0, Sel("row"), MouseButton.Left, true, "listitem", "INV1002"),
            new RecordedClick(T0.AddSeconds(1), Sel("row"), MouseButton.Right, false, "listitem", "INV1002"),
        ]);
        var a = Assert.IsType<ClickStep>(steps[0]);
        Assert.True(a.Double);
        Assert.Equal("right", Assert.IsType<ClickStep>(steps[1]).Button);
    }

    [Fact]
    public void Recorded_flow_round_trips_through_json()
    {
        var flow = RecordingBuilder.BuildFlow("rec", [new RecordedKeys(T0, Win, "F5")]);
        var back = Flow.FromJson(flow.ToJson());
        Assert.Equal("F5", Assert.IsType<PressStep>(Assert.Single(back.Steps)).Keys);
    }
}
