using System.Globalization;
using System.Reflection;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;

namespace Riffle.Cards;

// cards.html in a browser view: draws a card, on screen or to a picture. The page is ours,
// can't reach the network, and everything on it comes in through Draw.
public sealed class CardPage(CoreWebView2 web)
{
    const int Width = 1600, Height = 720;

    public readonly record struct Motion(double Seconds, double Fps)
    {
        public int Frames => (int)Math.Round(Seconds * Fps);
    }

    public async Task LoadAsync()
    {
        web.Settings.AreDefaultContextMenusEnabled = false;
        web.Settings.AreDevToolsEnabled = false;
        web.Settings.IsStatusBarEnabled = false;
        web.Settings.IsZoomControlEnabled = false;
        web.Settings.AreBrowserAcceleratorKeysEnabled = false;
        var loaded = new TaskCompletionSource();
        void Done(object? sender, CoreWebView2NavigationCompletedEventArgs e) => loaded.TrySetResult();
        web.NavigationCompleted += Done;
        web.NavigateToString(Page());
        await loaded.Task;
        web.NavigationCompleted -= Done;
    }

    public async Task<Motion> DrawAsync(string skin, string data, string? lockTitle = null, string? lockText = null)
    {
        var note = lockTitle is null ? "null" : JsonSerializer.Serialize(new { title = lockTitle, text = lockText });
        using var made = JsonDocument.Parse(await RunAsync($"draw({JsonSerializer.Serialize(skin)}, {data}, {note})") ?? "{}");
        return new Motion(made.RootElement.GetProperty("seconds").GetDouble(), made.RootElement.GetProperty("fps").GetDouble());
    }

    public Task PlayAsync() => RunAsync("play()");

    // Pictures come out Width * scale pixels wide.
    public Task ScaleAsync(double scale) => web.CallDevToolsProtocolMethodAsync("Emulation.setDeviceMetricsOverride",
        JsonSerializer.Serialize(new { width = Width, height = Height, deviceScaleFactor = scale, mobile = false }));

    public async Task<byte[]> PictureAsync()
    {
        var answer = await web.CallDevToolsProtocolMethodAsync("Page.captureScreenshot", """{"format":"png"}""");
        using var doc = JsonDocument.Parse(answer);
        return doc.RootElement.GetProperty("data").GetBytesFromBase64();
    }

    public async Task<byte[]> FrameAsync(double seconds)
    {
        await RunAsync($"at({seconds.ToString(CultureInfo.InvariantCulture)})");
        return await PictureAsync();
    }

    async Task<string?> RunAsync(string script)
    {
        var answer = await web.CallDevToolsProtocolMethodAsync("Runtime.evaluate",
            JsonSerializer.Serialize(new { expression = script, awaitPromise = true, returnByValue = true }));
        using var doc = JsonDocument.Parse(answer);
        if (doc.RootElement.TryGetProperty("exceptionDetails", out var wrong))
            throw new InvalidOperationException("The card page failed: " + wrong);
        return doc.RootElement.GetProperty("result").TryGetProperty("value", out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    static string Page()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("Riffle.cards.html")
            ?? throw new InvalidOperationException("cards.html is missing from the build");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}

// Draws cards for copying and saving, in a view that has no window at all.
public sealed class CardRenderer : IDisposable
{
    static readonly IntPtr NoWindow = new(-3);

    readonly CoreWebView2Controller controller;
    readonly CardPage page;
    readonly SemaphoreSlim turn = new(1);
    bool closed;

    CardRenderer(CoreWebView2Controller controller)
    {
        this.controller = controller;
        page = new CardPage(controller.CoreWebView2);
    }

    public static async Task<CardRenderer> StartAsync(CoreWebView2Environment environment)
    {
        var controller = await environment.CreateCoreWebView2ControllerAsync(NoWindow);
        controller.Bounds = new System.Drawing.Rectangle(0, 0, 1600, 720);
        controller.IsVisible = true;
        var renderer = new CardRenderer(controller);
        await renderer.page.LoadAsync();
        return renderer;
    }

    public async Task<byte[]> PictureAsync(string skin, string data, double scale)
    {
        await turn.WaitAsync();
        try
        {
            ObjectDisposedException.ThrowIf(closed, this);
            await page.ScaleAsync(scale);
            await page.DrawAsync(skin, data);
            return await page.PictureAsync();
        }
        finally
        {
            turn.Release();
        }
    }

    // A GIF half the card's size, small enough to post.
    public async Task<byte[]> AnimationAsync(string skin, string data, Action<double> progress)
    {
        await turn.WaitAsync();
        try
        {
            ObjectDisposedException.ThrowIf(closed, this);
            await page.ScaleAsync(0.5);
            var motion = await page.DrawAsync(skin, data);
            var frames = new List<byte[]>();
            for (int i = 0; i < motion.Frames; i++)
            {
                frames.Add(await page.FrameAsync(i / motion.Fps));
                progress((i + 1) * 0.8 / motion.Frames);
                ObjectDisposedException.ThrowIf(closed, this);
            }
            return await Task.Run(() => GifWriter.Write(frames, motion.Fps));
        }
        finally
        {
            turn.Release();
        }
    }

    public void Dispose()
    {
        closed = true;
        controller.Close();
    }
}
