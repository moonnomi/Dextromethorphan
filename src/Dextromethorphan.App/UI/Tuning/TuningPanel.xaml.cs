using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using Dextromethorphan.App.ViewModels;

namespace Dextromethorphan.App.UI.Tuning;

/// <summary>The speed and pitch dials with their options, one page of the player's glass.</summary>
public partial class TuningPanel : UserControl
{
    public TuningPanel() => InitializeComponent();

    private MainViewModel? Model => DataContext as MainViewModel;
    internal bool IsEditing => Speed.IsEditing || Pitch.IsEditing;

    private static bool Fine => Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
    private static int Direction(object sender) => ((FrameworkElement)sender).Tag is "1" ? 1 : -1;

    private void Tune(bool keepPitch) => Model?.Tune(Speed.Value, Pitch.Value, keepPitch);
    private void Dial_Turned(object? sender, EventArgs e) => Tune(Model?.PreservePitch ?? true);
    private void SpeedStep_Click(object sender, RoutedEventArgs e) => Speed.Step(Direction(sender), Fine);
    private void PitchStep_Click(object sender, RoutedEventArgs e) => Pitch.Step(Direction(sender), Fine);
    private void KeepPitch_Click(object sender, RoutedEventArgs e) => Tune(KeepPitch.IsChecked == true);

    private void Reset_Click(object sender, RoutedEventArgs e)
    {
        Speed.Reset();
        Pitch.Reset();
    }

    private async void OnlyThisSong_Click(object sender, RoutedEventArgs e)
    {
        var only = OnlyThisSong.IsChecked == true;
        try { if (Model is { } model) await model.TuneOnlyThisSongAsync(only); }
        catch (OperationCanceledException) { }
        finally { BindingOperations.GetBindingExpression(OnlyThisSong, CheckBox.IsCheckedProperty)?.UpdateTarget(); }
    }
}
