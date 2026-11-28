using Rpa.Core.Drivers;

namespace Rpa.Drivers.Msaa;

/// <summary>
/// MSAA / IAccessible (AccessibleObjectFromWindow, AccessibleChildren).
/// Phase 1: often names older MFC, ActiveX and Delphi controls better than UIA does.
/// </summary>
public sealed class MsaaDriver : IAutomationDriver
{
    public string Name => "msaa";
    public int Priority => 20;
    public DriverFit Probe(nint windowHandle) => DriverFit.None;   // not implemented yet
    public IUiElement? GetRoot(nint windowHandle) => null;
}
