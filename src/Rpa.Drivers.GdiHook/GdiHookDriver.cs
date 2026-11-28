using Rpa.Core.Drivers;

namespace Rpa.Drivers.GdiHook;

/// <summary>
/// Windowless and owner-drawn content in any GDI app (VB6 labels, Delphi TGraphicControl, MFC owner-drawn grids).
/// Phase 2: injects native/gdihook (x86 or x64, to match the target), which hooks ExtTextOut/DrawText/TextOut
/// and streams (hwnd, text, rect) runs back over a named pipe. Each text run becomes a clickable element.
/// </summary>
public sealed class GdiHookDriver : IAutomationDriver
{
    public const string PipeNameFormat = @"\\.\pipe\rpa-gdihook-{0}";   // {0} = target process id

    public string Name => "gdihook";
    public int Priority => 40;
    public DriverFit Probe(nint windowHandle) => DriverFit.None;   // not implemented yet
    public IUiElement? GetRoot(nint windowHandle) => null;
}
