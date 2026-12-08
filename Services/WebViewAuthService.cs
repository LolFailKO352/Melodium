using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml.Controls;

namespace Melodium.Services;

public record WebViewAuthRefreshResult(List<Cookie> Cookies, string? ClientVersion);

/// <summary>
/// Tichá správa a automatická obnova Google / YouTube Music přihlašovacích cookies
/// pomocí trvalého profilu WebView2 (%LOCALAPPDATA%\Melodium\WebView2).
/// WebView2 je vytvářen pouze na vyžádání a po načtení cookies ihned uvolněn (nulová režie RAM v nečinnosti).
/// </summary>
public class WebViewAuthService
{
    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private Grid? _hostContainer;
    private DateTime _lastSilentNavRefreshUtc = DateTime.MinValue;
    private bool _isLoginWindowOpen;

    public void AttachHost(Grid hostContainer)
    {
        _hostContainer = hostContainer;
    }

    public void SetLoginWindowOpen(bool isOpen)
    {
        _isLoginWindowOpen = isOpen;
    }

    /// <summary>
    /// Získá platné cookies z trvalého profilu WebView2.
    /// Pokud je navigateToRefresh == true, na pozadí tiše načte music.youtube.com,
    /// aby Chromium automaticky provedl Google RotateCookies (__Secure-1PSIDTS / __Secure-3PSIDTS).
    /// </summary>
    public async Task<WebViewAuthRefreshResult?> RefreshCookiesAsync(bool navigateToRefresh, bool force = false)
    {
        if (_isLoginWindowOpen || _hostContainer == null)
        {
            return null;
        }

        if (navigateToRefresh && !force && (DateTime.UtcNow - _lastSilentNavRefreshUtc) < TimeSpan.FromSeconds(25))
        {
            return null;
        }

        await _refreshLock.WaitAsync();
        try
        {
            if (_isLoginWindowOpen || _hostContainer == null)
            {
                return null;
            }

            if (navigateToRefresh && !force && (DateTime.UtcNow - _lastSilentNavRefreshUtc) < TimeSpan.FromSeconds(25))
            {
                return null;
            }

            WebViewAuthRefreshResult? result = null;
            var tcs = new TaskCompletionSource<WebViewAuthRefreshResult?>(TaskCreationOptions.RunContinuationsAsynchronously);

            MainThread.BeginInvokeOnMainThread(async () =>
            {
                WebView2? webView = null;
                try
                {
                    if (_hostContainer == null)
                    {
                        tcs.TrySetResult(null);
                        return;
                    }

                    webView = new WebView2
                    {
                        Width = 1,
                        Height = 1,
                        Opacity = 0,
                        IsHitTestVisible = false
                    };

                    _hostContainer.Children.Add(webView);
                    await webView.EnsureCoreWebView2Async();

                    if (webView.CoreWebView2 == null)
                    {
                        tcs.TrySetResult(null);
                        return;
                    }

                    webView.CoreWebView2.IsMuted = true;
                    webView.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
                    webView.CoreWebView2.Settings.AreDevToolsEnabled = false;
                    webView.CoreWebView2.Settings.IsStatusBarEnabled = false;

                    string? clientVersion = null;

                    if (navigateToRefresh)
                    {
                        var navTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                        void OnNavCompleted(WebView2 s, Microsoft.Web.WebView2.Core.CoreWebView2NavigationCompletedEventArgs e)
                        {
                            navTcs.TrySetResult(e.IsSuccess);
                        }

                        webView.NavigationCompleted += OnNavCompleted;
                        try
                        {
                            webView.Source = new Uri("https://music.youtube.com/");
                            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(9));
                            using (timeoutCts.Token.Register(() => navTcs.TrySetResult(false)))
                            {
                                await navTcs.Task;
                            }

                            // Krátká pauza, aby Google RotateCookies a ytcfg stihly doběhnout
                            await Task.Delay(900);

                            try
                            {
                                var verRaw = await webView.CoreWebView2.ExecuteScriptAsync(
                                    "(function(){ try { return (window.ytcfg && window.ytcfg.get) ? (window.ytcfg.get('INNERTUBE_CLIENT_VERSION') || '') : ''; } catch(e){ return ''; } })()");
                                if (!string.IsNullOrWhiteSpace(verRaw))
                                {
                                    var parsed = verRaw.Trim().Trim('"');
                                    if (parsed.StartsWith("1.", StringComparison.Ordinal))
                                    {
                                        clientVersion = parsed;
                                    }
                                }
                            }
                            catch { }
                        }
                        finally
                        {
                            webView.NavigationCompleted -= OnNavCompleted;
                        }

                        _lastSilentNavRefreshUtc = DateTime.UtcNow;
                    }

                    var cookies = await ExtractAuthCookiesAsync(webView.CoreWebView2.CookieManager);
                    if (HasValidAuthCookies(cookies))
                    {
                        result = new WebViewAuthRefreshResult(cookies, clientVersion);
                    }

                    tcs.TrySetResult(result);
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[WebViewAuthService] Chyba při obnově cookies: {ex.Message}");
                    tcs.TrySetResult(null);
                }
                finally
                {
                    if (webView != null)
                    {
                        try { webView.Source = new Uri("about:blank"); } catch { }
                        try { webView.Close(); } catch { }
                        try { _hostContainer?.Children.Remove(webView); } catch { }
                    }
                }
            });

            return await tcs.Task;
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    /// <summary>
    /// Smaže YouTube/Google cookies v trvalém profilu WebView2 při ručním odhlášení,
    /// aby přepnutí účtu fungovalo čistě bez automatického znovupřihlášení starého účtu.
    /// </summary>
    public async Task ClearWebViewCookiesAsync()
    {
        if (_hostContainer == null) return;

        await _refreshLock.WaitAsync();
        try
        {
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            MainThread.BeginInvokeOnMainThread(async () =>
            {
                WebView2? webView = null;
                try
                {
                    if (_hostContainer == null)
                    {
                        tcs.TrySetResult(false);
                        return;
                    }

                    webView = new WebView2
                    {
                        Width = 1,
                        Height = 1,
                        Opacity = 0,
                        IsHitTestVisible = false
                    };
                    _hostContainer.Children.Add(webView);
                    await webView.EnsureCoreWebView2Async();

                    if (webView.CoreWebView2 != null)
                    {
                        var cm = webView.CoreWebView2.CookieManager;
                        cm.DeleteAllCookies();
                    }

                    tcs.TrySetResult(true);
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[WebViewAuthService] Chyba při mazání cookies: {ex.Message}");
                    tcs.TrySetResult(false);
                }
                finally
                {
                    if (webView != null)
                    {
                        try { webView.Close(); } catch { }
                        try { _hostContainer?.Children.Remove(webView); } catch { }
                    }
                }
            });

            await tcs.Task;
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    public static async Task<List<Cookie>> ExtractAuthCookiesAsync(Microsoft.Web.WebView2.Core.CoreWebView2CookieManager cookieManager)
    {
        var byName = new Dictionary<string, Cookie>(StringComparer.Ordinal);
        string[] urls =
        {
            "https://www.youtube.com",
            "https://music.youtube.com"
        };

        foreach (var url in urls)
        {
            try
            {
                var list = await cookieManager.GetCookiesAsync(url);
                foreach (var c in list)
                {
                    if (string.IsNullOrEmpty(c.Name)) continue;
                    // Cookies z music.youtube.com přepisují obecné cookies se stejným názvem
                    byName[c.Name] = new Cookie(c.Name, c.Value ?? "", string.IsNullOrEmpty(c.Path) ? "/" : c.Path, string.IsNullOrEmpty(c.Domain) ? ".youtube.com" : c.Domain);
                }
            }
            catch { }
        }

        return byName.Values.ToList();
    }

    public static bool HasValidAuthCookies(IEnumerable<Cookie>? cookies)
    {
        if (cookies == null) return false;
        var list = cookies as IList<Cookie> ?? cookies.ToList();
        bool hasPapisid = list.Any(c =>
            c.Name == "SAPISID" ||
            c.Name == "__Secure-3PAPISID" ||
            c.Name == "__Secure-1PAPISID");
        bool hasSession = list.Any(c =>
            c.Name == "SSID" ||
            c.Name == "HSID" ||
            c.Name == "SID" ||
            c.Name == "__Secure-1PSID" ||
            c.Name == "__Secure-3PSID");

        return hasPapisid && hasSession;
    }
}

