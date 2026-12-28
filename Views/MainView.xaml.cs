using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Composition;
using Microsoft.Graphics.Canvas.Effects;
using Microsoft.Web.WebView2.Core;
using Melodium.Models;
using Melodium.Services;
using Melodium.ViewModels;

namespace Melodium.Views;

public sealed partial class MainView : UserControl
{
    public MainViewModel ViewModel => (MainViewModel)DataContext;
    public Grid TitleBarElement => AppTitleBar;
    public AutoSuggestBox SearchBoxElement => SearchBox;
    public event Action<bool>? MouseSideButtonHandled;
    public event Action? TitleBarRegionsChanged;
    private bool _globalInputHandlersAttached;

    public IEnumerable<FrameworkElement> GetTitleBarInteractiveElements()
    {
        if (ViewModel?.IsFullScreenPlayerVisible == true)
        {
            if (FullScreenCloseButton != null) yield return FullScreenCloseButton;
            yield break;
        }

        if (TitleBarNavButtons != null) yield return TitleBarNavButtons;
        if (SearchBox != null) yield return SearchBox;
        if (TitleBarAccountButton != null) yield return TitleBarAccountButton;
    }

    public MainView()
    {
        this.InitializeComponent();

        this.Loaded += (s, e) =>
        {
            if (AuthWebViewHost != null && App.Services?.GetService(typeof(WebViewAuthService)) is WebViewAuthService authSvc)
            {
                authSvc.AttachHost(AuthWebViewHost);
            }

            SetupBlurEffect();
            SyncNavSelection(ViewModel?.CurrentView ?? "Home");

            if (!_globalInputHandlersAttached)
            {
                _globalInputHandlersAttached = true;

                // Mouse wheel volume control (2% steps) for volume bar and fullscreen album art
                BottomVolumeControlGroup?.AddHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler(OnVolumePointerWheelChanged), true);
                FullScreenAlbumArtContainer?.AddHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler(OnVolumePointerWheelChanged), true);

                // Keyboard shortcuts (Escape, F5, Back/Forward, Alt+Left/Right) & Mouse side buttons (XButton1/XButton2)
                this.AddHandler(UIElement.KeyDownEvent, new KeyEventHandler(OnMainViewKeyDown), true);
                this.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(OnMainViewPointerPressed), true);
                this.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(OnMainViewPointerReleased), true);

                // Keep TitleBar passthrough regions synchronized so SearchBox supports mouse text selection
                if (AppTitleBar != null) AppTitleBar.SizeChanged += (_, _) => TitleBarRegionsChanged?.Invoke();
                if (SearchBox != null) SearchBox.SizeChanged += (_, _) => TitleBarRegionsChanged?.Invoke();
            }

            TitleBarRegionsChanged?.Invoke();

            // Initialize fullscreen player animations and initial state
            InitFullScreenAnimations();
            OnFullScreenVisibilityChanged(ViewModel?.IsFullScreenPlayerVisible ?? false, immediate: true);

            if (ViewModel != null)
            {
                ViewModel.ActiveLyricChanged += OnActiveLyricChanged;
                ViewModel.PropertyChanged += (sender, args) =>
                {
                    if (args.PropertyName == nameof(MainViewModel.CurrentView))
                    {
                        MainThread.BeginInvokeOnMainThread(() =>
                        {
                            SyncNavSelection(ViewModel.CurrentView);
                        });
                    }
                    else if (args.PropertyName == nameof(MainViewModel.IsFullScreenPlayerVisible))
                    {
                        MainThread.BeginInvokeOnMainThread(() =>
                        {
                            OnFullScreenVisibilityChanged(ViewModel.IsFullScreenPlayerVisible);
                            TitleBarRegionsChanged?.Invoke();
                        });
                    }
                    else if (args.PropertyName == nameof(MainViewModel.HeroSpotlightIndex))
                    {
                        MainThread.BeginInvokeOnMainThread(() =>
                        {
                            if (ViewModel != null && ViewModel.HeroSpotlightIndex != _lastHeroIndex)
                            {
                                int current = ViewModel.HeroSpotlightIndex;
                                double offset = current > _lastHeroIndex ? 55 : -55;
                                _lastHeroIndex = current;
                                AnimateHeroSpotlight(offset);
                            }
                        });
                    }
                };
            }
        };
    }

    private void SyncNavSelection(string? viewName)
    {
        if (TitleBarBackButton != null && ViewModel != null)
        {
            TitleBarBackButton.IsEnabled = ViewModel.CanGoBack;
        }
        if (TitleBarForwardButton != null && ViewModel != null)
        {
            TitleBarForwardButton.IsEnabled = ViewModel.CanGoForward;
        }
    }

    private async void OnNavHomeClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel == null) return;
        if (ViewModel.CurrentView == "Home")
        {
            AnimateReloadIcon(TitleBarReloadIconRotation);
            AnimateReloadIcon(HomeReloadIconRotation);
            await ViewModel.RefreshHomeAsync();
        }
        else
        {
            ViewModel.NavigateCommand.Execute("Home");
        }
    }
    private void OnNavExploreClick(object sender, RoutedEventArgs e) => ViewModel?.NavigateCommand.Execute("Explore");
    private void OnNavProfileClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel == null) return;
        if (ViewModel.IsLoggedIn)
        {
            ViewModel.NavigateCommand.Execute("Profile");
        }
        else
        {
            OpenLoginWindow();
        }
    }
    private void OnNavLibraryClick(object sender, RoutedEventArgs e) => ViewModel?.NavigateCommand.Execute("Library");
    private void OnNavSettingsClick(object sender, RoutedEventArgs e) => ViewModel?.NavigateCommand.Execute("Settings");
    private void OnNavWhatsNewClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel != null)
        {
            ViewModel.NavigateCommand.Execute("Settings");
            _ = ViewModel.CheckForUpdatesCommand.ExecuteAsync(null);
        }
    }

    private void OnTitleBarBackClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel != null)
        {
            ViewModel.GoBackCommand.Execute(null);
            SyncNavSelection(ViewModel.CurrentView);
        }
    }

    private void OnTitleBarForwardClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel != null)
        {
            ViewModel.GoForwardCommand.Execute(null);
            SyncNavSelection(ViewModel.CurrentView);
        }
    }

    private void OnActiveLyricChanged(LyricLineModel activeLine)
    {
        MainThread.BeginInvokeOnMainThread(() =>
        {
            try
            {
                if (LyricsItemsRepeater == null || LyricsScrollViewer == null) return;
                var index = ViewModel?.LyricsLines.IndexOf(activeLine) ?? -1;
                if (index >= 0)
                {
                    var element = LyricsItemsRepeater.GetOrCreateElement(index);
                    element?.StartBringIntoView(new BringIntoViewOptions
                    {
                        VerticalAlignmentRatio = 0.4,
                        AnimationDesired = true
                    });
                }
            }
            catch { }
        });
    }

    private void OnLyricLineClick(object sender, RoutedEventArgs e)
    {
        var element = sender as FrameworkElement;
        var line = element?.Tag as LyricLineModel ?? element?.DataContext as LyricLineModel;
        if (line != null && ViewModel != null)
        {
            ViewModel.SeekToLyricCommand.Execute(line);
        }
    }

    private void OnShowQueueClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel != null && ViewModel.IsKaraokeMode)
        {
            _ = ViewModel.ToggleKaraokeModeCommand.ExecuteAsync(null);
        }
    }

    private void OnShowLyricsClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel != null && !ViewModel.IsKaraokeMode)
        {
            _ = ViewModel.ToggleKaraokeModeCommand.ExecuteAsync(null);
        }
    }

    private Storyboard? _openFullScreenStoryboard;
    private Storyboard? _closeFullScreenStoryboard;
    private bool _isBlurSetup = false;

    private void EnsureBlurEffect()
    {
        if (_isBlurSetup) return;
        SetupBlurEffect();
    }

    private void InitFullScreenAnimations()
    {
        if (_openFullScreenStoryboard != null && _closeFullScreenStoryboard != null) return;
        if (FullScreenOverlay == null || FullScreenTransform == null) return;

        var easeOut = new CircleEase { EasingMode = EasingMode.EaseOut };
        var easeIn = new CircleEase { EasingMode = EasingMode.EaseIn };

        // Open animation: fast fade in (0 -> 1) and slide up (60 -> 0) with circular deceleration
        _openFullScreenStoryboard = new Storyboard();

        var openOpacity = new DoubleAnimation
        {
            From = 0.0,
            To = 1.0,
            Duration = new Duration(TimeSpan.FromMilliseconds(220)),
            EasingFunction = easeOut
        };
        Storyboard.SetTarget(openOpacity, FullScreenOverlay);
        Storyboard.SetTargetProperty(openOpacity, "Opacity");
        _openFullScreenStoryboard.Children.Add(openOpacity);

        var openSlide = new DoubleAnimation
        {
            From = 60.0,
            To = 0.0,
            Duration = new Duration(TimeSpan.FromMilliseconds(260)),
            EasingFunction = easeOut
        };
        Storyboard.SetTarget(openSlide, FullScreenTransform);
        Storyboard.SetTargetProperty(openSlide, "Y");
        _openFullScreenStoryboard.Children.Add(openSlide);

        // Close animation: fade out (1 -> 0) and slide down (0 -> 60) with circular acceleration
        _closeFullScreenStoryboard = new Storyboard();

        var closeOpacity = new DoubleAnimation
        {
            To = 0.0,
            Duration = new Duration(TimeSpan.FromMilliseconds(180)),
            EasingFunction = easeIn
        };
        Storyboard.SetTarget(closeOpacity, FullScreenOverlay);
        Storyboard.SetTargetProperty(closeOpacity, "Opacity");
        _closeFullScreenStoryboard.Children.Add(closeOpacity);

        var closeSlide = new DoubleAnimation
        {
            To = 60.0,
            Duration = new Duration(TimeSpan.FromMilliseconds(180)),
            EasingFunction = easeIn
        };
        Storyboard.SetTarget(closeSlide, FullScreenTransform);
        Storyboard.SetTargetProperty(closeSlide, "Y");
        _closeFullScreenStoryboard.Children.Add(closeSlide);

        _closeFullScreenStoryboard.Completed += (s, e) =>
        {
            if (ViewModel?.IsFullScreenPlayerVisible == false)
            {
                FullScreenOverlay.Visibility = Visibility.Collapsed;
                FullScreenOverlay.Opacity = 0.0;
                if (FullScreenTransform != null)
                {
                    FullScreenTransform.Y = 0.0;
                }
            }
        };
    }

    private void OnFullScreenVisibilityChanged(bool isVisible, bool immediate = false)
    {
        if (FullScreenOverlay == null) return;

        if (isVisible)
        {
            _closeFullScreenStoryboard?.Stop();

            InitFullScreenAnimations();
            EnsureBlurEffect();

            FullScreenOverlay.Visibility = Visibility.Visible;

            if (immediate)
            {
                FullScreenOverlay.Opacity = 1.0;
                if (FullScreenTransform != null) FullScreenTransform.Y = 0.0;
            }
            else
            {
                _openFullScreenStoryboard?.Begin();
            }
        }
        else
        {
            _openFullScreenStoryboard?.Stop();

            if (immediate || FullScreenOverlay.Visibility != Visibility.Visible)
            {
                FullScreenOverlay.Visibility = Visibility.Collapsed;
                FullScreenOverlay.Opacity = 0.0;
                if (FullScreenTransform != null) FullScreenTransform.Y = 0.0;
            }
            else
            {
                InitFullScreenAnimations();
                _closeFullScreenStoryboard?.Begin();
            }
        }
    }

    private void OnMainViewPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (ViewModel == null) return;

        var props = e.GetCurrentPoint(this).Properties;
        if (props.PointerUpdateKind == PointerUpdateKind.XButton1Pressed)
        {
            if (ViewModel.HandleMouseSideButton(isForward: false))
            {
                MouseSideButtonHandled?.Invoke(false);
                e.Handled = true;
            }
        }
        else if (props.PointerUpdateKind == PointerUpdateKind.XButton2Pressed)
        {
            if (ViewModel.HandleMouseSideButton(isForward: true))
            {
                MouseSideButtonHandled?.Invoke(true);
                e.Handled = true;
            }
        }
    }

    private void OnMainViewPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (ViewModel == null || ViewModel.MouseSideButtonMode == 2) return;

        var props = e.GetCurrentPoint(this).Properties;
        if (props.PointerUpdateKind == PointerUpdateKind.XButton1Released)
        {
            MouseSideButtonHandled?.Invoke(false);
            e.Handled = true;
        }
        else if (props.PointerUpdateKind == PointerUpdateKind.XButton2Released)
        {
            MouseSideButtonHandled?.Invoke(true);
            e.Handled = true;
        }
    }

    private void OnMainViewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Escape)
        {
            if (ViewModel != null && ViewModel.IsFullScreenPlayerVisible)
            {
                ViewModel.IsFullScreenPlayerVisible = false;
                e.Handled = true;
            }
        }
        else if (e.Key == Windows.System.VirtualKey.F5)
        {
            if (ViewModel != null)
            {
                AnimateReloadIcon(TitleBarReloadIconRotation);
                AnimateReloadIcon(HomeReloadIconRotation);
                _ = ViewModel.RefreshCurrentViewAsync();
                e.Handled = true;
            }
        }
        else if (e.Key == Windows.System.VirtualKey.GoBack)
        {
            if (ViewModel != null)
            {
                if (ViewModel.IsFullScreenPlayerVisible)
                {
                    ViewModel.IsFullScreenPlayerVisible = false;
                }
                else if (ViewModel.CanGoBack)
                {
                    ViewModel.GoBackCommand.Execute(null);
                }
                MouseSideButtonHandled?.Invoke(false);
                e.Handled = true;
            }
        }
        else if (e.Key == Windows.System.VirtualKey.GoForward)
        {
            if (ViewModel != null)
            {
                if (!ViewModel.IsFullScreenPlayerVisible && ViewModel.CanGoForward)
                {
                    ViewModel.GoForwardCommand.Execute(null);
                }
                MouseSideButtonHandled?.Invoke(true);
                e.Handled = true;
            }
        }
        else if (e.Key == Windows.System.VirtualKey.Left || e.Key == Windows.System.VirtualKey.Right)
        {
            bool isAltDown = InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Menu).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
            bool isCtrlDown = InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Control).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
            bool isShiftDown = InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Shift).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

            if (isAltDown && !isCtrlDown && !isShiftDown && ViewModel != null)
            {
                if (e.Key == Windows.System.VirtualKey.Left)
                {
                    if (ViewModel.IsFullScreenPlayerVisible)
                    {
                        ViewModel.IsFullScreenPlayerVisible = false;
                    }
                    else if (ViewModel.CanGoBack)
                    {
                        ViewModel.GoBackCommand.Execute(null);
                    }
                    e.Handled = true;
                }
                else if (!ViewModel.IsFullScreenPlayerVisible && ViewModel.CanGoForward)
                {
                    ViewModel.GoForwardCommand.Execute(null);
                    e.Handled = true;
                }
            }
        }
    }

    private void SetupBlurEffect()
    {
        try
        {
            _isBlurSetup = true;
            var hostVisual = ElementCompositionPreview.GetElementVisual(BlurOverlay);
            var compositor = hostVisual.Compositor;

            var blurEffect = new GaussianBlurEffect
            {
                Name = "Blur",
                BlurAmount = 60.0f,
                BorderMode = EffectBorderMode.Hard,
                Optimization = EffectOptimization.Speed,
                Source = new CompositionEffectSourceParameter("backdrop")
            };

            var factory = compositor.CreateEffectFactory(blurEffect);
            var brush = factory.CreateBrush();
            brush.SetSourceParameter("backdrop", compositor.CreateBackdropBrush());

            var sprite = compositor.CreateSpriteVisual();
            sprite.Brush = brush;

            var bindSize = compositor.CreateExpressionAnimation("host.Size");
            bindSize.SetReferenceParameter("host", hostVisual);
            sprite.StartAnimation("Size", bindSize);

            ElementCompositionPreview.SetElementChildVisual(BlurOverlay, sprite);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Chyba při aplikaci blur efektu: {ex.Message}");
        }
    }


    private System.Threading.CancellationTokenSource? _searchSuggestCts;

    private void SearchBox_QuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        _searchSuggestCts?.Cancel();
        sender.IsSuggestionListOpen = false;

        if (ViewModel == null) return;

        if (args.ChosenSuggestion is SearchSuggestionModel chosen)
        {
            if (chosen.Kind == SearchSuggestionKind.Song && chosen.Song != null)
            {
                ViewModel.RecordRecentSearch(chosen.QueryText);
                _ = ViewModel.PlaySongCommand.ExecuteAsync(chosen.Song);
                return;
            }
            if (chosen.Kind == SearchSuggestionKind.Artist && chosen.Artist != null)
            {
                ViewModel.RecordRecentSearch(chosen.QueryText);
                _ = ViewModel.OpenArtistCommand.ExecuteAsync(chosen.Artist);
                return;
            }
            if (chosen.Kind == SearchSuggestionKind.Album && chosen.Album != null)
            {
                ViewModel.RecordRecentSearch(chosen.QueryText);
                _ = ViewModel.OpenAlbumCommand.ExecuteAsync(chosen.Album);
                return;
            }
            if (chosen.Kind == SearchSuggestionKind.Playlist && chosen.Playlist != null)
            {
                ViewModel.RecordRecentSearch(chosen.QueryText);
                _ = ViewModel.OpenPlaylistCommand.ExecuteAsync(chosen.Playlist);
                return;
            }

            ExecuteSearch(chosen.QueryText);
            return;
        }

        string query = !string.IsNullOrWhiteSpace(args.QueryText) ? args.QueryText : sender.Text;
        ExecuteSearch(query);
    }

    private void SearchBox_SuggestionChosen(AutoSuggestBox sender, AutoSuggestBoxSuggestionChosenEventArgs args)
    {
        // UpdateTextOnSelect="True" + TextMemberPath="QueryText" synchronizuje text při šipkách nahoru/dolů bez spuštění vyhledávání.
    }

    private async void SearchBox_GotFocus(object sender, RoutedEventArgs e)
    {
        if (ViewModel == null || SearchBox == null) return;

        // Otevřít návrhy historie při kliknutí do prázdného pole (pokud v poli již je text, neotevíráme popup při kliknutí, aby nic nerušilo označování textu myší)
        if (!string.IsNullOrWhiteSpace(SearchBox.Text)) return;

        _searchSuggestCts?.Cancel();
        var cts = new System.Threading.CancellationTokenSource();
        _searchSuggestCts = cts;

        try
        {
            await Task.Delay(80, cts.Token);
            if (cts.Token.IsCancellationRequested || SearchBox.FocusState == FocusState.Unfocused || !string.IsNullOrWhiteSpace(SearchBox.Text))
                return;

            int count = await ViewModel.UpdateSearchSuggestionsAsync(string.Empty, cts.Token);
            if (!cts.Token.IsCancellationRequested && SearchBox.FocusState != FocusState.Unfocused && string.IsNullOrWhiteSpace(SearchBox.Text))
            {
                SearchBox.IsSuggestionListOpen = count > 0;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SearchBox_GotFocus] Exception: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private async void SearchBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason != AutoSuggestionBoxTextChangeReason.UserInput || ViewModel == null) return;

        _searchSuggestCts?.Cancel();
        var cts = new System.Threading.CancellationTokenSource();
        _searchSuggestCts = cts;

        string currentText = sender.Text ?? string.Empty;

        try
        {
            // Krátký debounce (150 ms) pro svižný našeptávač při psaní bez spouštění plného vyhledávání
            await Task.Delay(string.IsNullOrWhiteSpace(currentText) ? 60 : 150, cts.Token);
            if (cts.Token.IsCancellationRequested) return;

            int count = await ViewModel.UpdateSearchSuggestionsAsync(currentText, cts.Token);
            if (!cts.Token.IsCancellationRequested && sender.FocusState != FocusState.Unfocused)
            {
                sender.IsSuggestionListOpen = count > 0;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SearchBox_TextChanged] Exception: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private void ExecuteSearch(string? query)
    {
        if (string.IsNullOrWhiteSpace(query) || ViewModel == null) return;
        _searchSuggestCts?.Cancel();
        if (SearchBox != null) SearchBox.IsSuggestionListOpen = false;
        ViewModel.SearchQuery = query.Trim();
        ViewModel.PerformSearchCommand.Execute(null);

    }

    private void OnBackToHomeClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel != null)
        {
            ViewModel.NavigateCommand.Execute("Home");
            SyncNavSelection("Home");
        }
    }

    private Storyboard? _heroStoryboard;
    private int _lastHeroIndex = 0;
    private Storyboard? _trendingSongsStoryboard;
    private Storyboard? _trendingAlbumsStoryboard;

    private void AnimateHeroSpotlight(double fromOffset)
    {
        if (HeroSpotlightSlideContent == null || HeroSpotlightTransform == null) return;

        _heroStoryboard?.Stop();
        _heroStoryboard = new Storyboard();

        var easeOut = new CircleEase { EasingMode = EasingMode.EaseOut };

        var slideAnim = new DoubleAnimation
        {
            From = fromOffset,
            To = 0,
            Duration = new Duration(TimeSpan.FromMilliseconds(230)),
            EasingFunction = easeOut
        };
        Storyboard.SetTarget(slideAnim, HeroSpotlightTransform);
        Storyboard.SetTargetProperty(slideAnim, "X");
        _heroStoryboard.Children.Add(slideAnim);

        var opacityAnim = new DoubleAnimation
        {
            From = 0.0,
            To = 1.0,
            Duration = new Duration(TimeSpan.FromMilliseconds(200)),
            EasingFunction = easeOut
        };
        Storyboard.SetTarget(opacityAnim, HeroSpotlightSlideContent);
        Storyboard.SetTargetProperty(opacityAnim, "Opacity");
        _heroStoryboard.Children.Add(opacityAnim);

        _heroStoryboard.Begin();
    }

    private void AnimateTrendingSongs(double fromOffset)
    {
        if (TrendingSongsContainer == null || TrendingSongsTransform == null) return;

        _trendingSongsStoryboard?.Stop();
        _trendingSongsStoryboard = new Storyboard();

        var easeOut = new CircleEase { EasingMode = EasingMode.EaseOut };

        var slideAnim = new DoubleAnimation
        {
            From = fromOffset,
            To = 0,
            Duration = new Duration(TimeSpan.FromMilliseconds(210)),
            EasingFunction = easeOut
        };
        Storyboard.SetTarget(slideAnim, TrendingSongsTransform);
        Storyboard.SetTargetProperty(slideAnim, "X");
        _trendingSongsStoryboard.Children.Add(slideAnim);

        var opacityAnim = new DoubleAnimation
        {
            From = 0.0,
            To = 1.0,
            Duration = new Duration(TimeSpan.FromMilliseconds(180)),
            EasingFunction = easeOut
        };
        Storyboard.SetTarget(opacityAnim, TrendingSongsContainer);
        Storyboard.SetTargetProperty(opacityAnim, "Opacity");
        _trendingSongsStoryboard.Children.Add(opacityAnim);

        _trendingSongsStoryboard.Begin();
    }

    private void AnimateTrendingAlbums(double fromOffset)
    {
        if (TrendingAlbumsContainer == null || TrendingAlbumsTransform == null) return;

        _trendingAlbumsStoryboard?.Stop();
        _trendingAlbumsStoryboard = new Storyboard();

        var easeOut = new CircleEase { EasingMode = EasingMode.EaseOut };

        var slideAnim = new DoubleAnimation
        {
            From = fromOffset,
            To = 0,
            Duration = new Duration(TimeSpan.FromMilliseconds(210)),
            EasingFunction = easeOut
        };
        Storyboard.SetTarget(slideAnim, TrendingAlbumsTransform);
        Storyboard.SetTargetProperty(slideAnim, "X");
        _trendingAlbumsStoryboard.Children.Add(slideAnim);

        var opacityAnim = new DoubleAnimation
        {
            From = 0.0,
            To = 1.0,
            Duration = new Duration(TimeSpan.FromMilliseconds(180)),
            EasingFunction = easeOut
        };
        Storyboard.SetTarget(opacityAnim, TrendingAlbumsContainer);
        Storyboard.SetTargetProperty(opacityAnim, "Opacity");
        _trendingAlbumsStoryboard.Children.Add(opacityAnim);

        _trendingAlbumsStoryboard.Begin();
    }

    private void AnimateReloadIcon(RotateTransform? transform)
    {
        if (transform == null) return;
        var anim = new DoubleAnimation
        {
            From = 0,
            To = 360,
            Duration = new Duration(TimeSpan.FromMilliseconds(650)),
            EasingFunction = new CircleEase { EasingMode = EasingMode.EaseOut }
        };
        var sb = new Storyboard();
        Storyboard.SetTarget(anim, transform);
        Storyboard.SetTargetProperty(anim, "Angle");
        sb.Children.Add(anim);
        sb.Begin();
    }

    private async void OnHomeReloadButtonClick(object sender, RoutedEventArgs e)
    {
        AnimateReloadIcon(HomeReloadIconRotation);
        AnimateReloadIcon(TitleBarReloadIconRotation);
        if (ViewModel != null)
        {
            await ViewModel.RefreshHomeAsync();
        }
    }

    private async void OnTitleBarReloadClick(object sender, RoutedEventArgs e)
    {
        AnimateReloadIcon(TitleBarReloadIconRotation);
        AnimateReloadIcon(HomeReloadIconRotation);
        if (ViewModel != null)
        {
            await ViewModel.RefreshCurrentViewAsync();
        }
    }

    #region Mood Pills Navigation (HorizontalCarousel without nested ScrollViewer)
    private void UpdateMoodPillsNavButtons()
    {
        if (MoodPillsCarousel == null || MoodPillsPrevBtn == null || MoodPillsNextBtn == null) return;

        if (!MoodPillsCarousel.HasOverflow)
        {
            MoodPillsPrevBtn.Visibility = Visibility.Collapsed;
            MoodPillsNextBtn.Visibility = Visibility.Collapsed;
            return;
        }

        MoodPillsPrevBtn.Visibility = Visibility.Visible;
        MoodPillsNextBtn.Visibility = Visibility.Visible;
        MoodPillsPrevBtn.IsEnabled = MoodPillsCarousel.CanScrollPrev;
        MoodPillsNextBtn.IsEnabled = MoodPillsCarousel.CanScrollNext;
    }

    private void OnMoodPillsCarouselLoaded(object sender, RoutedEventArgs e)
    {
        UpdateMoodPillsNavButtons();
    }

    private void OnMoodPillsCarouselMetricsChanged(object? sender, EventArgs e)
    {
        UpdateMoodPillsNavButtons();
    }

    private void OnMoodPillsPrevClick(object sender, RoutedEventArgs e)
    {
        if (MoodPillsCarousel != null)
        {
            double step = Math.Max(220.0, MoodPillsCarousel.ViewportWidth * 0.65);
            MoodPillsCarousel.SlideBy(-step);
        }
    }

    private void OnMoodPillsNextClick(object sender, RoutedEventArgs e)
    {
        if (MoodPillsCarousel != null)
        {
            double step = Math.Max(220.0, MoodPillsCarousel.ViewportWidth * 0.65);
            MoodPillsCarousel.SlideBy(step);
        }
    }
    #endregion

    #region Dynamic Home Sections Navigation (HorizontalCarousel without nested ScrollViewer)
    private void UpdateSectionNavButtons(Melodium.Controls.HorizontalCarousel carousel)
    {
        if (carousel?.Parent is Panel sectionPanel)
        {
            foreach (var child in sectionPanel.Children)
            {
                if (child is Grid headerGrid)
                {
                    foreach (var headerChild in headerGrid.Children)
                    {
                        if (headerChild is StackPanel navPanel && Grid.GetColumn(navPanel) == 1)
                        {
                            bool hasOverflow = carousel.HasOverflow;
                            navPanel.Visibility = hasOverflow ? Visibility.Visible : Visibility.Collapsed;
                            if (hasOverflow && navPanel.Children.Count >= 2)
                            {
                                if (navPanel.Children[0] is Button prevBtn)
                                {
                                    prevBtn.IsEnabled = carousel.CanScrollPrev;
                                }
                                if (navPanel.Children[1] is Button nextBtn)
                                {
                                    nextBtn.IsEnabled = carousel.CanScrollNext;
                                }
                            }
                            return;
                        }
                    }
                }
            }
        }
    }

    private void OnSectionCarouselLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is Melodium.Controls.HorizontalCarousel carousel)
        {
            UpdateSectionNavButtons(carousel);
        }
    }

    private void OnSectionCarouselMetricsChanged(object? sender, EventArgs e)
    {
        if (sender is Melodium.Controls.HorizontalCarousel carousel)
        {
            UpdateSectionNavButtons(carousel);
        }
    }

    private Melodium.Controls.HorizontalCarousel? FindSectionCarouselFromButton(Button btn)
    {
        if (btn?.Parent is FrameworkElement navPanel &&
            navPanel.Parent is FrameworkElement headerGrid &&
            headerGrid.Parent is Panel sectionPanel)
        {
            foreach (var child in sectionPanel.Children)
            {
                if (child is Melodium.Controls.HorizontalCarousel carousel)
                {
                    return carousel;
                }
            }
        }
        return null;
    }

    private void OnHomeSectionPrevClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn)
        {
            var carousel = FindSectionCarouselFromButton(btn);
            if (carousel != null)
            {
                double cardStep = 174.0;
                double step = carousel.ViewportWidth > cardStep
                    ? Math.Max(cardStep, (Math.Floor(carousel.ViewportWidth / cardStep) - 1) * cardStep)
                    : cardStep * 3;
                if (step <= 0) step = cardStep * 3;
                carousel.SlideBy(-step);
            }
        }
    }

    private void OnHomeSectionNextClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn)
        {
            var carousel = FindSectionCarouselFromButton(btn);
            if (carousel != null)
            {
                double cardStep = 174.0;
                double step = carousel.ViewportWidth > cardStep
                    ? Math.Max(cardStep, (Math.Floor(carousel.ViewportWidth / cardStep) - 1) * cardStep)
                    : cardStep * 3;
                if (step <= 0) step = cardStep * 3;
                carousel.SlideBy(step);
            }
        }
    }
    #endregion

    private void OnHeroPrevClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel != null)
        {
            int count = ViewModel.HeroSpotlightItems.Count;
            int prev = count > 0 ? (ViewModel.HeroSpotlightIndex - 1 + count) % count : 0;
            _lastHeroIndex = prev;
            AnimateHeroSpotlight(-55);
            ViewModel.PreviousHeroSpotlightCommand.Execute(null);
        }
    }

    private void OnHeroNextClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel != null)
        {
            int count = ViewModel.HeroSpotlightItems.Count;
            int next = count > 0 ? (ViewModel.HeroSpotlightIndex + 1) % count : 0;
            _lastHeroIndex = next;
            AnimateHeroSpotlight(55);
            ViewModel.NextHeroSpotlightCommand.Execute(null);
        }
    }

    private void OnHeroDotClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel != null && sender is FrameworkElement fe && int.TryParse(fe.Tag?.ToString(), out int idx))
        {
            if (idx == ViewModel.HeroSpotlightIndex) return;
            double offset = idx > ViewModel.HeroSpotlightIndex ? 55 : -55;
            _lastHeroIndex = idx;
            AnimateHeroSpotlight(offset);
            ViewModel.SelectHeroSpotlight(idx);
        }
    }

    private void OnHeroExploreClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel != null)
        {
            ViewModel.NavigateCommand.Execute("Explore");
            SyncNavSelection("Explore");
        }
    }

    private void OnHeroChartsClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel != null)
        {
            if (ViewModel.ExploreCharts.Count > 0)
            {
                _ = ViewModel.PlayAllExploreChartsCommand.ExecuteAsync(null);
            }
            else
            {
                ViewModel.NavigateCommand.Execute("Explore");
                SyncNavSelection("Explore");
            }
        }
    }

    private void OnHeroLibraryClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel != null)
        {
            ViewModel.NavigateCommand.Execute("Library");
            SyncNavSelection("Library");
        }
    }

    private void OnTrendingSongsPrevClick(object sender, RoutedEventArgs e)
    {
        AnimateTrendingSongs(-45);
        ViewModel?.PreviousTrendingSongsCommand.Execute(null);
    }

    private void OnTrendingSongsNextClick(object sender, RoutedEventArgs e)
    {
        AnimateTrendingSongs(45);
        ViewModel?.NextTrendingSongsCommand.Execute(null);
    }

    private void OnTrendingAlbumsPrevClick(object sender, RoutedEventArgs e)
    {
        AnimateTrendingAlbums(-45);
        ViewModel?.PreviousTrendingAlbumsCommand.Execute(null);
    }

    private void OnTrendingAlbumsNextClick(object sender, RoutedEventArgs e)
    {
        AnimateTrendingAlbums(45);
        ViewModel?.NextTrendingAlbumsCommand.Execute(null);
    }

    private void OnNavigateToExploreClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel != null)
        {
            ViewModel.NavigateCommand.Execute("Explore");
            SyncNavSelection("Explore");
        }
    }

    private void OnSongCardClick(object sender, RoutedEventArgs e)
    {
        var element = sender as FrameworkElement;
        var song = element?.Tag as SongModel ?? element?.DataContext as SongModel;
        if (song != null && ViewModel != null)
        {
            _ = ViewModel.PlaySongCommand.ExecuteAsync(song);
        }
    }

    private void OnArtistSongCardClick(object sender, RoutedEventArgs e)
    {
        var element = sender as FrameworkElement;
        var song = element?.Tag as SongModel ?? element?.DataContext as SongModel;
        if (song != null && ViewModel != null)
        {
            _ = ViewModel.PlayArtistSongItemCommand.ExecuteAsync(song);
        }
    }

    private void OnPlaylistSongCardClick(object sender, RoutedEventArgs e)
    {
        var element = sender as FrameworkElement;
        var song = element?.Tag as SongModel ?? element?.DataContext as SongModel;
        if (song != null && ViewModel != null)
        {
            _ = ViewModel.PlayPlaylistSongItemCommand.ExecuteAsync(song);
        }
    }

    private void OnPlaylistCardClick(object sender, RoutedEventArgs e)
    {
        var element = sender as FrameworkElement;
        var playlist = element?.Tag as PlaylistModel 
                    ?? element?.DataContext as PlaylistModel
                    ?? (sender as MenuFlyoutItem)?.CommandParameter as PlaylistModel;
        if (playlist != null && ViewModel != null)
        {
            _ = ViewModel.OpenPlaylistCommand.ExecuteAsync(playlist);
        }
    }

    private void OnHomeItemClick(object sender, RoutedEventArgs e)
    {
        var element = sender as FrameworkElement;
        var item = element?.Tag as HomeItemModel 
                ?? element?.DataContext as HomeItemModel 
                ?? (sender as MenuFlyoutItem)?.CommandParameter as HomeItemModel;

        if (item == null || ViewModel == null) return;

        switch (item.Type)
        {
            case HomeItemType.Song:
                if (item.Song != null)
                {
                    _ = ViewModel.PlaySongCommand.ExecuteAsync(item.Song);
                }
                break;
            case HomeItemType.Playlist:
                if (item.Playlist != null)
                {
                    _ = ViewModel.OpenPlaylistCommand.ExecuteAsync(item.Playlist);
                }
                break;
            case HomeItemType.Album:
                if (item.Album != null)
                {
                    _ = ViewModel.OpenAlbumCommand.ExecuteAsync(item.Album);
                }
                break;
            case HomeItemType.Artist:
                if (item.Artist != null)
                {
                    _ = ViewModel.OpenArtistCommand.ExecuteAsync(item.Artist);
                }
                break;
        }
    }

    private void OnHomeItemPlayClick(object sender, RoutedEventArgs e)
    {
        var item = (sender as FrameworkElement)?.Tag as HomeItemModel 
                ?? (sender as FrameworkElement)?.DataContext as HomeItemModel 
                ?? (sender as MenuFlyoutItem)?.CommandParameter as HomeItemModel;
        if (item == null || ViewModel == null) return;

        if (item.IsSong && item.Song != null)
        {
            _ = ViewModel.PlaySongCommand.ExecuteAsync(item.Song);
        }
        else if (item.IsPlaylist && item.Playlist != null)
        {
            _ = ViewModel.PlayPlaylistCommand.ExecuteAsync(item.Playlist);
        }
        else if (item.IsAlbum && item.Album != null)
        {
            _ = ViewModel.PlayAlbumCommand.ExecuteAsync(item.Album);
        }
        else if (item.IsArtist && item.Artist != null)
        {
            _ = ViewModel.OpenArtistCommand.ExecuteAsync(item.Artist);
        }
    }

    private void OnHomeItemPlayNextClick(object sender, RoutedEventArgs e)
    {
        var item = (sender as FrameworkElement)?.Tag as HomeItemModel 
                ?? (sender as FrameworkElement)?.DataContext as HomeItemModel 
                ?? (sender as MenuFlyoutItem)?.CommandParameter as HomeItemModel;
        if (item?.Song != null && ViewModel != null)
        {
            ViewModel.PlaySongNextCommand.Execute(item.Song);
        }
    }

    private void OnHomeItemAddToQueueClick(object sender, RoutedEventArgs e)
    {
        var item = (sender as FrameworkElement)?.Tag as HomeItemModel 
                ?? (sender as FrameworkElement)?.DataContext as HomeItemModel 
                ?? (sender as MenuFlyoutItem)?.CommandParameter as HomeItemModel;
        if (item?.Song != null && ViewModel != null)
        {
            ViewModel.AddToQueueCommand.Execute(item.Song);
        }
    }

    private void OnHomeItemAddToPlaylistClick(object sender, RoutedEventArgs e)
    {
        var item = (sender as FrameworkElement)?.Tag as HomeItemModel 
                ?? (sender as FrameworkElement)?.DataContext as HomeItemModel 
                ?? (sender as MenuFlyoutItem)?.CommandParameter as HomeItemModel;
        if (item?.Song != null)
        {
            var dummyItem = new MenuFlyoutItem { CommandParameter = item.Song };
            OnSongContextAddToPlaylistClick(dummyItem, e);
        }
    }

    private void OnHomeItemOpenArtistClick(object sender, RoutedEventArgs e)
    {
        var item = (sender as FrameworkElement)?.Tag as HomeItemModel
                ?? (sender as FrameworkElement)?.DataContext as HomeItemModel
                ?? (sender as MenuFlyoutItem)?.CommandParameter as HomeItemModel;
        if (item?.Song != null && ViewModel != null)
        {
            _ = ViewModel.OpenArtistCommand.ExecuteAsync(item.Song);
        }
    }

    private void OnAlbumCardClick(object sender, RoutedEventArgs e)
    {
        var element = sender as FrameworkElement;
        var album = element?.Tag as AlbumModel ?? element?.DataContext as AlbumModel;
        if (album != null && ViewModel != null)
        {
            _ = ViewModel.OpenAlbumCommand.ExecuteAsync(album);
        }
    }

    private void OnArtistCardClick(object sender, RoutedEventArgs e)
    {
        var element = sender as FrameworkElement;
        var artist = element?.Tag as ArtistModel ?? element?.DataContext as ArtistModel;
        if (artist != null && ViewModel != null)
        {
            _ = ViewModel.OpenArtistCommand.ExecuteAsync(artist);
        }
    }

    private void OnRecapPeriodClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is string period && ViewModel != null)
        {
            ViewModel.SelectRecapPeriodCommand.Execute(period);
        }
    }

    private void OnProfileHistorySourceClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is string source && ViewModel != null)
        {
            _ = ViewModel.SelectProfileHistorySourceCommand.ExecuteAsync(source);
        }
    }

    private void OnRecapArtistClick(object sender, RoutedEventArgs e)
    {
        var stat = (sender as FrameworkElement)?.Tag as RecapArtistStat
                ?? (sender as FrameworkElement)?.DataContext as RecapArtistStat;
        if (stat != null && ViewModel != null)
        {
            _ = ViewModel.OpenArtistCommand.ExecuteAsync(stat.ToArtistModel());
        }
    }

    private void OnRecapSongClick(object sender, RoutedEventArgs e)
    {
        var stat = (sender as FrameworkElement)?.Tag as RecapSongStat
                ?? (sender as FrameworkElement)?.DataContext as RecapSongStat;
        if (stat?.Song != null && ViewModel != null)
        {
            _ = ViewModel.PlaySongCommand.ExecuteAsync(stat.Song);
        }
    }

    private void OnCastFlyoutOpening(object sender, object e)
    {
        if (ViewModel != null && !ViewModel.IsCastScanning && !ViewModel.IsCasting)
        {
            _ = ViewModel.ScanCastDevicesCommand.ExecuteAsync(null);
        }
    }

    private void OnCastDeviceClick(object sender, RoutedEventArgs e)
    {
        var device = (sender as FrameworkElement)?.Tag as CastDeviceModel
                  ?? (sender as FrameworkElement)?.DataContext as CastDeviceModel;
        if (device != null && ViewModel != null)
        {
            _ = ViewModel.ConnectCastDeviceCommand.ExecuteAsync(device);
        }
    }

    private void OnMoodCardClick(object sender, RoutedEventArgs e)
    {
        var element = sender as FrameworkElement;
        var mood = element?.Tag as MoodModel ?? element?.DataContext as MoodModel;
        if (mood != null && ViewModel != null)
        {
            _ = ViewModel.PlayMoodCommand.ExecuteAsync(mood);
        }
    }

    private void OnMoodFilterClick(object sender, RoutedEventArgs e)
    {
        var element = sender as FrameworkElement;
        var filter = element?.Tag as MoodFilterModel ?? element?.DataContext as MoodFilterModel;
        if (filter != null && ViewModel != null)
        {
            _ = ViewModel.SelectMoodAsync(filter.Title);
        }
    }

    private void OnCurrentSongArtistClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel?.CurrentSong != null)
        {
            if (ViewModel.IsFullScreenPlayerVisible)
            {
                ViewModel.IsFullScreenPlayerVisible = false;
            }
            _ = ViewModel.OpenArtistCommand.ExecuteAsync(ViewModel.CurrentSong);
        }
    }

    private void OnSongArtistClick(object sender, RoutedEventArgs e)
    {
        var element = sender as FrameworkElement;
        var song = element?.Tag as SongModel ?? element?.DataContext as SongModel;
        if (song != null && ViewModel != null)
        {
            _ = ViewModel.OpenArtistCommand.ExecuteAsync(song);
        }
    }

    private void OnSongArtistTapped(object sender, Microsoft.UI.Xaml.Input.TappedRoutedEventArgs e)
    {
        e.Handled = true;
        var element = sender as FrameworkElement;
        var song = element?.Tag as SongModel ?? element?.DataContext as SongModel;
        if (song != null && ViewModel != null)
        {
            _ = ViewModel.OpenArtistCommand.ExecuteAsync(song);
        }
    }

    // --- Context Menu Handlers ---
    private void OnSongContextPlayClick(object sender, RoutedEventArgs e)
    {
        var song = (sender as MenuFlyoutItem)?.CommandParameter as SongModel
                ?? (sender as FrameworkElement)?.Tag as SongModel 
                ?? (sender as FrameworkElement)?.DataContext as SongModel;
        if (song != null && ViewModel != null)
        {
            System.Diagnostics.Debug.WriteLine($"[ContextMenu] Play clicked for song: {song.Title}");
            _ = ViewModel.PlaySongCommand.ExecuteAsync(song);
        }
    }

    private void OnSongContextPlayNextClick(object sender, RoutedEventArgs e)
    {
        var song = (sender as MenuFlyoutItem)?.CommandParameter as SongModel
                ?? (sender as FrameworkElement)?.Tag as SongModel 
                ?? (sender as FrameworkElement)?.DataContext as SongModel;
        if (song != null && ViewModel != null)
        {
            System.Diagnostics.Debug.WriteLine($"[ContextMenu] Play Next clicked for song: {song.Title}");
            ViewModel.PlaySongNextCommand.Execute(song);
        }
    }

    private void OnSongContextAddToQueueClick(object sender, RoutedEventArgs e)
    {
        var song = (sender as MenuFlyoutItem)?.CommandParameter as SongModel
                ?? (sender as FrameworkElement)?.Tag as SongModel 
                ?? (sender as FrameworkElement)?.DataContext as SongModel;
        if (song != null && ViewModel != null)
        {
            System.Diagnostics.Debug.WriteLine($"[ContextMenu] Add to Queue clicked for song: {song.Title}");
            ViewModel.AddToQueueCommand.Execute(song);
        }
    }

    private void OnSongContextStartMixClick(object sender, RoutedEventArgs e)
    {
        var song = (sender as MenuFlyoutItem)?.CommandParameter as SongModel
                ?? (sender as FrameworkElement)?.Tag as SongModel 
                ?? (sender as FrameworkElement)?.DataContext as SongModel;
        if (song != null && ViewModel != null)
        {
            System.Diagnostics.Debug.WriteLine($"[ContextMenu] Start Mix clicked for song: {song.Title}");
            _ = ViewModel.StartMixCommand.ExecuteAsync(song);
        }
    }

    private void OnSongContextOpenArtistClick(object sender, RoutedEventArgs e)
    {
        var song = (sender as MenuFlyoutItem)?.CommandParameter as SongModel
                ?? (sender as FrameworkElement)?.Tag as SongModel 
                ?? (sender as FrameworkElement)?.DataContext as SongModel;
        if (song != null && ViewModel != null)
            _ = ViewModel.OpenArtistCommand.ExecuteAsync(song);
    }

    private void OnSongContextRemoveFromQueueClick(object sender, RoutedEventArgs e)
    {
        var song = (sender as MenuFlyoutItem)?.CommandParameter as SongModel
                ?? (sender as FrameworkElement)?.Tag as SongModel 
                ?? (sender as FrameworkElement)?.DataContext as SongModel;
        if (song != null && ViewModel != null)
            ViewModel.RemoveFromQueueCommand.Execute(song);
    }

    private static SongModel? ExtractSongFromSender(object sender)
    {
        var param = (sender as MenuFlyoutItem)?.CommandParameter;
        if (param is SongModel s) return s;
        if (param is HomeItemModel hi) return hi.Song;
        if (param is RecapSongStat rs) return rs.Song;

        var fe = sender as FrameworkElement;
        if (fe?.Tag is SongModel ts) return ts;
        if (fe?.Tag is HomeItemModel thi) return thi.Song;
        if (fe?.Tag is RecapSongStat trs) return trs.Song;

        if (fe?.DataContext is SongModel ds) return ds;
        if (fe?.DataContext is HomeItemModel dhi) return dhi.Song;
        if (fe?.DataContext is RecapSongStat drs) return drs.Song;

        return null;
    }

    private void OnSongContextShareYtMusicClick(object sender, RoutedEventArgs e)
    {
        CopySongLinkToClipboard(ExtractSongFromSender(sender), useStandardYouTube: false);
    }

    private void OnSongContextShareYoutubeClick(object sender, RoutedEventArgs e)
    {
        CopySongLinkToClipboard(ExtractSongFromSender(sender), useStandardYouTube: true);
    }

    private void OnCurrentSongShareYtMusicClick(object sender, RoutedEventArgs e)
    {
        CopySongLinkToClipboard(ViewModel?.CurrentSong, useStandardYouTube: false);
    }

    private void OnCurrentSongShareYoutubeClick(object sender, RoutedEventArgs e)
    {
        CopySongLinkToClipboard(ViewModel?.CurrentSong, useStandardYouTube: true);
    }

    private void OnCurrentSongStartMixClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel?.CurrentSong != null)
        {
            _ = ViewModel.StartMixCommand.ExecuteAsync(ViewModel.CurrentSong);
        }
    }

    private void OnCurrentSongAddToPlaylistClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel?.CurrentSong != null)
        {
            var dummyItem = new MenuFlyoutItem { CommandParameter = ViewModel.CurrentSong };
            OnSongContextAddToPlaylistClick(dummyItem, e);
        }
    }

    private DispatcherTimer? _shareToastTimer;

    private void CopySongLinkToClipboard(SongModel? song, bool useStandardYouTube)
    {
        if (song == null || string.IsNullOrWhiteSpace(song.VideoId)) return;

        string videoId = song.VideoId.Trim();
        string url = useStandardYouTube
            ? $"https://youtu.be/{Uri.EscapeDataString(videoId)}"
            : $"https://music.youtube.com/watch?v={Uri.EscapeDataString(videoId)}";

        try
        {
            var dataPackage = new Windows.ApplicationModel.DataTransfer.DataPackage();
            dataPackage.SetText(url);
            Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(dataPackage);
            Windows.ApplicationModel.DataTransfer.Clipboard.Flush();

            string label = Loc.Instance.TextLinkCopied;
            string songLabel = string.IsNullOrWhiteSpace(song.Title) ? url : song.Title;
            ShowShareToast($"{label} • {songLabel}");
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[ShareLink] Clipboard error: {ex}");
        }
    }

    private void ShowShareToast(string message)
    {
        if (ShareToastOverlay == null || ShareToastText == null) return;

        ShareToastText.Text = message;
        ShareToastOverlay.Opacity = 1.0;

        if (_shareToastTimer == null)
        {
            _shareToastTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(2200)
            };
            _shareToastTimer.Tick += (s, args) =>
            {
                _shareToastTimer.Stop();
                if (ShareToastOverlay != null)
                {
                    ShareToastOverlay.Opacity = 0.0;
                }
            };
        }
        else
        {
            _shareToastTimer.Stop();
        }

        _shareToastTimer.Start();
    }

    private void OnAlbumContextPlayClick(object sender, RoutedEventArgs e)
    {
        var album = (sender as MenuFlyoutItem)?.CommandParameter as AlbumModel
                 ?? (sender as FrameworkElement)?.Tag as AlbumModel 
                 ?? (sender as FrameworkElement)?.DataContext as AlbumModel;
        if (album != null && ViewModel != null)
            _ = ViewModel.PlayAlbumCommand.ExecuteAsync(album);
    }

    private async void OnSongContextAddToPlaylistClick(object sender, RoutedEventArgs e)
    {
        var song = (sender as MenuFlyoutItem)?.CommandParameter as SongModel
                ?? (sender as FrameworkElement)?.Tag as SongModel
                ?? (sender as FrameworkElement)?.DataContext as SongModel;
        if (song == null || ViewModel == null) return;

        // Pokud nemáme žádné upravitelné playlisty nebo knihovna není ještě načtena, zkusit načíst
        if (ViewModel.EditablePlaylists.Count == 0 || ViewModel.LibraryPlaylists.Count == 0)
        {
            await ViewModel.RefreshEditablePlaylistsAsync(song.VideoId);
        }
        else
        {
            ViewModel.UpdateEditablePlaylists();
        }

        if (ViewModel.EditablePlaylists.Count == 0)
        {
            // Druhý pokus – načtení přímo knihovních playlistů
            await ViewModel.RefreshEditablePlaylistsAsync();
        }

        if (ViewModel.EditablePlaylists.Count == 0)
        {
            var noPlaylistsDialog = new ContentDialog
            {
                Title = "Přidat do playlistu",
                Content = "V knihovně zatím nemáte žádné playlisty, do kterých lze přidávat skladby. Chcete nyní vytvořit nový playlist na YouTube Music a přidat do něj tuto skladbu?",
                PrimaryButtonText = "Vytvořit nový playlist",
                CloseButtonText = "Zrušit",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = this.XamlRoot
            };

            var askResult = await noPlaylistsDialog.ShowAsync();
            if (askResult == ContentDialogResult.Primary)
            {
                await PromptCreatePlaylistAndAddSongAsync(song);
            }
            return;
        }

        var stackPanel = new StackPanel { Spacing = 8 };
        stackPanel.Children.Add(new TextBlock { Text = $"Vyberte playlist pro přidání skladby '{song.Title}':", Margin = new Thickness(0, 0, 0, 8) });

        var listView = new ListView
        {
            ItemsSource = ViewModel.EditablePlaylists,
            SelectionMode = ListViewSelectionMode.Single,
            MaxHeight = 300
        };

        if (ViewModel.EditablePlaylists.Count > 0)
        {
            listView.SelectedIndex = 0;
        }

        listView.ItemTemplate = (DataTemplate)Microsoft.UI.Xaml.Markup.XamlReader.Load(@"
            <DataTemplate xmlns=""http://schemas.microsoft.com/winfx/2006/xaml/presentation"">
                <Grid ColumnDefinitions=""40, *"" Margin=""0,4"">
                    <Border Grid.Column=""0"" CornerRadius=""4"">
                        <Image Source=""{Binding ThumbnailUrl}"" Width=""36"" Height=""36"" Stretch=""UniformToFill"" />
                    </Border>
                    <StackPanel Grid.Column=""1"" Margin=""10,0,0,0"" VerticalAlignment=""Center"">
                        <TextBlock Text=""{Binding Title}"" FontWeight=""SemiBold"" FontSize=""13"" TextTrimming=""CharacterEllipsis"" />
                        <TextBlock Text=""{Binding Creator}"" FontSize=""11"" Foreground=""{ThemeResource TextFillColorSecondaryBrush}"" />
                    </StackPanel>
                </Grid>
            </DataTemplate>");

        stackPanel.Children.Add(listView);

        var dialog = new ContentDialog
        {
            Title = "Přidat do playlistu",
            Content = stackPanel,
            PrimaryButtonText = "Přidat",
            SecondaryButtonText = "Nový playlist",
            CloseButtonText = "Zrušit",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = this.XamlRoot
        };

        var result = await dialog.ShowAsync();
        if (result == ContentDialogResult.Primary && listView.SelectedItem is PlaylistModel selectedPlaylist)
        {
            var addResult = await ViewModel.AddSongToPlaylistAsync(selectedPlaylist, song);
            if (addResult.IsDuplicate)
            {
                var dupDialog = new ContentDialog
                {
                    Title = "Skladba již v playlistu je",
                    Content = addResult.Message,
                    CloseButtonText = "Rozumím",
                    DefaultButton = ContentDialogButton.Close,
                    XamlRoot = this.XamlRoot
                };
                await dupDialog.ShowAsync();
            }
        }
        else if (result == ContentDialogResult.Secondary)
        {
            await PromptCreatePlaylistAndAddSongAsync(song);
        }
    }

    private async Task PromptCreatePlaylistAndAddSongAsync(SongModel? song = null)
    {
        if (ViewModel == null) return;

        var inputPanel = new StackPanel { Spacing = 10 };
        var titleBox = new TextBox 
        { 
            PlaceholderText = "Název playlistu",
            Margin = new Thickness(0, 4, 0, 0)
        };
        var descBox = new TextBox 
        { 
            PlaceholderText = "Popis (volitelné)",
            AcceptsReturn = false
        };

        inputPanel.Children.Add(new TextBlock { Text = "Zadejte název nového playlistu na YouTube Music:" });
        inputPanel.Children.Add(titleBox);
        inputPanel.Children.Add(descBox);

        var createDialog = new ContentDialog
        {
            Title = "Nový playlist",
            Content = inputPanel,
            PrimaryButtonText = "Vytvořit",
            CloseButtonText = "Zrušit",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = this.XamlRoot
        };

        var res = await createDialog.ShowAsync();
        if (res == ContentDialogResult.Primary && !string.IsNullOrWhiteSpace(titleBox.Text))
        {
            var newPlaylist = await ViewModel.CreatePlaylistAsync(titleBox.Text.Trim(), descBox.Text?.Trim() ?? "");
            if (newPlaylist != null && song != null)
            {
                await ViewModel.AddSongToPlaylistAsync(newPlaylist, song);
            }
        }
    }

    private async void OnCreatePlaylistClick(object sender, RoutedEventArgs e)
    {
        await PromptCreatePlaylistAndAddSongAsync(null);
    }

    private void OnAlbumContextOpenArtistClick(object sender, RoutedEventArgs e)
    {
        var album = (sender as MenuFlyoutItem)?.CommandParameter as AlbumModel
                 ?? (sender as FrameworkElement)?.Tag as AlbumModel 
                 ?? (sender as FrameworkElement)?.DataContext as AlbumModel;
        if (album != null && ViewModel != null)
            _ = ViewModel.OpenArtistCommand.ExecuteAsync(album.ArtistName);
    }

    private void OnArtistContextOpenClick(object sender, RoutedEventArgs e)
    {
        var artist = (sender as MenuFlyoutItem)?.CommandParameter as ArtistModel
                  ?? (sender as FrameworkElement)?.Tag as ArtistModel 
                  ?? (sender as FrameworkElement)?.DataContext as ArtistModel;
        if (artist != null && ViewModel != null)
            _ = ViewModel.OpenArtistCommand.ExecuteAsync(artist);
    }

    private void OnPlaylistContextPlayClick(object sender, RoutedEventArgs e)
    {
        var playlist = (sender as MenuFlyoutItem)?.CommandParameter as PlaylistModel
                    ?? (sender as FrameworkElement)?.Tag as PlaylistModel 
                    ?? (sender as FrameworkElement)?.DataContext as PlaylistModel;
        if (playlist != null && ViewModel != null)
            _ = ViewModel.PlayPlaylistCommand.ExecuteAsync(playlist);
    }

    private void OnPlaylistBackClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel != null)
        {
            ViewModel.ClosePlaylistCommand.Execute(null);
            SyncNavSelection(ViewModel.CurrentView);
        }
    }

    private void OnPlaylistSongItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is SongModel song && ViewModel != null)
        {
            _ = ViewModel.PlaySongCommand.ExecuteAsync(song);
        }
    }

    private void OnPlaylistSongMoveUpClick(object sender, RoutedEventArgs e)
    {
        var song = (sender as FrameworkElement)?.Tag as SongModel
                ?? (sender as MenuFlyoutItem)?.CommandParameter as SongModel;
        if (song != null && ViewModel != null)
        {
            _ = ViewModel.MoveSongUpCommand.ExecuteAsync(song);
        }
    }

    private void OnPlaylistSongMoveDownClick(object sender, RoutedEventArgs e)
    {
        var song = (sender as FrameworkElement)?.Tag as SongModel
                ?? (sender as MenuFlyoutItem)?.CommandParameter as SongModel;
        if (song != null && ViewModel != null)
        {
            _ = ViewModel.MoveSongDownCommand.ExecuteAsync(song);
        }
    }

    private void OnPlaylistSongRemoveClick(object sender, RoutedEventArgs e)
    {
        var song = (sender as FrameworkElement)?.Tag as SongModel
                ?? (sender as MenuFlyoutItem)?.CommandParameter as SongModel;
        if (song != null && ViewModel != null)
        {
            _ = ViewModel.RemoveSongFromCurrentPlaylistCommand.ExecuteAsync(song);
        }
    }

    private void OnAddSongSearchSubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        if (!string.IsNullOrWhiteSpace(args.QueryText) && ViewModel != null)
        {
            _ = ViewModel.SearchSongsToAddToPlaylistCommand.ExecuteAsync(args.QueryText);
        }
    }

    private void OnAddSongSearchTextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason == AutoSuggestionBoxTextChangeReason.UserInput && !string.IsNullOrWhiteSpace(sender.Text) && ViewModel != null)
        {
            _ = ViewModel.SearchSongsToAddToPlaylistCommand.ExecuteAsync(sender.Text);
        }
    }

    private async void OnSearchResultItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is SongModel song && ViewModel != null)
        {
            if (ViewModel.CurrentPlaylistSongs.Any(s => s.VideoId == song.VideoId))
            {
                var dupDialog = new ContentDialog
                {
                    Title = "Skladba již v playlistu je",
                    Content = $"Skladba '{song.Title}' se v playlistu již nachází.",
                    CloseButtonText = "Rozumím",
                    DefaultButton = ContentDialogButton.Close,
                    XamlRoot = this.XamlRoot
                };
                await dupDialog.ShowAsync();
                return;
            }

            await ViewModel.AddSongToCurrentPlaylistCommand.ExecuteAsync(song);
        }
    }
    // ----------------------------

    private void OnArtistBackClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel != null)
        {
            ViewModel.GoBackCommand.Execute(null);
            SyncNavSelection(ViewModel.CurrentView);
        }
    }

    private void OnSearchArtistSongsClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel?.CurrentArtist != null)
        {
            ViewModel.SearchQuery = ViewModel.CurrentArtist.Name;
            ViewModel.PerformSearchCommand.Execute(null);
        }
    }

    private void OnSongListItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is SongModel song && ViewModel != null)
        {
            _ = ViewModel.PlaySongCommand.ExecuteAsync(song);
        }
    }

    private void OnLikedSongListItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is SongModel song && ViewModel != null)
        {
            _ = ViewModel.PlayLikedSongItemCommand.ExecuteAsync(song);
        }
    }

    private void OnQueueItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is SongModel song && ViewModel != null)
        {
            _ = ViewModel.PlayFromQueueCommand.ExecuteAsync(song);
        }
    }

    private void OnLibraryTabSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is RadioButtons rb && rb.SelectedItem is RadioButton item && item.Tag is string tab && ViewModel != null)
        {
            ViewModel.LibraryTab = tab;
        }
    }

    private void OnSliderPointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (sender is Slider slider && ViewModel != null)
        {
            ViewModel.SeekTo(TimeSpan.FromSeconds(slider.Value));
        }
    }

    private DispatcherTimer? _volumeOsdTimer;

    private void OnVolumePointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (ViewModel == null) return;

        var element = sender as UIElement;
        var pointerPoint = element != null ? e.GetCurrentPoint(element) : e.GetCurrentPoint(null);
        int delta = pointerPoint.Properties.MouseWheelDelta;
        if (delta == 0) return;

        // MouseWheelDelta is typically +/-120 per detent (2% per notch, matching Windows sound settings).
        int notches = (int)Math.Round(delta / 120.0);
        if (notches == 0)
        {
            notches = delta > 0 ? 1 : -1;
        }

        int currentPercent = (int)Math.Round(ViewModel.Volume * 100.0);
        int targetPercent = Math.Clamp(currentPercent + (notches * 2), 0, 100);
        double newVol = targetPercent / 100.0;

        if (Math.Abs(ViewModel.Volume - newVol) > 0.0001)
        {
            ViewModel.Volume = newVol;
        }

        // Show on-screen volume indicator if user scrolled over album art or fullscreen overlay is open
        if (ReferenceEquals(sender, FullScreenAlbumArtContainer) || (FullScreenOverlay != null && FullScreenOverlay.Visibility == Visibility.Visible))
        {
            ShowFullScreenVolumeOsd();
        }

        e.Handled = true;
    }

    private void ShowFullScreenVolumeOsd()
    {
        if (FullScreenVolumeOsd == null) return;

        FullScreenVolumeOsd.Opacity = 1.0;

        if (_volumeOsdTimer == null)
        {
            _volumeOsdTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(1200)
            };
            _volumeOsdTimer.Tick += (s, args) =>
            {
                _volumeOsdTimer.Stop();
                if (FullScreenVolumeOsd != null)
                {
                    FullScreenVolumeOsd.Opacity = 0.0;
                }
            };
        }
        else
        {
            _volumeOsdTimer.Stop();
        }

        _volumeOsdTimer.Start();
    }

    private LoginWindow? _loginWindow;

    private void OpenLoginWindow()
    {
        if (ViewModel == null) return;
        if (_loginWindow != null)
        {
            _loginWindow.Activate();
            return;
        }

        _loginWindow = new LoginWindow(ViewModel);
        _loginWindow.Closed += (s, e) =>
        {
            _loginWindow = null;
        };
        _loginWindow.Activate();
    }

    private void OnGoToLoginClick(object sender, RoutedEventArgs e)
    {
        OpenLoginWindow();
    }

    private async void OnMainViewManualCookieClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel == null) return;

        var stackPanel = new StackPanel { Spacing = 10, Width = 460 };
        stackPanel.Children.Add(new TextBlock 
        { 
            Text = "Zadejte cookies z vašeho webového prohlížeče (formát: 'SAPISID=xxx; SSID=yyy; ...' nebo JSON):", 
            TextWrapping = TextWrapping.Wrap, 
            FontSize = 13 
        });

        var textBox = new TextBox
        {
            AcceptsReturn = true,
            Height = 130,
            PlaceholderText = "Vložte zkopírované cookies zde...",
            TextWrapping = TextWrapping.Wrap
        };
        stackPanel.Children.Add(textBox);

        var dialog = new ContentDialog
        {
            Title = "Vložit přihlašovací cookies ručně",
            Content = stackPanel,
            PrimaryButtonText = "Přihlásit",
            CloseButtonText = "Zrušit",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = this.XamlRoot
        };

        var result = await dialog.ShowAsync();
        if (result == ContentDialogResult.Primary)
        {
            var parsedCookies = LoginWindow.ParseCookies(textBox.Text);
            bool hasAuth = parsedCookies.Any(c => c.Name == "SAPISID" || c.Name == "__Secure-3PAPISID" || c.Name == "SID");

            if (hasAuth)
            {
                await ViewModel.SaveSessionAsync(parsedCookies);
                ViewModel.CurrentView = "Home";
            }
            else
            {
                var errorDialog = new ContentDialog
                {
                    Title = "Neplatné cookies",
                    Content = "Zadaný text neobsahuje potřebné přihlašovací tokeny (SAPISID, __Secure-3PAPISID ani SID).",
                    CloseButtonText = "Rozumím",
                    XamlRoot = this.XamlRoot
                };
                _ = errorDialog.ShowAsync();
            }
        }
    }
}
