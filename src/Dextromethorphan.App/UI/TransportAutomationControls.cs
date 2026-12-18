using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using Dextromethorphan.App.ViewModels;

namespace Dextromethorphan.App.UI;

// The stock WPF peers set a dependency property directly. These controls are
// projections of navigation/audio state, not the owners of that state.
public sealed class NavigationRadioButton : RadioButton
{
    protected override AutomationPeer OnCreateAutomationPeer() => new NavigationPeer(this);

    private sealed class NavigationPeer(NavigationRadioButton button)
        : RadioButtonAutomationPeer(button), ISelectionItemProvider
    {
        void ISelectionItemProvider.Select()
        {
            if (!button.IsEnabled) throw new ElementNotEnabledException();
            if (button.IsChecked != true) button.OnClick(); // runs the same bound navigation command
        }
    }
}

public sealed class PlaybackSeekSlider : Slider
{
    protected override AutomationPeer OnCreateAutomationPeer() => new SeekPeer(this);

    private sealed class SeekPeer(PlaybackSeekSlider slider)
        : SliderAutomationPeer(slider), IRangeValueProvider
    {
        void IRangeValueProvider.SetValue(double value)
        {
            if (!slider.IsEnabled) throw new ElementNotEnabledException();
            if (!double.IsFinite(value) || value < slider.Minimum || value > slider.Maximum)
                throw new ArgumentOutOfRangeException(nameof(value));
            if (slider.DataContext is not MainViewModel vm || !vm.IsCurrentSeekTarget(vm.CurrentTrack?.Path))
                throw new InvalidOperationException("No active track to seek.");
            // CommitSeekAsync previews immediately and reconciles with the audio
            // snapshot on completion. Never replace the position's OneWay binding.
            _ = vm.CommitSeekAsync(value);
        }
    }
}
