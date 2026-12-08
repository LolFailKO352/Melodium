using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Text;
using CommunityToolkit.Mvvm.Input;
using Melodium.Services;
using Melodium.ViewModels;

namespace Melodium;

public sealed partial class MainWindow : Window
{
    public MainViewModel ViewModel { get; }
    public IRelayCommand ToggleWindowVisibilityCommand { get; }
    public IRelayCommand ExitApplicationCommand { get; }
    public IRelayCommand PlayPauseCommand { get; }
    public IRelayCommand PlayNextSongCommand { get; }
    public IRelayCommand PlayPreviousSongCommand { get; }

    private Action? _updateTrayStateAction;

    public MainWindow(MainViewModel viewModel)
    {
        ViewModel = viewModel;
        ToggleWindowVisibilityCommand = new RelayCommand(ToggleWindowVisibility);
        ExitApplicationCommand = new RelayCommand(() => App.ExitApplication());
        PlayPauseCommand = new RelayCommand(() => ViewModel.PlayPauseCommand.Execute(null));
        PlayNextSongCommand = new RelayCommand(() => ViewModel.PlayNextSongCommand.Execute(null));
        PlayPreviousSongCommand = new RelayCommand(() => ViewModel.PlayPreviousSongCommand.Execute(null));

        this.InitializeComponent();

        SetupTrayIcon();

        // Assign ViewModel DataContext
        MainContent.DataContext = ViewModel;

        // Custom TitleBar setup
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(MainContent.TitleBarElement);

        // Window size
        AppWindow.Resize(new Windows.Graphics.SizeInt32(1280, 800));

        // Close to tray logic
        AppWindow.Closing += (s, e) =>
        {
            ViewModel.SavePlaybackSession();

            if (App.IsExiting)
            {
                // Application is already exiting; allow window to close without cancelling
                return;
            }

            if (!ViewModel.IsCloseToTrayEnabled || System.Diagnostics.Debugger.IsAttached)
            {
                e.Cancel = true;
                App.ExitApplication();
            }
            else
            {
                e.Cancel = true;
                AppWindow.Hide();
            }
        };

        AppWindow.Changed += (s, e) =>
        {
            _updateTrayStateAction?.Invoke();
        };
    }

    public void DisposeTrayIcon()
    {
        try
        {
            TrayIcon?.Dispose();
        }
        catch { }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    private const int SW_RESTORE = 9;

    public void BringToForeground()
    {
        try
        {
            if (!AppWindow.IsVisible)
            {
                AppWindow.Show();
            }

            Activate();

            var hWnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            if (hWnd != IntPtr.Zero)
            {
                ShowWindow(hWnd, SW_RESTORE);
                SetForegroundWindow(hWnd);
            }

            _updateTrayStateAction?.Invoke();
            _ = ViewModel.OnWindowResumedAsync();
        }
        catch { }
    }

    public void ToggleWindowVisibility()
    {
        if (AppWindow.IsVisible)
        {
            AppWindow.Hide();
        }
        else
        {
            AppWindow.Show();
            Activate();
            _ = ViewModel.OnWindowResumedAsync();
        }
        _updateTrayStateAction?.Invoke();
    }

    private void OnTrayPlayPauseClick(object sender, RoutedEventArgs e)
    {
        ViewModel.PlayPauseCommand.Execute(null);
    }

    private void OnTrayNextClick(object sender, RoutedEventArgs e)
    {
        ViewModel.PlayNextSongCommand.Execute(null);
    }

    private void OnTrayPreviousClick(object sender, RoutedEventArgs e)
    {
        ViewModel.PlayPreviousSongCommand.Execute(null);
    }

    private void OnTrayShowHideClick(object sender, RoutedEventArgs e)
    {
        ToggleWindowVisibility();
    }

    private void OnTrayExitClick(object sender, RoutedEventArgs e)
    {
        App.ExitApplication();
    }

    private void SetupTrayIcon()
    {
        try
        {
            var flyout = new MenuFlyout();

            // Styl Windows 11 Fluent pro MenuFlyoutPresenter
            var presenterStyle = new Style(typeof(MenuFlyoutPresenter));
            presenterStyle.Setters.Add(new Setter(Control.CornerRadiusProperty, new CornerRadius(8)));
            presenterStyle.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(4, 6, 4, 6)));
            presenterStyle.Setters.Add(new Setter(FrameworkElement.MinWidthProperty, 240.0));
            presenterStyle.Setters.Add(new Setter(Control.BackgroundProperty, new SolidColorBrush(Windows.UI.Color.FromArgb(245, 30, 30, 30))));
            presenterStyle.Setters.Add(new Setter(Control.BorderBrushProperty, new SolidColorBrush(Windows.UI.Color.FromArgb(40, 255, 255, 255))));
            presenterStyle.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(1)));
            flyout.MenuFlyoutPresenterStyle = presenterStyle;

            void ApplyWin11ItemStyle(MenuFlyoutItem item)
            {
                item.CornerRadius = new CornerRadius(4);
                item.Height = 36;
                item.Margin = new Thickness(0, 1, 0, 1);
                item.FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");
                item.FontSize = 13;
            }

            // 1. Záhlaví – aktuální skladba nebo brand aplikace
            var headerIcon = new FontIcon
            {
                Glyph = "\uE8D6",
                FontSize = 15,
                FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets")
            };
            var headerItem = new MenuFlyoutItem
            {
                Text = "Melodium 🎶",
                Icon = headerIcon,
                IsEnabled = false,
                FontWeight = FontWeights.SemiBold
            };
            ApplyWin11ItemStyle(headerItem);
            flyout.Items.Add(headerItem);

            flyout.Items.Add(new MenuFlyoutSeparator());

            // 2. Přehrát / Pozastavit
            var playPauseIcon = new FontIcon
            {
                Glyph = "\uE768",
                FontSize = 15,
                FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets")
            };
            var playPauseItem = new MenuFlyoutItem
            {
                Text = Loc.Instance.TextPlayPause ?? "Přehrát / Pozastavit",
                Icon = playPauseIcon,
                Command = PlayPauseCommand
            };
            playPauseItem.Click += OnTrayPlayPauseClick;
            ApplyWin11ItemStyle(playPauseItem);
            flyout.Items.Add(playPauseItem);

            // 3. Další skladba
            var nextItem = new MenuFlyoutItem
            {
                Text = Loc.Instance.TextNextSong ?? "Další skladba",
                Icon = new FontIcon
                {
                    Glyph = "\uE893",
                    FontSize = 15,
                    FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets")
                },
                Command = PlayNextSongCommand
            };
            nextItem.Click += OnTrayNextClick;
            ApplyWin11ItemStyle(nextItem);
            flyout.Items.Add(nextItem);

            // 4. Předchozí skladba
            var prevItem = new MenuFlyoutItem
            {
                Text = Loc.Instance.TextPreviousSong ?? "Předchozí skladba",
                Icon = new FontIcon
                {
                    Glyph = "\uE892",
                    FontSize = 15,
                    FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets")
                },
                Command = PlayPreviousSongCommand
            };
            prevItem.Click += OnTrayPreviousClick;
            ApplyWin11ItemStyle(prevItem);
            flyout.Items.Add(prevItem);

            flyout.Items.Add(new MenuFlyoutSeparator());

            // 5. Zobrazit / Skrýt okno
            var showHideIcon = new FontIcon
            {
                Glyph = "\uE737",
                FontSize = 15,
                FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets")
            };
            var showHideItem = new MenuFlyoutItem
            {
                Text = Loc.Instance.TextShowHideWindow ?? "Zobrazit / Skrýt okno",
                Icon = showHideIcon,
                Command = ToggleWindowVisibilityCommand
            };
            showHideItem.Click += OnTrayShowHideClick;
            ApplyWin11ItemStyle(showHideItem);
            flyout.Items.Add(showHideItem);

            flyout.Items.Add(new MenuFlyoutSeparator());

            // 6. Ukončit aplikaci
            var exitItem = new MenuFlyoutItem
            {
                Text = Loc.Instance.TextExitButton ?? "Ukončit aplikaci",
                Icon = new FontIcon
                {
                    Glyph = "\uE711",
                    FontSize = 15,
                    FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets")
                },
                Command = ExitApplicationCommand
            };
            exitItem.Click += OnTrayExitClick;
            ApplyWin11ItemStyle(exitItem);
            flyout.Items.Add(exitItem);

            _updateTrayStateAction = () =>
            {
                MainThread.BeginInvokeOnMainThread(() =>
                {
                    if (ViewModel.CurrentSong != null)
                    {
                        string stateTag = ViewModel.IsPlaying ? "▶ " : "⏸ ";
                        headerItem.Text = $"{stateTag}{ViewModel.CurrentSong.Title}";
                        headerIcon.Glyph = ViewModel.IsPlaying ? "\uE767" : "\uE768";
                        TrayIcon.ToolTipText = $"Melodium — {ViewModel.CurrentSong.Title} ({ViewModel.CurrentSong.Artist})";
                    }
                    else
                    {
                        headerItem.Text = "Melodium 🎶";
                        headerIcon.Glyph = "\uE8D6";
                        TrayIcon.ToolTipText = "Melodium";
                    }

                    playPauseIcon.Glyph = ViewModel.IsPlaying ? "\uE769" : "\uE768";
                    playPauseItem.Text = ViewModel.IsPlaying ? "Pozastavit" : (Loc.Instance.TextPlayPause ?? "Přehrát");

                    showHideIcon.Glyph = AppWindow.IsVisible ? "\uE89B" : "\uE737";
                    showHideItem.Text = AppWindow.IsVisible ? "Skrýt Melodium" : "Zobrazit Melodium";

                    nextItem.Text = Loc.Instance.TextNextSong ?? "Další skladba";
                    prevItem.Text = Loc.Instance.TextPreviousSong ?? "Předchozí skladba";
                    exitItem.Text = Loc.Instance.TextExitButton ?? "Ukončit aplikaci";
                });
            };

            flyout.Opening += (s, e) => _updateTrayStateAction();

            ViewModel.PropertyChanged += (s, e) =>
            {
                if (e.PropertyName == nameof(ViewModel.IsPlaying) || e.PropertyName == nameof(ViewModel.CurrentSong))
                {
                    _updateTrayStateAction();
                }
            };

            Loc.Instance.PropertyChanged += (s, e) => _updateTrayStateAction();

            _updateTrayStateAction();

            TrayIcon.ContextFlyout = flyout;
        }
        catch (Exception ex)
        {
            CrashLoggerService.LogCrash(ex, "MainWindow.SetupTrayIcon");
        }
    }
}
