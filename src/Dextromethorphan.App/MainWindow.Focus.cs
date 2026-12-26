using System.Windows;
using System.Windows.Input;
using Dextromethorphan.App.UI.Focus;
using Dextromethorphan.Core.Models;

namespace Dextromethorphan.App;

public partial class MainWindow
{
    private FocusWindow? _focusWindow;

    internal FrameworkElement FocusCoverSource => TransportArtSleeve;
    internal FocusWindow? FocusView => _focusWindow;

    internal void ToggleFocusView()
    {
        if (_focusWindow is { } open)
        {
            open.Leave();
            return;
        }
        CloseVolume(false);
        _focusWindow = new FocusWindow(this, ViewModel);
        _focusWindow.Closed += (_, _) =>
        {
            _focusWindow = null;
            if (!_allowClose) Activate();
        };
        _focusWindow.Open(FocusCoverSource);
    }

    /// <summary>The full-screen view answers to the same playback shortcuts as this window.</summary>
    internal bool HandleFocusShortcut(Key key)
    {
        var modifiers = ShortcutModifiers.None;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) modifiers |= ShortcutModifiers.Control;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Alt)) modifiers |= ShortcutModifiers.Alt;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) modifiers |= ShortcutModifiers.Shift;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Windows)) modifiers |= ShortcutModifiers.Windows;
        if (!_shortcuts.TryGetInAppAction(new ShortcutGesture(modifiers, KeyInterop.VirtualKeyFromKey(key)), out var action)) return false;
        if (action != ShortcutActions.Search) return ViewModel.ExecuteShortcut(action);
        _focusWindow?.Leave();
        FocusSearchBox();
        return true;
    }
}
