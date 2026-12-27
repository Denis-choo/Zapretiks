using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Animation;
using Zapretiks.App.ViewModels;

namespace Zapretiks.App.Views;

public partial class AmbientLight : UserControl
{
    private readonly Storyboard drift;
    private Window? owner;
    private ShellViewModel? shell;
    private bool playing;

    public AmbientLight()
    {
        InitializeComponent();
        drift = (Storyboard)Resources["Drift"];
    }

    private void OnLoaded(object sender, RoutedEventArgs args)
    {
        owner = Window.GetWindow(this);
        if (owner is null) return;
        shell = DataContext as ShellViewModel;
        if (shell is not null) shell.PropertyChanged += OnPreferenceChanged;
        SystemParameters.StaticPropertyChanged += OnPreferenceChanged;
        owner.Activated += UpdatePlayback;
        owner.Deactivated += UpdatePlayback;
        owner.StateChanged += UpdatePlayback;
        drift.Begin(this, isControllable: true);
        drift.Pause(this);
        UpdatePlayback(this, EventArgs.Empty);
    }

    private void OnPreferenceChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(SystemParameters.ClientAreaAnimation) or nameof(ShellViewModel.SelectedPageKey))
            UpdatePlayback(sender, args);
    }

    private void UpdatePlayback(object? sender, EventArgs args)
    {
        bool play = owner is { IsActive: true, WindowState: not WindowState.Minimized }
            && shell?.SelectedPageKey == "Home" && SystemParameters.ClientAreaAnimation;
        if (playing == play) return;
        playing = play;
        if (play) drift.Resume(this);
        else drift.Pause(this);
    }

    private void OnUnloaded(object sender, RoutedEventArgs args)
    {
        if (owner is null) return;
        owner.Activated -= UpdatePlayback;
        owner.Deactivated -= UpdatePlayback;
        owner.StateChanged -= UpdatePlayback;
        owner = null;
        SystemParameters.StaticPropertyChanged -= OnPreferenceChanged;
        if (shell is not null) shell.PropertyChanged -= OnPreferenceChanged;
        shell = null;
        drift.Remove(this);
        playing = false;
    }
}
