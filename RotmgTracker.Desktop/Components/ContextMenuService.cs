namespace RotmgTrackerV1.Desktop.Components;

public sealed class ContextMenuItem
{
    public string Label { get; init; } = string.Empty;
    public string? Badge { get; init; }
    public string? Color { get; init; }
    public bool IsDivider { get; init; }
    public bool IsDanger { get; init; }
    public bool IsHeader { get; init; }
    public Action? OnClick { get; init; }
    public List<ContextMenuItem>? Children { get; init; }

    public static ContextMenuItem Divider() => new() { IsDivider = true };
    public static ContextMenuItem Header(string title) => new() { IsHeader = true, Label = title };
    public static ContextMenuItem ActionItem(string label, Action onClick, bool isDanger = false, string? badge = null, string? color = null) =>
        new() { Label = label, OnClick = onClick, IsDanger = isDanger, Badge = badge, Color = color };
    public static ContextMenuItem Submenu(string label, List<ContextMenuItem> children, string? badge = null) =>
        new() { Label = label, Children = children, Badge = badge };
}

/// <summary>
/// App-wide custom right-click context menu state (shared across all modules).
/// </summary>
public sealed class ContextMenuService
{
    public bool IsOpen { get; private set; }
    public double X { get; private set; }
    public double Y { get; private set; }
    public List<ContextMenuItem> Items { get; private set; } = new();

    public event Action? Changed;

    public void Show(double clientX, double clientY, List<ContextMenuItem> items)
    {
        if (items.Count == 0)
        {
            Hide();
            return;
        }

        // Clamp position conservatively so the menu stays inside the viewport
        double clampedX = Math.Max(8, clientX);
        double clampedY = Math.Max(8, clientY);
        if (clampedX > 1020) clampedX = Math.Max(8, clientX - 220);
        if (clampedY > 620) clampedY = Math.Max(8, clientY - Math.Min(320, items.Count * 30 + 24));

        X = clampedX;
        Y = clampedY;
        Items = items;
        IsOpen = true;
        Changed?.Invoke();
    }

    public void Hide()
    {
        if (!IsOpen) return;
        IsOpen = false;
        Items = new();
        Changed?.Invoke();
    }
}
