using BetterNotes.Core.Canvas;
using BetterNotes.Core.Models;
using Xunit;

namespace BetterNotes.Core.Tests;

public class InputDeviceToolStateTests
{
    [Fact]
    public void Defaults_MatchExpectedInitialBehaviorForEachDevice()
    {
        var state = new InputDeviceToolState(defaultPenPresetId: "pen-black");

        Assert.Equal(InputDeviceKind.Pen, state.ActiveDevice);
        Assert.Equal(CanvasTool.Pen, state.GetSelection(InputDeviceKind.Pen).Tool);
        Assert.Equal("pen-black", state.GetSelection(InputDeviceKind.Pen).PresetId);
        Assert.Equal(CanvasSelectionMode.Lasso, state.GetSelection(InputDeviceKind.Pen).SelectionMode);
        Assert.Equal(CanvasTool.Select, state.GetSelection(InputDeviceKind.Mouse).Tool);
        Assert.Equal(CanvasSelectionMode.Rectangle, state.GetSelection(InputDeviceKind.Mouse).SelectionMode);
        Assert.Equal(CanvasTool.Pan, state.GetSelection(InputDeviceKind.Touch).Tool);
        Assert.Equal(CanvasSelectionMode.Lasso, state.GetSelection(InputDeviceKind.Touch).SelectionMode);
    }

    [Fact]
    public void SelectionMode_IsTrackedPerDeviceAndPreservedAcrossToolSwitches()
    {
        var state = new InputDeviceToolState("pen-black");

        // Pen defaults to Lasso; changing Mouse to Lasso does not change Pen, and changing Pen to Rect keeps Touch Lasso
        state.SwitchActiveDevice(InputDeviceKind.Pen);
        state.SetSelectionModeForActiveDevice(CanvasSelectionMode.Rectangle);
        state.SetToolForActiveDevice(CanvasTool.Eraser, "er-1");
        Assert.Equal(CanvasSelectionMode.Rectangle, state.GetSelection(InputDeviceKind.Pen).SelectionMode);
        Assert.Equal(CanvasSelectionMode.Lasso, state.GetSelection(InputDeviceKind.Touch).SelectionMode);
        Assert.Equal(CanvasSelectionMode.Rectangle, state.GetSelection(InputDeviceKind.Mouse).SelectionMode);

        // Reset restores Lasso for Pen/Touch and Rectangle for Mouse
        state.ResetToDefaults("pen-black");
        Assert.Equal(CanvasSelectionMode.Lasso, state.GetSelection(InputDeviceKind.Pen).SelectionMode);
        Assert.Equal(CanvasSelectionMode.Lasso, state.GetSelection(InputDeviceKind.Touch).SelectionMode);
        Assert.Equal(CanvasSelectionMode.Rectangle, state.GetSelection(InputDeviceKind.Mouse).SelectionMode);
    }

    [Fact]
    public void EachInputDevice_RemembersItsOwnLastSelectedToolIndependently()
    {
        var state = new InputDeviceToolState(defaultPenPresetId: "pen-black");

        // User drags with Mouse, then selects Blue Pen for Mouse
        state.SwitchActiveDevice(InputDeviceKind.Mouse);
        Assert.Equal(CanvasTool.Select, state.ActiveSelection.Tool);
        state.SetToolForActiveDevice(CanvasTool.Pen, "pen-blue");

        // User switches to Touch and picks Yellow Marker
        state.SwitchActiveDevice(InputDeviceKind.Touch);
        Assert.Equal(CanvasTool.Pan, state.ActiveSelection.Tool);
        state.SetToolForActiveDevice(CanvasTool.Highlighter, "hl-yellow");

        // User draws with Pen -> returns to Pen's own remembered tool (pen-black)
        state.SwitchActiveDevice(InputDeviceKind.Pen);
        Assert.Equal(CanvasTool.Pen, state.ActiveSelection.Tool);
        Assert.Equal("pen-black", state.ActiveSelection.PresetId);

        // User uses Mouse again -> remembers pen-blue
        state.SwitchActiveDevice(InputDeviceKind.Mouse);
        Assert.Equal(CanvasTool.Pen, state.ActiveSelection.Tool);
        Assert.Equal("pen-blue", state.ActiveSelection.PresetId);

        // User uses Touch again -> remembers hl-yellow
        state.SwitchActiveDevice(InputDeviceKind.Touch);
        Assert.Equal(CanvasTool.Highlighter, state.ActiveSelection.Tool);
        Assert.Equal("hl-yellow", state.ActiveSelection.PresetId);
    }

    [Fact]
    public void HandlePresetDeleted_FallsBackAffectedDevicesCleanly()
    {
        var state = new InputDeviceToolState(defaultPenPresetId: "pen-1");
        state.SwitchActiveDevice(InputDeviceKind.Mouse);
        state.SetToolForActiveDevice(CanvasTool.Pen, "pen-2");

        var fallback = new DrawingToolPreset { Id = "pen-1", Kind = DrawingToolKind.Pen };
        state.HandlePresetDeleted("pen-2", fallback);

        Assert.Equal("pen-1", state.GetSelection(InputDeviceKind.Mouse).PresetId);
        Assert.Equal(CanvasTool.Pen, state.GetSelection(InputDeviceKind.Mouse).Tool);
    }
}
