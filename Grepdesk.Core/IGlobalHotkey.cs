namespace Grepdesk.Core;

[Flags]
public enum HotkeyModifiers { None = 0, Alt = 1, Control = 2, Shift = 4, Windows = 8 }

/// <summary>A system-wide shortcut: some modifiers and the space bar, the only key offered.</summary>
public sealed record HotkeyGesture(HotkeyModifiers Modifiers)
{
    /// <summary>What Settings offers. No Ctrl+Alt+letter: on many keyboards that is AltGr, which types characters.</summary>
    public static IReadOnlyList<HotkeyGesture> Choices { get; } =
    [
        new(HotkeyModifiers.Control | HotkeyModifiers.Alt),
        new(HotkeyModifiers.Alt | HotkeyModifiers.Shift),
        new(HotkeyModifiers.Control | HotkeyModifiers.Shift),
    ];

    /// <summary>The choice written as in settings.json, or the first one if it isn't any of them.</summary>
    public static HotkeyGesture Parse(string? text) =>
        Choices.FirstOrDefault(c => string.Equals(c.ToString(), text, StringComparison.OrdinalIgnoreCase)) ?? Choices[0];

    public override string ToString()
    {
        var parts = new List<string>();
        if (Modifiers.HasFlag(HotkeyModifiers.Control)) parts.Add("Ctrl");
        if (Modifiers.HasFlag(HotkeyModifiers.Alt)) parts.Add("Alt");
        if (Modifiers.HasFlag(HotkeyModifiers.Shift)) parts.Add("Shift");
        if (Modifiers.HasFlag(HotkeyModifiers.Windows)) parts.Add("Win");
        parts.Add("Space");
        return string.Join('+', parts);
    }
}

/// <summary>One shortcut that works whatever program has the focus.</summary>
public interface IGlobalHotkey : IDisposable
{
    /// <summary>Raised on a background thread.</summary>
    event Action? Pressed;

    /// <summary>Replaces the current shortcut. False if another program already uses this one.</summary>
    bool Register(HotkeyGesture gesture);

    void Unregister();
}
