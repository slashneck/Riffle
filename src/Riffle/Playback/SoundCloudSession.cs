using System.Text.Json;
using System.Windows;
using Microsoft.Web.WebView2.Wpf;

namespace Riffle.Playback;

// Talks to SoundCloud from inside one of its own pages, with the account that's signed in.
public sealed class SoundCloudSession(WebView2 page, Window host, string token) : IDisposable
{
    int next;

    public string ClientId { get; set; } = "";

    public async Task<(int Status, string Body)> CallAsync(string method, string path, object? body = null)
    {
        int n = ++next;
        var url = $"https://api-v2.soundcloud.com{path}{(path.Contains('?') ? '&' : '?')}client_id={Uri.EscapeDataString(ClientId)}";
        var headers = new Dictionary<string, string> { ["Authorization"] = "OAuth " + token, ["Accept"] = "application/json" };
        var init = new Dictionary<string, object> { ["method"] = method, ["headers"] = headers };
        if (body is not null)
        {
            headers["Content-Type"] = "application/json";
            init["body"] = JsonSerializer.Serialize(body);
        }

        var start = $$"""
            (() => { const box = window.riffleCalls = window.riffleCalls || {};
              fetch({{JsonSerializer.Serialize(url)}}, {{JsonSerializer.Serialize(init)}})
                .then(async r => { box[{{n}}] = { status: r.status, body: await r.text() }; })
                .catch(() => { box[{{n}}] = { status: 0, body: '' }; }); })()
            """;
        var read = $$"""
            (() => { const box = window.riffleCalls || {}; const r = box[{{n}}];
              if (!r) return null; delete box[{{n}}]; return r; })()
            """;

        try
        {
            await page.CoreWebView2.ExecuteScriptAsync(start);
            for (int wait = 0; wait < 80; wait++)
            {
                await Task.Delay(250);
                var raw = await page.CoreWebView2.ExecuteScriptAsync(read);
                if (raw == "null")
                    continue;
                using var doc = JsonDocument.Parse(raw);
                return (doc.RootElement.GetProperty("status").GetInt32(), doc.RootElement.GetProperty("body").GetString() ?? "");
            }
        }
        catch (Exception)
        {
        }
        return (0, "");
    }

    public void Dispose()
    {
        page.Dispose();
        host.Close();
    }
}
