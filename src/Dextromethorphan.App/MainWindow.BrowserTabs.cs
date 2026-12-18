using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using Dextromethorphan.App.ViewModels;
using Dextromethorphan.Core.Models;

namespace Dextromethorphan.App;

public partial class MainWindow
{
    private StackPanel? _tabSearchStatus;
    private TextBlock? _tabSearchStatusText;
    private Button? _tabSearchRetry;

    private bool TryHandleBrowserTabKey(KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var mods = Keyboard.Modifiers;
        if (mods is not (ModifierKeys.Control or ModifierKeys.Alt)
            && mods != (ModifierKeys.Control | ModifierKeys.Shift)) return false;
        var shortcutMods = (mods.HasFlag(ModifierKeys.Control) ? ShortcutModifiers.Control : ShortcutModifiers.None)
            | (mods.HasFlag(ModifierKeys.Shift) ? ShortcutModifiers.Shift : ShortcutModifiers.None)
            | (mods.HasFlag(ModifierKeys.Alt) ? ShortcutModifiers.Alt : ShortcutModifiers.None);
        // Explicitly configured playback/search bindings still win.
        if (_shortcuts.TryGetInAppAction(new ShortcutGesture(shortcutMods, KeyInterop.VirtualKeyFromKey(key)), out _)) return false;
        if (mods == ModifierKeys.Control && key == Key.T)
        {
            if (!e.IsRepeat) ViewModel.OpenBrowserTab();
        }
        else if (mods == ModifierKeys.Control && key == Key.W)
        {
            if (!e.IsRepeat) ViewModel.CloseBrowserTab(ViewModel.ActiveBrowserTab);
        }
        else if (key == Key.Tab && mods.HasFlag(ModifierKeys.Control)) ViewModel.CycleBrowserTab(mods.HasFlag(ModifierKeys.Shift) ? -1 : 1);
        else if (mods == ModifierKeys.Control && key >= Key.D1 && key <= Key.D9)
        {
            var index = key == Key.D9 ? ViewModel.BrowserTabs.Count - 1 : (int)key - (int)Key.D1;
            if (index >= 0 && index < ViewModel.BrowserTabs.Count) ViewModel.ActivateBrowserTab(ViewModel.BrowserTabs[index]);
        }
        else if (mods == ModifierKeys.Alt && key == Key.Left) ViewModel.NavigateBack();
        else if (mods == ModifierKeys.Alt && key == Key.Right) ViewModel.NavigateForward();
        else return false;
        e.Handled = true;
        return true;
    }

    private bool TryOpenBrowserLink(MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Middle && !(e.ChangedButton == MouseButton.Left && Keyboard.Modifiers == ModifierKeys.Control))
            return false;
        if (e.OriginalSource is not DependencyObject source) return false;
        var button = FindVisualParent<ButtonBase>(source);
        object? target = null;
        if (button is not null && (button.Command == ViewModel.NavigateCommand || button.Command == ViewModel.SelectGroupCommand))
            target = button.CommandParameter;
        else if (FindVisualParent<TreeViewItem>(source)?.DataContext is FolderTreeNodeViewModel folder)
            target = folder;
        if (target is null) return false;
        ViewModel.OpenBrowserTab(target);
        e.Handled = true;
        return true;
    }

    // A filtered library rebuild is asynchronous. Never leave the previous tab's rows
    // interactive beneath the new tab's title. Keep the shared transport/rail usable.
    private void UpdateBrowserTabLoading()
    {
        var waiting = ViewModel.IsBrowserTabLoading;
        if (_tabSearchStatus is null && !waiting) return;
        if (_tabSearchStatus is null)
        {
            _tabSearchStatus = new StackPanel
            {
                VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center
            };
            _tabSearchStatusText = new TextBlock { FontSize = 14, TextAlignment = TextAlignment.Center };
            _tabSearchStatusText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
            AutomationProperties.SetLiveSetting(_tabSearchStatusText, AutomationLiveSetting.Polite);
            _tabSearchRetry = new Button { Content = "Retry", Margin = new Thickness(0, 12, 0, 0), HorizontalAlignment = HorizontalAlignment.Center };
            _tabSearchRetry.Click += (_, _) => ViewModel.RetryBrowserTabLoad();
            _tabSearchStatus.Children.Add(_tabSearchStatusText);
            _tabSearchStatus.Children.Add(_tabSearchRetry);
            TransportBackdropSource.Children.Add(_tabSearchStatus);
        }
        _tabSearchStatusText!.Text = ViewModel.BrowserTabLoadFailed ? "Could not load this library view." : "Loading this tab…";
        _tabSearchRetry!.Visibility = ViewModel.BrowserTabLoadFailed ? Visibility.Visible : Visibility.Collapsed;
        _tabSearchStatus.Visibility = waiting ? Visibility.Visible : Visibility.Collapsed;
        ViewTransitionHost.Visibility = waiting ? Visibility.Hidden : Visibility.Visible;
    }
}
