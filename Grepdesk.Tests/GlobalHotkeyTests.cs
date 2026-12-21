using Grepdesk.Core;
using Grepdesk.Windows;

namespace Grepdesk.Tests;

public class GlobalHotkeyTests
{
    [Fact]
    public void Choices_survive_being_saved_and_read_back()
    {
        foreach (var choice in HotkeyGesture.Choices)
            Assert.Equal(choice, HotkeyGesture.Parse(choice.ToString()));
        Assert.Equal(HotkeyGesture.Choices[0], HotkeyGesture.Parse(null));
        Assert.Equal(HotkeyGesture.Choices[0], HotkeyGesture.Parse("Ctrl+Q"));
    }

    [WindowsFact]
    public void A_taken_shortcut_is_refused_until_it_is_released()
    {
        // Without Win (Windows keeps Ctrl+Alt+Shift+Win for itself). Not one of the choices, so a Grepdesk running on this machine doesn't matter.
        var gesture = new HotkeyGesture(HotkeyModifiers.Control | HotkeyModifiers.Alt | HotkeyModifiers.Shift);
        using var first = new WindowsGlobalHotkey();
        using var second = new WindowsGlobalHotkey();

        Assert.True(first.Register(gesture));
        Assert.True(first.Register(gesture)); // replacing its own is fine
        Assert.False(second.Register(gesture));
        first.Unregister();
        Assert.True(second.Register(gesture));
    }
}
