using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Media3D;
using System.Windows.Threading;
using Zapretiks.App.ViewModels;

namespace Zapretiks.App;

public partial class MainWindow : Window
{
    private static readonly TimeSpan PageArrival = TimeSpan.FromMilliseconds(270);
    private static readonly TimeSpan PageDeparture = TimeSpan.FromMilliseconds(120);
    private readonly WheelNavigationGesture wheel = new();
    private ContentControl activePage;
    private ShellViewModel? shell;
    private int presentedPage = -1;
    private int transitionVersion;

    public ScaleTransform WorkspaceScale { get; } = new();

    public MainWindow()
    {
        InitializeComponent();
        PageHost.RenderTransform = new TranslateTransform();
        AlternatePageHost.RenderTransform = new TranslateTransform();
        activePage = PageHost;
        DataContextChanged += OnShellChanged;
        NavigationPanel.SizeChanged += (_, _) => PlaceIndicator(false);
        StateChanged += FitWindowFrame;
        SizeChanged += FitWindowFrame;
        LocationChanged += FitWindowFrame;

        var workArea = SystemParameters.WorkArea;
        Width = Math.Clamp(Width, MinWidth, Math.Max(MinWidth, workArea.Width - 24));
        Height = Math.Clamp(Height, MinHeight, Math.Max(MinHeight, workArea.Height - 24));
    }

    private void FitWindowFrame(object? sender, EventArgs e)
    {
        // WindowChrome draws into the invisible resize frame. When maximized, that
        // frame extends past the monitor's work area, taking the caption buttons with it.
        if (WindowState != WindowState.Maximized || PresentationSource.FromVisual(this) is not HwndSource source)
        {
            Viewport.Margin = default;
            return;
        }

        var work = System.Windows.Forms.Screen.FromHandle(source.Handle).WorkingArea;
        var dpi = VisualTreeHelper.GetDpi(this);
        var start = PointToScreen(new Point());
        var end = PointToScreen(new Point(ActualWidth, ActualHeight));
        Viewport.Margin = new Thickness(
            Math.Max(0, work.Left - start.X) / dpi.DpiScaleX,
            Math.Max(0, work.Top - start.Y) / dpi.DpiScaleY,
            Math.Max(0, end.X - work.Right) / dpi.DpiScaleX,
            Math.Max(0, end.Y - work.Bottom) / dpi.DpiScaleY);
    }

    private void OnViewportChanged(object sender, SizeChangedEventArgs e)
    {
        // WPF already accounts for monitor DPI. Keep the title bar at its native size
        // and leave some of the extra space for more columns and longer lists.
        var space = Math.Min(e.NewSize.Width / 1140, e.NewSize.Height / 720);
        var scale = Math.Round(1 + .6 * Math.Clamp(space - 1, 0, 2), 2);
        WorkspaceScale.ScaleX = WorkspaceScale.ScaleY = scale;
    }

    protected override void OnPreviewMouseWheel(MouseWheelEventArgs e)
    {
        base.OnPreviewMouseWheel(e);

        if (e.Handled || Keyboard.Modifiers != ModifierKeys.None
            || DataContext is not ShellViewModel { CanNavigateWithWheel: true } shell
            || !AllowsPageWheel(e.OriginalSource as DependencyObject))
        {
            wheel.ResetInput();
            return;
        }

        var now = Stopwatch.GetElapsedTime(0);
        var direction = wheel.ReadDirection(e.Delta, now);
        if (direction != 0 && shell.TryNavigateAdjacent(direction))
        {
            wheel.MarkNavigation(now);
            e.Handled = true;
        }
    }

    private bool AllowsPageWheel(DependencyObject? element)
    {
        for (var current = element; current is not null; current = GetParent(current))
        {
            if (current == NavigationBar)
                return true;
            if (current == activePage)
                return shell?.CurrentPage is not LibraryViewModel { IsEditing: true };

            // The wheel belongs to the scroll region even at its first or last row.
            if (current is ScrollViewer { ScrollableHeight: > 0, VerticalScrollBarVisibility: not ScrollBarVisibility.Disabled }
                or ComboBox or TextBoxBase or Slider or ScrollBar or TabItem ||
                current is ButtonBase button && !NavigationBar.IsAncestorOf(button))
                return false;
        }

        return false;
    }

    private static DependencyObject? GetParent(DependencyObject element) => element switch
    {
        Visual or Visual3D => VisualTreeHelper.GetParent(element) ?? LogicalTreeHelper.GetParent(element),
        ContentElement content => ContentOperations.GetParent(content) ?? (content as FrameworkContentElement)?.Parent,
        _ => LogicalTreeHelper.GetParent(element)
    };

    private void OnShellChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (shell is not null)
            shell.PropertyChanged -= OnShellPropertyChanged;

        ++transitionVersion;
        ClearPage(PageHost);
        ClearPage(AlternatePageHost);
        presentedPage = -1;
        activePage = PageHost;
        shell = e.NewValue as ShellViewModel;
        if (shell is null)
            return;

        shell.PropertyChanged += OnShellPropertyChanged;
        PresentPage(shell);
    }

    private void OnShellPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ShellViewModel.CurrentPage) && shell is not null)
            PresentPage(shell);
    }

    private void PresentPage(ShellViewModel model)
    {
        var previousIndex = presentedPage;
        presentedPage = model.CurrentPageIndex;
        PlaceIndicator(previousIndex >= 0);
        var version = ++transitionVersion;
        var previousPage = activePage;
        var nextPage = previousPage == PageHost ? AlternatePageHost : PageHost;
        var moveFocus = previousPage.IsKeyboardFocusWithin;

        if (previousIndex < 0 || !SystemParameters.ClientAreaAnimation)
        {
            ClearPage(nextPage);
            ResetMotion(previousPage);
            ShowPage(previousPage, model);
            if (moveFocus)
                FocusSelectedTab();
            return;
        }

        ClearPage(nextPage);
        ShowPage(nextPage, model);
        activePage = nextPage;
        Panel.SetZIndex(previousPage, 0);
        previousPage.IsHitTestVisible = false;
        KeyboardNavigation.SetTabNavigation(previousPage, KeyboardNavigationMode.None);

        // Keep the actual departing view alive so its scroll position stays visible through the transition.
        var direction = Math.Sign(presentedPage - previousIndex);
        var previousOffset = (TranslateTransform)previousPage.RenderTransform;
        previousOffset.BeginAnimation(TranslateTransform.YProperty,
            Animate(previousOffset.Y, -12 * direction, PageDeparture, EasingMode.EaseOut, FillBehavior.HoldEnd));
        previousPage.BeginAnimation(OpacityProperty,
            Animate(previousPage.Opacity, 0, PageDeparture, EasingMode.EaseOut, FillBehavior.HoldEnd));

        var slide = Animate(17 * direction, 0, PageArrival, EasingMode.EaseOut);
        slide.Completed += (_, _) =>
        {
            if (transitionVersion == version)
                ClearPage(previousPage);
        };
        ((TranslateTransform)nextPage.RenderTransform).BeginAnimation(TranslateTransform.YProperty, slide);
        var reveal = new DoubleAnimationUsingKeyFrames { FillBehavior = FillBehavior.Stop };
        reveal.KeyFrames.Add(new DiscreteDoubleKeyFrame(0, TimeSpan.Zero));
        reveal.KeyFrames.Add(new DiscreteDoubleKeyFrame(0, TimeSpan.FromMilliseconds(44)));
        reveal.KeyFrames.Add(new EasingDoubleKeyFrame(1, TimeSpan.FromMilliseconds(235),
            new CubicEase { EasingMode = EasingMode.EaseOut }));
        nextPage.BeginAnimation(OpacityProperty, reveal);
        if (moveFocus)
            FocusSelectedTab();
    }

    private static void ShowPage(ContentControl page, ShellViewModel model)
    {
        page.Content = model.CurrentPage;
        AutomationProperties.SetName(page, model.PageTitle);
        page.IsHitTestVisible = true;
        KeyboardNavigation.SetTabNavigation(page, KeyboardNavigationMode.Continue);
        Panel.SetZIndex(page, 1);
        page.Visibility = Visibility.Visible;
    }

    private static void ClearPage(ContentControl page)
    {
        page.Visibility = Visibility.Collapsed;
        page.Content = null;
        ResetMotion(page);
    }

    private static void ResetMotion(ContentControl page)
    {
        ((TranslateTransform)page.RenderTransform).BeginAnimation(TranslateTransform.YProperty, null);
        page.BeginAnimation(OpacityProperty, null);
    }

    private static DoubleAnimation Animate(double from, double to, TimeSpan duration, EasingMode easingMode,
        FillBehavior fill = FillBehavior.Stop) => new(from, to, duration)
    {
        EasingFunction = new CubicEase { EasingMode = easingMode },
        FillBehavior = fill
    };

    private void MinimizeWindow(object sender, RoutedEventArgs e) => SystemCommands.MinimizeWindow(this);

    private void ToggleMaximized(object sender, RoutedEventArgs e)
    {
        if (WindowState == WindowState.Maximized)
            SystemCommands.RestoreWindow(this);
        else
            SystemCommands.MaximizeWindow(this);
    }

    private void CloseWindow(object sender, RoutedEventArgs e) => SystemCommands.CloseWindow(this);

    private void FocusOnboarding(object sender, DependencyPropertyChangedEventArgs e)
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (!IsVisible)
                return;

            if (OnboardingOverlay.IsVisible)
                OnboardingChooseButton.Focus();
            else if ((bool)e.OldValue)
                FocusSelectedTab();
        });
    }

    private Button? SelectedTab => NavigationPanel.Children.OfType<Button>()
        .FirstOrDefault(button => Equals(button.CommandParameter, shell?.SelectedPageKey));

    private void FocusSelectedTab() => SelectedTab?.Focus();

    private void PlaceIndicator(bool animate)
    {
        if (SelectedTab is not { ActualHeight: > 0 } tab) return;
        var center = tab.TranslatePoint(new Point(0, tab.ActualHeight / 2), NavigationPanel);
        TabIndicator.MoveTo(center.Y, animate);
    }

    protected override void OnClosed(EventArgs e)
    {
        if (shell is not null)
            shell.PropertyChanged -= OnShellPropertyChanged;
        ++transitionVersion;
        ClearPage(PageHost);
        ClearPage(AlternatePageHost);
        base.OnClosed(e);
    }
}
