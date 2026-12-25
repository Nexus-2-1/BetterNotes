using BetterNotes.Core.Models;

namespace BetterNotes.Core.Canvas;

public enum InputDeviceKind
{
    Pen = 0,
    Mouse = 1,
    Touch = 2
}

public sealed class DeviceToolSelection
{
    public CanvasTool Tool { get; set; }
    public string? PresetId { get; set; }
    public CanvasSelectionMode SelectionMode { get; set; } = CanvasSelectionMode.Rectangle;
}

/// <summary>
/// Tracks the active tool/preset and selection mode independently for Pen, Mouse, and Touch during a session.
/// Always initializes to defaults on startup (Pen = Pen + Lasso, Mouse = Select + Rectangle, Touch = Pan + Lasso)
/// and is intentionally NOT persisted across restarts.
/// </summary>
public sealed class InputDeviceToolState
{
    private readonly Dictionary<InputDeviceKind, DeviceToolSelection> _selections = new();

    public InputDeviceKind ActiveDevice { get; private set; } = InputDeviceKind.Pen;

    public InputDeviceToolState(string? defaultPenPresetId = null)
    {
        ResetToDefaults(defaultPenPresetId);
    }

    public void ResetToDefaults(string? defaultPenPresetId = null)
    {
        _selections[InputDeviceKind.Pen] = new DeviceToolSelection
        {
            Tool = CanvasTool.Pen,
            PresetId = defaultPenPresetId,
            SelectionMode = CanvasSelectionMode.Lasso
        };
        _selections[InputDeviceKind.Mouse] = new DeviceToolSelection
        {
            Tool = CanvasTool.Select,
            PresetId = null,
            SelectionMode = CanvasSelectionMode.Rectangle
        };
        _selections[InputDeviceKind.Touch] = new DeviceToolSelection
        {
            Tool = CanvasTool.Pan,
            PresetId = null,
            SelectionMode = CanvasSelectionMode.Lasso
        };
        ActiveDevice = InputDeviceKind.Pen;
    }

    public DeviceToolSelection GetSelection(InputDeviceKind device) => _selections[device];

    public DeviceToolSelection ActiveSelection => _selections[ActiveDevice];

    public bool SwitchActiveDevice(InputDeviceKind device)
    {
        if (ActiveDevice == device) return false;
        ActiveDevice = device;
        return true;
    }

    public void SetToolForActiveDevice(CanvasTool tool, string? presetId = null)
    {
        SetToolForDevice(ActiveDevice, tool, presetId);
    }

    public void SetToolForDevice(InputDeviceKind device, CanvasTool tool, string? presetId = null)
    {
        var currentSelMode = _selections.TryGetValue(device, out var existing)
            ? existing.SelectionMode
            : (device == InputDeviceKind.Mouse ? CanvasSelectionMode.Rectangle : CanvasSelectionMode.Lasso);

        _selections[device] = new DeviceToolSelection
        {
            Tool = tool,
            PresetId = presetId,
            SelectionMode = currentSelMode
        };
    }

    public void SetSelectionModeForActiveDevice(CanvasSelectionMode mode)
    {
        SetSelectionModeForDevice(ActiveDevice, mode);
    }

    public void SetSelectionModeForDevice(InputDeviceKind device, CanvasSelectionMode mode)
    {
        if (_selections.TryGetValue(device, out var existing))
        {
            existing.SelectionMode = mode;
        }
    }

    /// <summary>
    /// If a preset is deleted from the ribbon, any device currently bound to it falls back cleanly.
    /// </summary>
    public void HandlePresetDeleted(string deletedPresetId, DrawingToolPreset fallbackPreset)
    {
        foreach (var kvp in _selections)
        {
            if (kvp.Value.PresetId == deletedPresetId)
            {
                kvp.Value.PresetId = fallbackPreset.Id;
                kvp.Value.Tool = fallbackPreset.Kind switch
                {
                    DrawingToolKind.Highlighter => CanvasTool.Highlighter,
                    DrawingToolKind.Eraser => CanvasTool.Eraser,
                    _ => CanvasTool.Pen
                };
            }
        }
    }
}
