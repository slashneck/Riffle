using System.Text.Json;
using Riffle.Services;

namespace Riffle.Playback;

// Copies DJ finds into a playlist on your SoundCloud account. It only ever adds songs,
// only when you ask, and leaves a pause between changes so SoundCloud never gets a burst.
public sealed class PlaylistSaver(PlayerHost host, Settings settings)
{
    const int Batch = 20;
    const int MaxSongs = 500;
    static readonly TimeSpan Gap = TimeSpan.FromSeconds(5);

    readonly List<long> waiting = [];
    DateTime lastWrite;
    bool running;

    public bool Busy => running;
    public event Action<string>? Said;
    public event Action? BusyChanged;

    // Songs kept one by one wait a little, so a few keeps in a row become one change.
    public void Add(IEnumerable<long> ids, bool now)
    {
        foreach (var id in ids)
        {
            if (!waiting.Contains(id))
                waiting.Add(id);
        }
        if (!running && waiting.Count > 0)
            _ = RunAsync(now ? TimeSpan.Zero : TimeSpan.FromSeconds(10));
    }

    sealed class Target
    {
        public long? Id;
        public string Title = "DJ finds";
        public List<long> Tracks = [];
    }

    async Task RunAsync(TimeSpan wait)
    {
        running = true;
        BusyChanged?.Invoke();
        SoundCloudSession? session = null;
        try
        {
            await Task.Delay(wait);
            session = await host.OpenSessionAsync();
            if (session is null)
            {
                Stop("Couldn't reach SoundCloud to save, are you signed in?");
                return;
            }

            var (target, problem) = await FindTargetAsync(session);
            if (target is null)
            {
                Stop(problem);
                return;
            }

            int added = 0;
            while (true)
            {
                waiting.RemoveAll(target.Tracks.Contains);
                if (waiting.Count == 0)
                    break;
                if (target.Tracks.Count >= MaxSongs)
                {
                    Stop($"{target.Title} on SoundCloud is full at {MaxSongs} songs");
                    return;
                }

                var batch = waiting.Take(Math.Min(Batch, MaxSongs - target.Tracks.Count)).ToList();
                var rest = lastWrite + Gap - DateTime.UtcNow;
                if (rest > TimeSpan.Zero)
                    await Task.Delay(rest);

                bool ok = await WriteAsync(session, target, batch);
                lastWrite = DateTime.UtcNow;
                if (!ok)
                {
                    Stop(added > 0 ? $"SoundCloud stopped the save after {added} songs" : "SoundCloud didn't take the save, try again later");
                    return;
                }
                added += batch.Count;
                if (waiting.Except(target.Tracks).Any())
                    Said?.Invoke($"Saving to SoundCloud  ·  {added} added");
            }

            Said?.Invoke(added switch
            {
                0 => $"Everything is already in {target.Title} on SoundCloud",
                1 => $"Added to {target.Title} on SoundCloud",
                _ => $"{added} songs added to {target.Title} on SoundCloud",
            });
        }
        catch (Exception)
        {
            Stop("Saving to SoundCloud went wrong, try again later");
        }
        finally
        {
            session?.Dispose();
            running = false;
            BusyChanged?.Invoke();
        }
    }

    void Stop(string why)
    {
        waiting.Clear();
        Said?.Invoke(why);
    }

    async Task<(Target?, string)> FindTargetAsync(SoundCloudSession session)
    {
        var (status, body) = await session.CallAsync("GET", "/me");
        if (status != 200)
            return (null, "Couldn't reach SoundCloud to save, are you signed in?");
        long me = JsonDocument.Parse(body).RootElement.GetProperty("id").GetInt64();

        // nothing chosen yet: Riffle makes the playlist on the first save
        if (settings.DjPlaylistUrl is null && settings.DjPlaylistId is null)
            return (new Target(), "");

        (status, body) = settings.DjPlaylistId is { } id
            ? await session.CallAsync("GET", $"/playlists/{id}?representation=full")
            : await session.CallAsync("GET", "/resolve?url=" + Uri.EscapeDataString(settings.DjPlaylistUrl!));
        if (status == 404)
        {
            var gone = settings.DjPlaylistTitle ?? "That playlist";
            settings.DjPlaylistUrl = null;
            settings.DjPlaylistId = null;
            settings.DjPlaylistTitle = null;
            settings.Save();
            return (null, $"{gone} is gone from SoundCloud, the next save makes a new one");
        }
        if (status != 200)
            return (null, "Couldn't read your playlist on SoundCloud, try again later");

        var list = JsonDocument.Parse(body).RootElement;
        if (!list.TryGetProperty("kind", out var kind) || kind.GetString() != "playlist")
            return (null, "That link isn't a playlist");
        long owner = list.TryGetProperty("user_id", out var u) ? u.GetInt64() : list.GetProperty("user").GetProperty("id").GetInt64();
        if (owner != me)
            return (null, "That playlist belongs to someone else, choose one of yours");

        var target = new Target
        {
            Id = list.GetProperty("id").GetInt64(),
            Title = list.TryGetProperty("title", out var t) ? t.GetString() ?? "your playlist" : "your playlist",
            Tracks = list.TryGetProperty("tracks", out var tracks)
                ? tracks.EnumerateArray().Where(e => e.TryGetProperty("id", out _)).Select(e => e.GetProperty("id").GetInt64()).ToList()
                : [],
        };
        settings.DjPlaylistId = target.Id;
        settings.DjPlaylistTitle = target.Title;
        settings.Save();
        return (target, "");
    }

    // SoundCloud takes a playlist's whole song list at once, so the songs already in it
    // always go along. Nothing in it is ever dropped.
    async Task<bool> WriteAsync(SoundCloudSession session, Target target, List<long> batch)
    {
        var songs = target.Tracks.Concat(batch).ToList();
        if (target.Id is { } id)
        {
            var (status, _) = await session.CallAsync("PUT", $"/playlists/{id}", new { playlist = new { tracks = songs } });
            if (status is < 200 or >= 300)
                return false;
        }
        else
        {
            var (status, body) = await session.CallAsync("POST", "/playlists",
                new { playlist = new { title = target.Title, sharing = "private", tracks = songs } });
            if (status is < 200 or >= 300)
                return false;
            var made = JsonDocument.Parse(body).RootElement;
            target.Id = made.GetProperty("id").GetInt64();
            settings.DjPlaylistId = target.Id;
            settings.DjPlaylistUrl = made.TryGetProperty("permalink_url", out var link) ? link.GetString() : null;
            settings.DjPlaylistTitle = target.Title;
            settings.Save();
        }
        target.Tracks = songs;
        return true;
    }
}
