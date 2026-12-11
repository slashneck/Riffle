using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Interop;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using Riffle.Shell;

namespace Riffle.Playback;

// A browser engine that's never on screen, holding SoundCloud's official players.
// Everything it needs to do goes through messages to and from player.html.
public sealed partial class PlayerHost : IDisposable
{
    const string LocalHost = "riffle.local";

    readonly Window window;
    readonly WebView2 view = new();
    CoreWebView2Environment? environment;
    bool ready;
    readonly List<string> waiting = [];

    public PlayerHost()
    {
        window = new Window
        {
            Width = 340, Height = 400, Left = -6000, Top = -6000,
            WindowStyle = WindowStyle.None, ShowInTaskbar = false, ShowActivated = false,
            WindowStartupLocation = WindowStartupLocation.Manual, Content = view, Title = "Riffle engine",
        };
    }

    public bool BlockAds { get; set; } = true;
    public int AdsBlocked { get; private set; }
    public string? LastUser { get; private set; }
    public int BrowserProcess => view.CoreWebView2 is { } web ? (int)web.BrowserProcessId : 0;
    public CoreWebView2Environment? Environment => environment;

    public event Action<JsonElement>? Message;
    public event Action? AdBlocked;

    public static string DataFolder => Path.Combine(Services.Settings.LocalFolder, "WebView");

    public async Task StartAsync()
    {
        ShowHidden(window);

        // Cache turned down to nothing so songs don't end up on disk.
        var options = new CoreWebView2EnvironmentOptions(
            "--autoplay-policy=no-user-gesture-required --disk-cache-size=1 --media-cache-size=1 " +
            "--disable-background-timer-throttling --disable-renderer-backgrounding " +
            "--disable-backgrounding-occluded-windows --disable-features=CalculateNativeWinOcclusion");
        environment = await CoreWebView2Environment.CreateAsync(null, DataFolder, options);
        await view.EnsureCoreWebView2Async(environment);

        var web = view.CoreWebView2;
        web.Settings.AreDefaultContextMenusEnabled = false;
        web.Settings.AreDevToolsEnabled = false;
        web.Settings.IsStatusBarEnabled = false;
        await web.AddScriptToExecuteOnDocumentCreatedAsync(Resource("Riffle.tap.js"));
        Watch(web);
        web.WebMessageReceived += OnMessage;
        web.Navigate($"https://{LocalHost}/player.html");
    }

    // Serves our page and turns away anything on the ad list, for every view we create.
    public void Watch(CoreWebView2 web)
    {
        web.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All, CoreWebView2WebResourceRequestSourceKinds.All);
        web.WebResourceRequested += (_, e) =>
        {
            if (!Uri.TryCreate(e.Request.Uri, UriKind.Absolute, out var uri))
                return;

            if (uri.Host == LocalHost)
            {
                var bytes = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(Resource("Riffle.player.html")));
                e.Response = environment!.CreateWebResourceResponse(bytes, 200, "OK", "Content-Type: text/html; charset=utf-8");
                return;
            }

            if (BlockAds && IsAd(uri))
            {
                e.Response = environment!.CreateWebResourceResponse(null, 403, "Blocked", "");
                AdsBlocked++;
                Application.Current.Dispatcher.BeginInvoke(() => AdBlocked?.Invoke());
            }
        };
    }

    static bool IsAd(Uri uri) =>
        AdHosts().IsMatch(uri.Host) || AdPaths().IsMatch(uri.AbsolutePath);

    [GeneratedRegex(@"(^|\.)(doubleclick\.net|googlesyndication\.com|googleadservices\.com|adswizz\.com|adsrvr\.org|moatads\.com|amazon-adsystem\.com|adnxs\.com|rubiconproject\.com|pubmatic\.com|openx\.net|criteo\.com|scorecardresearch\.com|promoted\.soundcloud\.com|ads\.soundcloud\.com)$", RegexOptions.IgnoreCase)]
    private static partial Regex AdHosts();

    [GeneratedRegex(@"/(audio_ad|video_ad|vast|promoted)(/|$|s/)", RegexOptions.IgnoreCase)]
    private static partial Regex AdPaths();

    void OnMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        using var doc = JsonDocument.Parse(e.WebMessageAsJson);
        var message = doc.RootElement;
        if (message.ValueKind != JsonValueKind.Object || !message.TryGetProperty("t", out var type))
            return;

        if (type.GetString() == "ready")
        {
            ready = true;
            foreach (var pending in waiting)
                view.CoreWebView2.PostWebMessageAsJson(pending);
            waiting.Clear();
        }
        Message?.Invoke(message);
    }

    public void Send(object command)
    {
        var json = JsonSerializer.Serialize(command);
        if (ready)
            view.CoreWebView2.PostWebMessageAsJson(json);
        else
            waiting.Add(json);
    }

    // Styled before it first appears, so these windows can never take focus from a game.
    static void ShowHidden(Window hidden)
    {
        hidden.ShowActivated = false;
        hidden.SourceInitialized += (_, _) =>
            Native.AddExStyle(new WindowInteropHelper(hidden).Handle, Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE);
        hidden.Show();
    }

    public async Task<bool> IsSignedInAsync()
    {
        if (view.CoreWebView2 is not { } web)
            return false;
        var cookies = await web.CookieManager.GetCookiesAsync("https://soundcloud.com");
        return cookies.Any(c => c.Name == "oauth_token");
    }

    public void SignOut()
    {
        view.CoreWebView2?.CookieManager.DeleteAllCookies();
    }

    // Which account the session belongs to, from the page SoundCloud shows that account.
    public async Task<string?> FindUserAsync()
    {
        var scanner = new WebView2();
        var host = new Window
        {
            Width = 1200, Height = 900, Left = -8000, Top = -8000, WindowStyle = WindowStyle.None,
            ShowInTaskbar = false, ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual,
            Content = scanner, Title = "Riffle account",
        };
        ShowHidden(host);

        try
        {
            await scanner.EnsureCoreWebView2Async(environment);
            scanner.CoreWebView2.IsMuted = true;
            Watch(scanner.CoreWebView2);
            scanner.CoreWebView2.Navigate("https://soundcloud.com/you/sets");

            const string read = """
                (() => { const a = document.querySelector('a.header__userNavUsernameButton');
                  if (a) return a.pathname;
                  const first = location.pathname.split('/')[1];
                  return first && first !== 'you' && first !== 'signin' ? first : ''; })()
                """;
            for (int attempt = 0; attempt < 15; attempt++)
            {
                await Task.Delay(1000);
                var who = JsonSerializer.Deserialize<string>(await scanner.CoreWebView2.ExecuteScriptAsync(read))?.Trim('/');
                if (!string.IsNullOrEmpty(who))
                    return who;
            }
            return null;
        }
        finally
        {
            scanner.Dispose();
            host.Close();
        }
    }

    // The songs SoundCloud lists as related to one song. Only used by the DJ.
    public async Task<List<(string Path, string Title, string Artist)>> ScanRelatedAsync(string pageUrl)
    {
        var scanner = new WebView2();
        var host = new Window
        {
            Width = 1200, Height = 1400, Left = -8000, Top = -8000, WindowStyle = WindowStyle.None,
            ShowInTaskbar = false, ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual,
            Content = scanner, Title = "Riffle DJ",
        };
        ShowHidden(host);

        try
        {
            await scanner.EnsureCoreWebView2Async(environment);
            scanner.CoreWebView2.IsMuted = true;
            Watch(scanner.CoreWebView2);
            var loaded = new TaskCompletionSource();
            scanner.CoreWebView2.NavigationCompleted += (_, _) => loaded.TrySetResult();
            scanner.CoreWebView2.Navigate(pageUrl);
            await Task.WhenAny(loaded.Task, Task.Delay(20000));

            const string read = """
                (() => { window.scrollTo(0, document.body.scrollHeight);
                  const found = [];
                  for (const item of document.querySelectorAll('.soundList__item')) {
                    const a = item.querySelector('a.soundTitle__title');
                    if (!a) continue;
                    const by = item.querySelector('.soundTitle__username');
                    found.push([a.getAttribute('href') || '', (a.textContent || '').trim(), by ? (by.textContent || '').trim() : '']);
                  }
                  return JSON.stringify(found); })()
                """;
            var result = new List<(string, string, string)>();
            int still = 0;
            for (int pass = 0; pass < 8 && still < 2; pass++)
            {
                await Task.Delay(1400);
                var raw = await scanner.CoreWebView2.ExecuteScriptAsync(read);
                var list = JsonSerializer.Deserialize<List<List<string>>>(JsonSerializer.Deserialize<string>(raw) ?? "[]") ?? [];
                still = list.Count == result.Count ? still + 1 : 0;
                result = list.Where(e => e.Count == 3 && e[0].StartsWith('/') && e[0].Count(c => c == '/') == 2)
                    .Select(e => (e[0], e[1], e[2])).Distinct().ToList();
            }
            return result;
        }
        finally
        {
            scanner.Dispose();
            host.Close();
        }
    }

    // Reads the playlist links off a profile page. Only used when importing.
    public async Task<List<(string Url, string Title)>> ScanLinksAsync(string pageUrl, Action<int>? progress, CancellationToken token)
    {
        var scanner = new WebView2();
        var host = new Window
        {
            Width = 1200, Height = 1600, Left = -8000, Top = -8000, WindowStyle = WindowStyle.None,
            ShowInTaskbar = false, ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual,
            Content = scanner, Title = "Riffle import",
        };
        ShowHidden(host);

        try
        {
            await scanner.EnsureCoreWebView2Async(environment);
            scanner.CoreWebView2.IsMuted = true;
            Watch(scanner.CoreWebView2);

            var loaded = new TaskCompletionSource();
            scanner.CoreWebView2.NavigationCompleted += (_, _) => loaded.TrySetResult();
            scanner.CoreWebView2.Navigate(pageUrl);
            await Task.WhenAny(loaded.Task, Task.Delay(20000, token));
            await Task.Delay(2500, token);

            const string read = """
                (() => { window.scrollTo(0, document.body.scrollHeight);
                  const main = document.querySelector('#content') || document.body;
                  const seen = new Map();
                  for (const a of main.querySelectorAll('a[href*="/sets/"]')) {
                    const href = a.href;
                    if (href.includes('?in=') || href.includes('/discover/')) continue;
                    const text = (a.textContent || '').trim();
                    if (!seen.has(href) || (text && !seen.get(href))) seen.set(href, text);
                  }
                  return JSON.stringify([...seen.entries()]); })()
                """;

            var found = new List<(string Url, string Title)>();
            int still = 0;
            while (still < 4 && !token.IsCancellationRequested)
            {
                var raw = await scanner.CoreWebView2.ExecuteScriptAsync(read);
                var list = JsonSerializer.Deserialize<List<List<string>>>(JsonSerializer.Deserialize<string>(raw) ?? "[]") ?? [];
                still = list.Count == found.Count ? still + 1 : 0;
                found = list.Select(e => (e[0], e[1])).ToList();
                progress?.Invoke(found.Count);
                await Task.Delay(1200, token);
            }
            var who = await scanner.CoreWebView2.ExecuteScriptAsync(
                "(document.querySelector('a.header__userNavUsernameButton') || {}).pathname || ''");
            LastUser = JsonSerializer.Deserialize<string>(who)?.Trim('/');
            return found;
        }
        finally
        {
            scanner.Dispose();
            host.Close();
        }
    }

    // A soundcloud.com page kept open while saving DJ finds, so playlist changes go
    // through the signed-in session the same way they do on the site.
    public async Task<SoundCloudSession?> OpenSessionAsync()
    {
        if (environment is null || view.CoreWebView2 is not { } engine)
            return null;
        var cookies = await engine.CookieManager.GetCookiesAsync("https://soundcloud.com");
        if (cookies.FirstOrDefault(c => c.Name == "oauth_token")?.Value is not { Length: > 0 } token)
            return null;

        var page = new WebView2();
        var host = new Window
        {
            Width = 1200, Height = 900, Left = -8000, Top = -8000, WindowStyle = WindowStyle.None,
            ShowInTaskbar = false, ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual,
            Content = page, Title = "Riffle save",
        };
        ShowHidden(host);
        var session = new SoundCloudSession(page, host, token);

        try
        {
            await page.EnsureCoreWebView2Async(environment);
            page.CoreWebView2.IsMuted = true;
            Watch(page.CoreWebView2);

            // the site's own requests carry the app key it uses, so ours can too
            var key = new TaskCompletionSource<string>();
            page.CoreWebView2.WebResourceRequested += (_, e) =>
            {
                if (Uri.TryCreate(e.Request.Uri, UriKind.Absolute, out var uri) && uri.Host == "api-v2.soundcloud.com" &&
                    System.Web.HttpUtility.ParseQueryString(uri.Query)["client_id"] is { Length: > 0 } id)
                    key.TrySetResult(id);
            };
            page.CoreWebView2.Navigate("https://soundcloud.com/you/sets");
            if (await Task.WhenAny(key.Task, Task.Delay(20000)) != key.Task)
            {
                session.Dispose();
                return null;
            }
            session.ClientId = key.Task.Result;
            return session;
        }
        catch (Exception)
        {
            session.Dispose();
            return null;
        }
    }

    static string Resource(string name)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(name)
            ?? throw new InvalidOperationException(name + " is missing from the build");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    public void Dispose()
    {
        view.Dispose();
        window.Close();
    }
}
