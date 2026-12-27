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
    private IntPtr _windowHandle;
    private SubclassProc? _windowSubclassProc;
    private long _suppressAppCommandBackUntilTick;
    private long _suppressAppCommandForwardUntilTick;

    private const uint WM_NCXBUTTONDOWN = 0x00AB;
    private const uint WM_NCXBUTTONUP = 0x00AC;
    private const uint WM_XBUTTONDOWN = 0x020B;
    private const uint WM_XBUTTONUP = 0x020C;
    private const uint WM_APPCOMMAND = 0x0319;
    private const int XBUTTON1 = 0x0001;
    private const int XBUTTON2 = 0x0002;
    private const int APPCOMMAND_BROWSER_BACKWARD = 1;
    private const int APPCOMMAND_BROWSER_FORWARD = 2;
    private static readonly UIntPtr MouseSideButtonSubclassId = (UIntPtr)0x4D454C01;

    private delegate IntPtr SubclassProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam, UIntPtr uIdSubclass, UIntPtr dwRefData);

    [System.Runtime.InteropServices.DllImport("comctl32.dll", SetLastError = true)]
    private static extern bool SetWindowSubclass(IntPtr hWnd, SubclassProc pfnSubclass, UIntPtr uIdSubclass, UIntPtr dwRefData);

    [System.Runtime.InteropServices.DllImport("comctl32.dll", SetLastError = true)]
    private static extern bool RemoveWindowSubclass(IntPtr hWnd, SubclassProc pfnSubclass, UIntPtr uIdSubclass);

    [System.Runtime.InteropServices.DllImport("comctl32.dll")]
    private static extern IntPtr DefSubclassProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam);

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
        MainContent.MouseSideButtonHandled += SuppressNextAppCommand;
        MainContent.TitleBarRegionsChanged += ScheduleUpdateTitleBarPassthroughRegions;
        MainContent.Loaded += (s, e) =>
        {
            if (MainContent.XamlRoot != null)
            {
                MainContent.XamlRoot.Changed += (_, _) => ScheduleUpdateTitleBarPassthroughRegions();
            }
            ScheduleUpdateTitleBarPassthroughRegions();
        };

        // Custom TitleBar setup
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(MainContent.TitleBarElement);

        // Win32 subclassing pro boční tlačítka myši nad vlastním TitleBarem a přes WM_APPCOMMAND
        SetupMouseSideButtonSubclass();
        this.Closed += (s, e) => RemoveMouseSideButtonSubclass();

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
            if (e.DidSizeChange || e.DidPresenterChange || e.DidPositionChange)
            {
                ScheduleUpdateTitleBarPassthroughRegions();
            }
        };
    }

    private void ScheduleUpdateTitleBarPassthroughRegions()
    {
        try
        {
            DispatcherQueue?.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, UpdateTitleBarPassthroughRegions);
        }
        catch { }
    }

    private void UpdateTitleBarPassthroughRegions()
    {
        try
        {
            if (AppWindow == null || MainContent?.XamlRoot == null) return;

            double scale = MainContent.XamlRoot.RasterizationScale;
            var rects = new System.Collections.Generic.List<Windows.Graphics.RectInt32>();
            double titleBarHeight = MainContent.TitleBarElement?.ActualHeight ?? 48.0;

            foreach (var element in MainContent.GetTitleBarInteractiveElements())
            {
                if (element.Visibility != Visibility.Visible || element.ActualWidth <= 0 || element.ActualHeight <= 0)
                    continue;

                var transform = element.TransformToVisual(null);
                var bounds = transform.TransformBounds(new Windows.Foundation.Rect(0, 0, element.ActualWidth, element.ActualHeight));

                bool isSearchBox = ReferenceEquals(element, MainContent.SearchBoxElement);
                double top = isSearchBox ? 0.0 : Math.Max(0.0, bounds.Y - 2.0);
                double height = isSearchBox ? Math.Max(titleBarHeight, bounds.Bottom + 2.0) : (bounds.Height + 4.0);

                int x = Math.Max(0, (int)Math.Floor((bounds.X - 2.0) * scale));
                int y = Math.Max(0, (int)Math.Floor(top * scale));
                int w = (int)Math.Ceiling((bounds.Width + 4.0) * scale);
                int h = (int)Math.Ceiling(height * scale);

                if (w > 0 && h > 0)
                {
                    rects.Add(new Windows.Graphics.RectInt32(x, y, w, h));
                }
            }

            var nonClientInputSrc = Microsoft.UI.Input.InputNonClientPointerSource.GetForWindowId(AppWindow.Id);
            nonClientInputSrc.SetRegionRects(Microsoft.UI.Input.NonClientRegionKind.Passthrough, rects.ToArray());
        }
        catch { }
    }

    public void DisposeTrayIcon()
    {
        RemoveMouseSideButtonSubclass();
        try
        {
            TrayIcon?.Dispose();
        }
        catch { }
    }

    private void SetupMouseSideButtonSubclass()
    {
        try
        {
            _windowHandle = WinRT.Interop.WindowNative.GetWindowHandle(this);
            if (_windowHandle != IntPtr.Zero && _windowSubclassProc == null)
            {
                _windowSubclassProc = WindowSubclassProc;
                SetWindowSubclass(_windowHandle, _windowSubclassProc, MouseSideButtonSubclassId, UIntPtr.Zero);
            }
        }
        catch { }
    }

    private void RemoveMouseSideButtonSubclass()
    {
        try
        {
            if (_windowHandle != IntPtr.Zero && _windowSubclassProc != null)
            {
                RemoveWindowSubclass(_windowHandle, _windowSubclassProc, MouseSideButtonSubclassId);
                _windowSubclassProc = null;
            }
        }
        catch { }
    }

    private void SuppressNextAppCommand(bool isForward)
    {
        long until = Environment.TickCount64 + 600;
        if (isForward)
        {
            _suppressAppCommandForwardUntilTick = until;
        }
        else
        {
            _suppressAppCommandBackUntilTick = until;
        }
    }

    private bool ConsumeSuppressedAppCommand(bool isForward)
    {
        long now = Environment.TickCount64;
        if (isForward)
        {
            if (now <= _suppressAppCommandForwardUntilTick)
            {
                _suppressAppCommandForwardUntilTick = 0;
                return true;
            }
            return false;
        }

        if (now <= _suppressAppCommandBackUntilTick)
        {
            _suppressAppCommandBackUntilTick = 0;
            return true;
        }
        return false;
    }

    private IntPtr WindowSubclassProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam, UIntPtr uIdSubclass, UIntPtr dwRefData)
    {
        try
        {
            if (ViewModel.MouseSideButtonMode != 2)
            {
                if (uMsg == WM_NCXBUTTONDOWN || uMsg == WM_XBUTTONDOWN)
                {
                    int xButton = (int)(((ulong)wParam.ToInt64() >> 16) & 0xFFFF);
                    if (xButton == XBUTTON1 || xButton == XBUTTON2)
                    {
                        bool isForward = xButton == XBUTTON2;
                        if (ViewModel.HandleMouseSideButton(isForward))
                        {
                            SuppressNextAppCommand(isForward);
                            return (IntPtr)1;
                        }
                    }
                }
                else if (uMsg == WM_NCXBUTTONUP || uMsg == WM_XBUTTONUP)
                {
                    int xButton = (int)(((ulong)wParam.ToInt64() >> 16) & 0xFFFF);
                    if (xButton == XBUTTON1 || xButton == XBUTTON2)
                    {
                        SuppressNextAppCommand(xButton == XBUTTON2);
                        return (IntPtr)1;
                    }
                }
                else if (uMsg == WM_APPCOMMAND)
                {
                    int cmd = (int)(((ulong)lParam.ToInt64() >> 16) & 0x0FFF);
                    if (cmd == APPCOMMAND_BROWSER_BACKWARD || cmd == APPCOMMAND_BROWSER_FORWARD)
                    {
                        bool isForward = cmd == APPCOMMAND_BROWSER_FORWARD;
                        if (ConsumeSuppressedAppCommand(isForward))
                        {
                            return (IntPtr)1;
                        }

                        if (ViewModel.HandleMouseSideButton(isForward))
                        {
                            return (IntPtr)1;
                        }
                    }
                }
            }
        }
        catch { }

        return DefSubclassProc(hWnd, uMsg, wParam, lParam);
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
