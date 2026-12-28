using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Windows.Threading;
using Riffle.Cards;
using Riffle.Core;
using Riffle.Services;
using Riffle.Themes;
using Windows.Media;

namespace Riffle.Playback;

public sealed class SourceTile : INotifyPropertyChanged
{
    bool selected;
    string status = "";

    public SourceTile(Source source) => Source = source;

    public Source Source { get; }
    public string Title => Source.Title;
    public string Owner => Source.Owner;
    public string? Art => Source.Art;
    public int Count => Source.Tracks.Count;
    public bool Favored => Source.Weight > 1;
    public string Weight => Source.Weight switch { >= 4 => "Most", >= 2 => "More", _ => "" };

    public bool Selected { get => selected; set { selected = value; Changed(); } }
    public string Status { get => status; set { status = value; Changed(); Changed(nameof(Busy)); Changed(nameof(Subtitle)); } }
    public bool Busy => status.Length > 0;
    public string Subtitle
    {
        get
        {
            if (Busy)
                return status;
            if (Count == 0)
                return "Empty or private";
            if (Source.Url.EndsWith("/likes", StringComparison.Ordinal))
                return $"{Source.Owner}  ·  {Count:N0} songs";
            if (Source.Tab == Shelves.Artists)
                return Count == 1 ? "1 upload" : $"{Count:N0} uploads";
            if (Source.Tab == Shelves.Albums && Source.Owner.Length > 0)
                return $"{Source.Owner}  ·  {Count:N0} songs";
            return $"{Count:N0} songs";
        }
    }

    public void Refresh()
    {
        Changed(nameof(Title)); Changed(nameof(Owner)); Changed(nameof(Art)); Changed(nameof(Count));
        Changed(nameof(Subtitle)); Changed(nameof(Favored)); Changed(nameof(Weight));
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    void Changed([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class Player : INotifyPropertyChanged, IDisposable
{
    const int MaxFailuresInARow = 10;
    const double ManualFade = 1.2;

    readonly Settings settings;
    readonly SynchronizationContext ui;
    readonly PlayQueue queue;
    readonly DispatcherTimer watchdog = new() { Interval = TimeSpan.FromSeconds(4) };
    readonly DispatcherTimer saver = new() { Interval = TimeSpan.FromSeconds(20) };
    readonly DispatcherTimer sleepTimer = new() { Interval = TimeSpan.FromSeconds(5) };
    readonly DispatcherTimer coverTimer = new() { Interval = TimeSpan.FromMinutes(30) };
    readonly Dictionary<string, (SourceTile Tile, List<Track> Parts, TaskCompletionSource<bool> Done, bool Manual)> collecting = [];
    MediaControls? media;
    CancellationTokenSource? artRequest;
    CancellationTokenSource? noticeTimer;
    Artwork art = ArtworkService.Placeholder("riffle");
    Track? current;
    float[] waveform = [];
    bool playing, loading, handedOff, counted, signedIn, scrubbing;
    long? preloaded;
    int failures;
    double position, duration;
    Track? blending;
    double blendingDuration;
    long lastProgress;
    string? notice;
    DateTime? sleepAt;
    string? listenLabel;
    readonly Dj dj;
    readonly PlaylistSaver cloud;
    readonly Dictionary<long, string> pickReasons = [];
    int sinceDj;
    bool picking, waitingForPick;
    double heardMs;
    bool firstListen;

    public Player(Settings settings, Library library, PlayerHost host, SynchronizationContext ui)
    {
        this.settings = settings;
        Library = library;
        Host = host;
        this.ui = ui;
        queue = new PlayQueue(Order);

        host.BlockAds = settings.BlockAds;
        host.Message += OnMessage;
        host.AdBlocked += () => Changed(nameof(AdsBlocked));

        foreach (var source in library.Sources)
        {
            ChooseCover(source, source.Art);
            Tiles.Add(new SourceTile(source) { Selected = library.Selected.Contains(source.Id) });
        }

        Theme.Still = settings.UltraPerformance;
        dj = new Dj(library, host, settings, ReadTrack);
        cloud = new PlaylistSaver(host, settings);
        cloud.Said += text => { SaveStatus = text; Changed(nameof(SaveStatus)); Changed(nameof(DjPlaylistLabel)); ShowNotice(text); };
        cloud.BusyChanged += () => Changed(nameof(SavingFinds));
        slowLoad.Tick += (_, _) => { slowLoad.Stop(); SetLoadingSlowly(true); };

        if (library.Queue is { Order.Count: > 0 } state)
        {
            queue.Restore(state);
            if (queue.Current is { } id && library.Tracks.TryGetValue(id, out var track))
            {
                current = track;
                position = library.ResumeMs;
                duration = track.Seconds * 1000.0;
                _ = LoadTrackVisualsAsync(track);
            }
        }

        watchdog.Tick += (_, _) => CheckStalled();
        saver.Tick += (_, _) => SaveProgress();
        sleepTimer.Tick += (_, _) => CheckSleep();
        saver.Start();
        Tiles.CollectionChanged += (_, _) => Changed(nameof(HasSources));
        Theme.Apply(Palette.Default);
    }

    public PlayerHost Host { get; }
    public Library Library { get; }
    public System.Collections.ObjectModel.ObservableCollection<SourceTile> Tiles { get; } = [];
    public PlayQueue Queue => queue;

    public event PropertyChangedEventHandler? PropertyChanged;
    public event Action? ArtChanged;
    public event Action? QueueChanged;
    public event Action? TrackChanged;
    public event Action? WaveformChanged;

    public float[] Spectrum { get; private set; } = new float[24];
    public Artwork Art => art;
    public Track? Current => current;
    public float[] Waveform => waveform;
    public string Title => current?.Title ?? "Nothing playing";
    public string Artist => current?.Artist ?? "Add a playlist to start";
    public string? TrackLink => current?.Link;
    public bool IsPlaying => playing;
    public bool IsLoading => loading;
    public bool IsLoadingSlowly { get; private set; }
    public string? AccountName => settings.AccountName;
    public bool HasSources => Tiles.Count > 0;
    public bool HasQueue => queue.Count > 0;
    public bool HasTrack => current is not null;
    public double Position => position;
    public double Duration => duration;
    public double Progress => duration > 0 ? Math.Clamp(position / duration, 0, 1) : 0;
    public string Elapsed => Clock(position);
    public string Total => Clock(duration);
    public int Round => queue.Round;
    public int RoundPlayed => queue.Count == 0 ? 0 : queue.Played + 1;
    public int RoundSize => queue.Count;
    public int AdsBlocked => Host.AdsBlocked;
    public bool SignedIn { get => signedIn; private set { signedIn = value; Changed(); } }
    public string Notice => notice ?? "";
    public bool IsSleeping => sleepAt is not null;
    public string SleepLabel => sleepAt is { } at ? $"Stops in {Math.Max(1, (int)Math.Ceiling((at - DateTime.Now).TotalMinutes))} min" : "Sleep timer";

    public string RoundLabel => IsPick && settings.DjReasons && PickReason is { } reason ? "DJ  ·  " + reason
        : IsPick ? "DJ pick"
        : DjRaw && settings.DjOn ? "DJ"
        : queue.Count == 0 ? "" : $"Round {queue.Round}  ·  {RoundPlayed:N0} of {queue.Count:N0}";
    public string NowFrom => listenLabel ?? "";

    public Library.Pool SelectionPool => Library.BuildPool(Library.Selected, settings.CatchReuploads, settings.LongestMinutes);

    public string ShuffleLabel
    {
        get
        {
            var count = SelectionPool.Tracks.Count;
            return count == 0 ? "Pick playlists to shuffle" : $"Shuffle {count:N0} songs";
        }
    }

    public string SelectionDetail
    {
        get
        {
            var pool = SelectionPool;
            var parts = new List<string>();
            int picked = Library.Selected.Count;
            if (picked > 1)
                parts.Add($"{picked} playlists merged");
            if (pool.Duplicates > 0)
                parts.Add($"{pool.Duplicates:N0} duplicate{(pool.Duplicates == 1 ? "" : "s")} removed");
            if (pool.Unplayable > 0)
                parts.Add($"{pool.Unplayable:N0} preview only");
            return string.Join("  ·  ", parts);
        }
    }

    public double Volume
    {
        get => settings.Volume;
        set
        {
            value = Math.Clamp(Math.Round(value, 3), 0, 1);
            if (Math.Abs(settings.Volume - value) < 0.0005)
                return;
            settings.Volume = value;
            Host.Send(new { cmd = "volume", v = value });
            Changed();
        }
    }

    public double Crossfade
    {
        get => settings.Crossfade;
        set { settings.Crossfade = Math.Round(value); settings.Save(); Changed(); Changed(nameof(CrossfadeLabel)); }
    }

    public string CrossfadeLabel => settings.Crossfade <= 0 ? "Off" : $"{settings.Crossfade:0} s";

    public string Mode
    {
        get => settings.Mode;
        set
        {
            if (settings.Mode == value)
                return;
            settings.Mode = value;
            settings.Save();
            Changed();
            queue.ReshuffleUpcoming();
            AfterQueueEdit();
        }
    }

    public bool CatchReuploads
    {
        get => settings.CatchReuploads;
        set { settings.CatchReuploads = value; settings.Save(); Changed(); SelectionChanged(); RefreshPool(); }
    }

    public int LongestMinutes
    {
        get => settings.LongestMinutes;
        set { settings.LongestMinutes = value; settings.Save(); Changed(); SelectionChanged(); RefreshPool(); }
    }

    public bool ShowTile { get => settings.ShowTile; set { settings.ShowTile = value; settings.Save(); Changed(); } }
    public bool ResumeOnStart { get => settings.ResumeOnStart; set { settings.ResumeOnStart = value; settings.Save(); Changed(); } }

    public bool UltraPerformance
    {
        get => settings.UltraPerformance;
        set
        {
            settings.UltraPerformance = value;
            settings.Save();
            Theme.Still = value;
            if (value)
            {
                artRequest?.Cancel();
                waveform = [];
                Spectrum = new float[24];
                WaveformChanged?.Invoke();
                Theme.Apply(Palette.Default);
            }
            else if (current is not null)
            {
                _ = LoadTrackVisualsAsync(current);
            }
            PushTap();
            PushMedia();
            ArtChanged?.Invoke();
            Changed();
        }
    }

    // ---- DJ ----

    public bool DjOn
    {
        get => settings.DjOn;
        set
        {
            settings.DjOn = value;
            settings.Save();
            if (!value)
            {
                waitingForPick = false;
                queue.RemoveUpcomingGuests();
                preloaded = null;
                AfterQueueEdit();
                if (playing)
                    PreloadNext();
            }
            else
            {
                // the first pick comes right after this song, so you hear it's on
                sinceDj = Math.Max(sinceDj, DjBrain.Gap(settings.DjAmount));
                if (playing)
                    _ = ScheduleGuestAsync();
            }
            Changed();
            Changed(nameof(RoundLabel));
        }
    }

    public string DjAmount
    {
        get => settings.DjAmount;
        set
        {
            settings.DjAmount = value;
            settings.Save();
            Changed();
            Changed(nameof(RoundLabel));
            if (settings.DjOn && playing)
                _ = ScheduleGuestAsync();
        }
    }

    public double DjNewShare
    {
        get => settings.DjNewShare;
        set { settings.DjNewShare = Math.Clamp(value, 0, 1); settings.Save(); Changed(); }
    }

    public bool DjReasons
    {
        get => settings.DjReasons;
        set { settings.DjReasons = value; settings.Save(); Changed(); Changed(nameof(RoundLabel)); }
    }

    // Raw: only picks, from what you've listened to, when asked for or when nothing is selected.
    bool DjRaw => settings.DjAmount == "Raw" || Library.Selected.Count == 0;

    public bool IsPick => current is not null && queue.IsGuest(current.Id);
    public string? PickReason => current is not null && pickReasons.TryGetValue(current.Id, out var reason) ? reason : null;
    public bool IsKept => current is not null && Library.Sources.FirstOrDefault(s => s.Url == Library.DjFindsUrl)?.Tracks.Contains(current.Id) == true;

    public void StartDj()
    {
        queue.Start([]);
        listenLabel = "DJ";
        Changed(nameof(NowFrom));
        sinceDj = 0;
        waitingForPick = true;
        ShowNotice("The DJ is picking");
        AfterQueueEdit();
        _ = ScheduleGuestAsync();
    }

    async Task ScheduleGuestAsync()
    {
        if (!settings.DjOn || picking || queue.GuestAhead)
            return;
        bool raw = DjRaw;
        if (!waitingForPick && sinceDj < (raw ? 0 : DjBrain.Gap(settings.DjAmount)))
            return;

        picking = true;
        try
        {
            var pool = SelectionPool.Tracks;
            var exclude = pool.Select(t => t.Id).Concat(queue.Order).ToHashSet();
            var seedsFrom = raw ? Listened() : pool;
            var pick = await dj.PickAsync(seedsFrom, current, exclude);
            if (pick is null)
            {
                if (waitingForPick)
                    ShowNotice("The DJ couldn't find anything right now");
                return;
            }
            if (!settings.DjOn || queue.GuestAhead)
                return;

            queue.InsertGuest(pick.Track.Id);
            pickReasons[pick.Track.Id] = pick.Reason;
            preloaded = null;
            Library.Save();
            AfterQueueEdit();
            if (waitingForPick)
            {
                waitingForPick = false;
                if (queue.Current != pick.Track.Id)
                    queue.Advance();
                PlayCurrent(0);
                AfterAdvance();
            }
            else if (playing)
            {
                PreloadNext();
            }
        }
        finally
        {
            picking = false;
        }
    }

    // What raw mode starts from: songs you've played and kept, or your whole library before that.
    List<Track> Listened()
    {
        var finds = Library.Sources.FirstOrDefault(s => s.Url == Library.DjFindsUrl)?.Tracks ?? [];
        var heard = Library.Plays.Keys.Concat(finds).Where(Library.Tracks.ContainsKey).Select(id => Library.Tracks[id]).ToList();
        return heard.Count >= 5 ? heard : Library.Sources.SelectMany(s => s.Tracks).Distinct().Where(Library.Tracks.ContainsKey).Select(id => Library.Tracks[id]).ToList();
    }

    void AfterSongStarted()
    {
        if (current is null)
            return;
        if (queue.IsGuest(current.Id))
            sinceDj = 0;
        else
            sinceDj++;
        Changed(nameof(IsPick));
        Changed(nameof(PickReason));
        Changed(nameof(IsKept));
        Changed(nameof(RoundLabel));
        _ = ScheduleGuestAsync();
    }

    // A song left within its first 30 seconds counts as skipped.
    void NoteSkip()
    {
        if (current is not { } track || !playing || loading || position >= 30000)
            return;
        Library.Skips[track.Id] = Library.Skips.GetValueOrDefault(track.Id) + 1;
        if (queue.IsGuest(track.Id))
            dj.Learn(track, DjLesson.Skip);
    }

    public void KeepCurrent()
    {
        if (current is not { } track)
            return;
        var finds = Library.Sources.FirstOrDefault(s => s.Url == Library.DjFindsUrl);
        if (finds is null)
        {
            finds = new Source { Url = Library.DjFindsUrl, Title = "DJ finds", Owner = "Riffle", Synced = DateTime.UtcNow };
            Library.Sources.Add(finds);
            Tiles.Add(new SourceTile(finds));
        }
        if (!finds.Tracks.Contains(track.Id))
        {
            finds.Tracks.Insert(0, track.Id);
            finds.Art = track.Art ?? finds.Art;
            dj.Learn(track, DjLesson.Keep);
            if (settings.DjSaveOnKeep && SignedIn)
                cloud.Add([track.Id], now: false);
        }
        Tiles.FirstOrDefault(t => t.Source == finds)?.Refresh();
        Library.Save();
        Changed(nameof(IsKept));
        ShowNotice("Kept in DJ finds");
    }

    // ---- share cards ----

    public string CardSkin
    {
        get => settings.CardSkin;
        set { settings.CardSkin = value; settings.Save(); }
    }

    public bool MonthlyRecap
    {
        get => settings.MonthlyRecap;
        set
        {
            if (settings.MonthlyRecap == value)
                return;
            BankMonths();
            settings.MonthlyRecap = value;
            settings.RecapSince = value ? DateTime.Now : null;
            settings.Save();
            Changed();
        }
    }

    public void DeleteRecapHistory()
    {
        BankMonths();
        ListeningLog.Delete();
        if (settings.MonthlyRecap)
            settings.RecapSince = DateTime.Now;
        settings.Save();
        Changed(nameof(MonthlyRecap));
    }

    public bool IsUnlocked(CardSkin skin) => skin.Goal.Length == 0 || settings.UnlockedSkins.Contains(skin.Id);

    public double SkinProgress(CardSkin skin) =>
        skin.Have?.Invoke(Library) ?? settings.RecapMonths + FullMonths();

    int FullMonths() => settings.RecapSince is null ? 0 : Cards.CardSkin.FullMonths(settings.RecapSince, ListeningLog.Read(), DateTime.Now);

    // finished months stay counted when the recap is switched off or its history deleted
    void BankMonths() => settings.RecapMonths += FullMonths();

    // Once unlocked a skin stays, whatever happens to the counts later.
    public void UnlockSkins(bool announce)
    {
        var fresh = Cards.CardSkin.All.Where(s => !IsUnlocked(s) && (s.Have is not null || RecapMayBeReady(s)) && SkinProgress(s) >= s.Need).ToList();
        if (fresh.Count == 0)
            return;
        settings.UnlockedSkins.AddRange(fresh.Select(s => s.Id));
        settings.Save();
        if (announce)
            ShowNotice(fresh.Count == 1 ? $"New card skin: {fresh[0].Name}" : $"{fresh.Count} new card skins");
    }

    // saves reading the whole log after every song
    bool RecapMayBeReady(CardSkin skin) => settings.RecapSince is { } since && since.AddMonths((int)skin.Need - settings.RecapMonths) <= DateTime.Now.AddDays(1);

    // ---- DJ finds on SoundCloud ----

    public bool SavingFinds => cloud.Busy;
    public string SaveStatus { get; private set; } = "";
    public string DjPlaylistLabel => settings.DjPlaylistUrl is null && settings.DjPlaylistId is null
        ? "Saves to a new private playlist"
        : $"Saves to {settings.DjPlaylistTitle ?? "your playlist"}";

    public bool DjSaveOnKeep
    {
        get => settings.DjSaveOnKeep;
        set { settings.DjSaveOnKeep = value; settings.Save(); Changed(); }
    }

    // Your own playlists Riffle knows about. SoundCloud says no to anyone else's.
    public IReadOnlyList<Source> SaveTargets => Library.Sources.Where(s => s.Url.Contains("/sets/", StringComparison.Ordinal)).ToList();

    public void ChooseSaveTarget(Source? source)
    {
        settings.DjPlaylistUrl = source?.Url;
        settings.DjPlaylistId = null;
        settings.DjPlaylistTitle = source?.Title;
        settings.Save();
        Changed(nameof(DjPlaylistLabel));
    }

    public void SaveFindsToSoundCloud()
    {
        if (!SignedIn)
        {
            ShowNotice("Sign in to save to SoundCloud");
            return;
        }
        var finds = Library.Sources.FirstOrDefault(s => s.Url == Library.DjFindsUrl)?.Tracks ?? [];
        if (finds.Count == 0)
        {
            ShowNotice("No DJ finds to save yet");
            return;
        }
        // newest finds are first in Riffle, they go last on SoundCloud
        cloud.Add(Enumerable.Reverse(finds).ToList(), now: true);
    }

    // ---- blocked songs ----

    public IReadOnlyList<BlockedSong> BlockedSongs => Library.NeverPlay
        .Select(id => Library.Tracks.TryGetValue(id, out var t) ? new BlockedSong(id, t.Title, t.Artist) : new BlockedSong(id, "A song no longer in your library", ""))
        .OrderBy(b => b.Title, StringComparer.CurrentCultureIgnoreCase)
        .ToList();

    public void Allow(long id)
    {
        if (!Library.NeverPlay.Remove(id))
            return;
        Library.Save();
        Changed(nameof(NeverCount));
        SelectionChanged();
        RefreshPool();
    }

    public bool OverlayOnChange
    {
        get => settings.OverlayOnChange;
        set { settings.OverlayOnChange = value; settings.Save(); Changed(); }
    }

    public bool OverlayAlways
    {
        get => settings.OverlayAlways;
        set { settings.OverlayAlways = value; settings.Save(); Changed(); }
    }

    public string OverlayCorner
    {
        get => settings.OverlayCorner;
        set { settings.OverlayCorner = value; settings.Save(); Changed(); }
    }

    public bool CheckForUpdates
    {
        get => settings.CheckForUpdates;
        set { settings.CheckForUpdates = value; settings.Save(); Changed(); }
    }

    public bool FollowCover
    {
        get => settings.FollowCover;
        set { settings.FollowCover = value; settings.Save(); Theme.Apply(value && !Theme.Still ? art.Palette : Palette.Default); Changed(); }
    }

    public bool BlockAds
    {
        get => settings.BlockAds;
        set { settings.BlockAds = value; Host.BlockAds = value; settings.Save(); Changed(); }
    }

    public bool EvenLoudness
    {
        get => settings.EvenLoudness;
        set { settings.EvenLoudness = value; settings.Save(); Changed(); PushTap(); }
    }

    public bool StartWithWindows
    {
        get => Autostart.Enabled;
        set { try { Autostart.Enabled = value; } catch (Exception) { } Changed(); }
    }

    public string EqPreset
    {
        get => settings.EqPreset;
        set
        {
            settings.EqPreset = value;
            double[] gains = value switch
            {
                "Warm" => [3, 1.5, 0, -1, -2],
                "Bass" => [8, 2, -1, 0, 0],
                "Clear" => [-1, -1.5, 0, 3, 4],
                "Night" => [-3, 0, 1, -2, -6],
                _ => [0, 0, 0, 0, 0],
            };
            settings.Bands = EqBand.Default();
            for (int i = 0; i < gains.Length; i++)
                settings.Bands[i].Gain = gains[i];
            settings.Save();
            Changed();
            Changed(nameof(Bands));
            PushTap();
        }
    }

    public List<EqBand> Bands => settings.Bands;

    public void BandsEdited()
    {
        if (settings.EqPreset != "Custom")
        {
            settings.EqPreset = "Custom";
            Changed(nameof(EqPreset));
        }
        settings.Save();
        PushTap();
    }

    // extra dB at the end of the chain, kept clean by the limiter
    public double Boost
    {
        get => settings.Boost;
        set { settings.Boost = value; settings.Save(); Changed(); PushTap(); }
    }

    void PushTap() => Host.Send(new
    {
        cmd = "tap",
        settings = new
        {
            bands = settings.Bands.Select(b => new { type = b.Type, freq = b.Freq, gain = b.Gain, q = b.Q }),
            boost = settings.Boost,
            level = settings.EvenLoudness,
            meter = !settings.UltraPerformance,
        },
    });

    // A playlist's own artwork when it has one, otherwise the cover of its first song,
    // the same as SoundCloud shows it.
    void ChooseCover(Source source, string? offered)
    {
        if (offered is not null && offered.Contains("artworks-", StringComparison.Ordinal))
            source.Art = offered;
        else
            source.Art = source.Tracks.Select(id => Library.Tracks.GetValueOrDefault(id)?.Art).FirstOrDefault(a => a is not null) ?? offered;
    }

    // Picks up new names and covers changed on SoundCloud, without reloading any songs.
    async Task RefreshCoversAsync()
    {
        foreach (var tile in Tiles.ToList())
        {
            var source = tile.Source;
            if (collecting.ContainsKey(source.Id) || source.Url.StartsWith("riffle:", StringComparison.Ordinal))
                continue;

            var (title, _, picture) = await ArtworkService.DescribeAsync(source.Url, CancellationToken.None);
            bool isList = !source.Url.EndsWith("/likes", StringComparison.Ordinal) && !source.Url.EndsWith("/tracks", StringComparison.Ordinal);
            if (title is not null && isList)
                source.Title = title;
            ChooseCover(source, picture);
            tile.Refresh();
            await Task.Delay(120);
        }
        Library.Save();
    }

    public async Task StartUpAsync(bool resume, bool recovered = false)
    {
        Host.Send(new { cmd = "volume", v = settings.Volume });
        PushTap();
        SignedIn = await Host.IsSignedInAsync();
        _ = FindAccountNameAsync();
        coverTimer.Tick += (_, _) => { if (!Theme.Still) _ = RefreshCoversAsync(); };
        coverTimer.Start();
        if (!Theme.Still)
            _ = RefreshCoversAsync();
        if (resume && (settings.ResumeOnStart || recovered) && settings.WasPlaying && current is not null)
        {
            Resume();
        }
        else if (current is not null)
        {
            // ready before anyone asks, so the first press of play has less to wait for
            Host.Send(new { cmd = "preload", id = current.Id, url = Url(current) });
        }
    }

    public async Task RefreshSignInAsync()
    {
        SignedIn = await Host.IsSignedInAsync();
        await FindAccountNameAsync();
    }

    public void SignOut()
    {
        Host.SignOut();
        SignedIn = false;
        settings.AccountName = null;
        settings.Save();
        Changed(nameof(AccountName));
    }

    async Task FindAccountNameAsync()
    {
        if (!SignedIn || settings.AccountName is not null)
            return;
        try
        {
            if (await Host.FindUserAsync() is not { Length: > 0 } user)
                return;
            var (title, owner, _) = await ArtworkService.DescribeAsync("https://soundcloud.com/" + user, CancellationToken.None);
            settings.AccountName = owner ?? title ?? user;
            settings.Save();
            Changed(nameof(AccountName));
        }
        catch (Exception)
        {
        }
    }

    readonly DispatcherTimer slowLoad = new() { Interval = TimeSpan.FromMilliseconds(300) };

    void SetLoading(bool value)
    {
        loading = value;
        Changed(nameof(IsLoading));
        slowLoad.Stop();
        if (value)
            slowLoad.Start();
        else
            SetLoadingSlowly(false);
    }

    void SetLoadingSlowly(bool value)
    {
        if (IsLoadingSlowly == value)
            return;
        IsLoadingSlowly = value;
        Changed(nameof(IsLoadingSlowly));
    }

    public void AttachMediaControls(IntPtr window)
    {
        try
        {
            media = new MediaControls(window, ui);
            media.ButtonPressed += button =>
            {
                switch (button)
                {
                    case SystemMediaTransportControlsButton.Play: Resume(); break;
                    case SystemMediaTransportControlsButton.Pause: Pause(); break;
                    case SystemMediaTransportControlsButton.Next: Next(); break;
                    case SystemMediaTransportControlsButton.Previous: Previous(); break;
                }
            };
        }
        catch (Exception)
        {
            media = null;
        }
    }

    // ---- shuffle ----

    List<long> Order(IReadOnlyCollection<long> ids)
    {
        var tracks = ids.Where(Library.Tracks.ContainsKey).Select(id => Library.Tracks[id]).ToList();
        var mode = Enum.TryParse<ShuffleMode>(settings.Mode, out var parsed) ? parsed : ShuffleMode.True;
        return Shuffler.Order(tracks, mode, t => Library.WeightOf(t.Id), t => Library.Plays.GetValueOrDefault(t.Id))
            .Select(t => t.Id).ToList();
    }

    public void ShuffleSelection()
    {
        var pool = SelectionPool.Tracks;
        if (pool.Count == 0)
            return;
        queue.Start(pool.Select(t => t.Id).ToList());
        failures = 0;
        listenLabel = Library.Selected.Count == 1
            ? Library.Sources.FirstOrDefault(s => s.Id == Library.Selected[0])?.Title
            : $"{Library.Selected.Count} playlists merged";
        Changed(nameof(NowFrom));
        PlayCurrent(fade: settings.Crossfade > 0 ? ManualFade : 0);
        AfterQueueEdit();
    }

    public void Reshuffle()
    {
        queue.ReshuffleUpcoming();
        preloaded = null;
        AfterQueueEdit();
        PreloadNext();
        ShowNotice("Reshuffled what's left");
    }

    void RefreshPool()
    {
        if (queue.Count == 0)
            return;
        queue.Merge(SelectionPool.Tracks.Select(t => t.Id).ToList());
        AfterQueueEdit();
    }

    void AfterQueueEdit()
    {
        Library.Queue = queue.Save();
        preloaded = null;
        Changed(nameof(HasQueue));
        Changed(nameof(RoundLabel));
        QueueChanged?.Invoke();
        if (playing)
            PreloadNext();
    }

    // ---- playback ----

    void PlayCurrent(double fade, int at = 0)
    {
        blending = null;
        if (queue.Current is not { } id || !Library.Tracks.TryGetValue(id, out var track))
            return;

        SetCurrent(track);
        position = at;
        handedOff = false;
        counted = false;
        lastProgress = Environment.TickCount64;
        watchdog.Start();
        SetLoading(true);
        Host.Send(new { cmd = "play", id, url = Url(track), fade, at });
        AfterSongStarted();
    }

    void SetCurrent(Track track)
    {
        FinishListen();
        current = track;
        duration = track.Seconds * 1000.0;
        position = 0;
        waveform = [];
        Changed(nameof(Title));
        Changed(nameof(Artist));
        Changed(nameof(Current));
        Changed(nameof(TrackLink));
        Changed(nameof(RoundLabel));
        TimeChanged();
        WaveformChanged?.Invoke();
        TrackChanged?.Invoke();
        _ = LoadTrackVisualsAsync(track);
        PushMedia();
    }

    // A private song only plays with the key that came with its private link.
    static string Url(Track track) => track.Secret is { Length: > 0 } secret
        ? $"https://api.soundcloud.com/tracks/{track.Id}?secret_token={Uri.EscapeDataString(secret)}"
        : track.Link ?? $"https://api.soundcloud.com/tracks/{track.Id}";

    async Task LoadTrackVisualsAsync(Track track)
    {
        artRequest?.Cancel();
        if (Theme.Still)
            return;
        var cts = artRequest = new CancellationTokenSource();
        _ = LoadWaveformAsync(track, cts);

        var next = await ArtworkService.LoadAsync(track.Art, cts.Token) ?? ArtworkService.Placeholder(track.Artist);
        if (cts.IsCancellationRequested)
            return;

        art = next;
        Changed(nameof(Art));
        ArtChanged?.Invoke();
        PushMedia();
        try { Theme.Apply(settings.FollowCover ? art.Palette : Palette.Default); }
        catch (InvalidOperationException) { }
    }

    async Task LoadWaveformAsync(Track track, CancellationTokenSource cts)
    {
        var wave = await ArtworkService.WaveformAsync(track.Wave, cts.Token);
        if (cts.IsCancellationRequested || wave is null)
            return;
        waveform = wave;
        WaveformChanged?.Invoke();
    }

    public void Toggle()
    {
        if (loading)
            return;
        if (playing)
            Pause();
        else
            Resume();
    }

    public void Pause()
    {
        if (!playing)
            return;
        SetPlaying(false);
        watchdog.Stop();
        Host.Send(new { cmd = "pause", fade = 0.25 });
        SaveProgress();
    }

    bool engineHasTrack;

    public void Resume()
    {
        if (playing)
            return;
        if (current is null || queue.Count == 0)
        {
            if (settings.DjOn && DjRaw)
                StartDj();
            else
                ShuffleSelection();
            return;
        }
        if (engineHasTrack)
        {
            SetPlaying(true);
            lastProgress = Environment.TickCount64;
            watchdog.Start();
            Host.Send(new { cmd = "resume" });
        }
        else
        {
            PlayCurrent(0, (int)position);
        }
    }

    public void Next()
    {
        if (queue.Count == 0)
            return;
        NoteSkip();
        if (settings.DjOn && DjRaw && queue.PeekNext() is null)
        {
            waitingForPick = true;
            ShowNotice("The DJ is picking");
            _ = ScheduleGuestAsync();
            return;
        }
        queue.Advance();
        PlayCurrent(settings.Crossfade > 0 ? ManualFade : 0);
        AfterAdvance();
    }

    public void Previous()
    {
        if (position > 6000)
        {
            Seek(0);
            return;
        }
        queue.Back();
        PlayCurrent(settings.Crossfade > 0 ? ManualFade : 0);
        AfterAdvance();
    }

    public void PlayFromQueue(long id)
    {
        queue.Jump(id);
        PlayCurrent(settings.Crossfade > 0 ? ManualFade : 0);
        AfterAdvance();
    }

    public void PlayNextInQueue(long id)
    {
        queue.PlayNext(id);
        AfterQueueEdit();
        ShowNotice("Plays next");
    }

    public void NeverPlay(long id)
    {
        if (queue.IsGuest(id) && Library.Tracks.TryGetValue(id, out var picked))
            dj.Learn(picked, DjLesson.Block);
        Library.NeverPlay.Add(id);
        bool isCurrent = current?.Id == id;
        queue.Remove(id);
        if (isCurrent && queue.Count > 0)
        {
            PlayCurrent(ManualFade);
            AfterAdvance();
        }
        AfterQueueEdit();
        Library.Save();
        Changed(nameof(NeverCount));
        SelectionChanged();
        ShowNotice("Won't play again");
    }

    public void NeverPlayCurrent()
    {
        if (current is { } track)
            NeverPlay(track.Id);
    }

    public int NeverCount => Library.NeverPlay.Count;

    public void ClearNever()
    {
        Library.NeverPlay.Clear();
        Library.Save();
        Changed(nameof(NeverCount));
        SelectionChanged();
        RefreshPool();
    }

    void AfterAdvance()
    {
        preloaded = null;
        Library.Queue = queue.Save();
        Changed(nameof(RoundLabel));
        QueueChanged?.Invoke();
    }

    // while the progress bar is held the time follows the mouse, the player jumps on release
    public void ScrubTo(double fraction)
    {
        scrubbing = true;
        position = Math.Clamp(fraction, 0, 1) * duration;
        TimeChanged();
    }

    public void Seek(double ms)
    {
        scrubbing = false;
        position = ms;
        handedOff = false;
        TimeChanged();
        Host.Send(new { cmd = "seek", ms });
    }

    public void SeekFraction(double fraction) => Seek(Math.Clamp(fraction, 0, 1) * duration);

    void PreloadNext()
    {
        if (queue.PeekNext() is not { } id || preloaded == id || !Library.Tracks.TryGetValue(id, out var track))
            return;
        preloaded = id;
        Host.Send(new { cmd = "preload", id, url = Url(track) });
    }

    void OnMessage(JsonElement m)
    {
        switch (m.GetProperty("t").GetString())
        {
            case "playing":
                OnPlaying(m);
                break;
            case "progress":
                OnProgress(m);
                break;
            case "halfway":
                FinishBlend(m.GetProperty("id").GetInt64());
                break;
            case "finished":
                OnFinished(m.GetProperty("id").GetInt64());
                break;
            case "failed":
                OnFailed(m.GetProperty("id").GetInt64(), m.GetProperty("why").GetString());
                break;
            case "spectrum":
                ReadSpectrum(m.GetProperty("bands"));
                break;
            case "collect-progress":
                if (collecting.TryGetValue(m.GetProperty("id").GetString()!, out var job))
                    job.Tile.Status = $"Loading {m.GetProperty("count").GetInt32():N0} songs";
                break;
            case "collect-part":
                if (collecting.TryGetValue(m.GetProperty("id").GetString()!, out var part))
                    foreach (var t in m.GetProperty("tracks").EnumerateArray())
                        part.Parts.Add(ReadTrack(t));
                break;
            case "collect-done":
                FinishCollect(m.GetProperty("id").GetString()!, true);
                break;
            case "collect-failed":
                FinishCollect(m.GetProperty("id").GetString()!, false);
                break;
            case "described":
                dj.OnDescribed(m.GetProperty("id").GetString()!, m);
                break;
        }
    }

    void FinishBlend(long id)
    {
        if (blending is not { } track || track.Id != id)
            return;
        blending = null;
        SetCurrent(track);
        counted = false;
        handedOff = false;
        if (blendingDuration > 0)
        {
            duration = blendingDuration;
            blendingDuration = 0;
        }
        TimeChanged();
        AfterAdvance();
        PreloadNext();
        AfterSongStarted();
    }

    void OnPlaying(JsonElement m)
    {
        if (blending is { } incoming && m.GetProperty("id").GetInt64() == incoming.Id)
        {
            blendingDuration = m.TryGetProperty("dur", out var incomingLength) ? incomingLength.GetDouble() : 0;
            failures = 0;
            lastProgress = Environment.TickCount64;
            return;
        }

        SetLoading(false);
        engineHasTrack = true;
        failures = 0;
        SetPlaying(true);
        lastProgress = Environment.TickCount64;

        // SoundCloud's own details are always the freshest
        if (m.TryGetProperty("dur", out var dur) && dur.GetDouble() > 0)
        {
            duration = dur.GetDouble();
            TimeChanged();
        }

        PreloadNext();
    }

    void OnProgress(JsonElement m)
    {
        if (current is null || m.GetProperty("id").GetInt64() != current.Id)
            return;

        lastProgress = Environment.TickCount64;
        if (scrubbing)
            return;
        double before = position;
        position = m.GetProperty("pos").GetDouble();
        TimeChanged();

        // only what was really heard adds up, jumping ahead doesn't
        double step = position - before is > 0 and < 3000 ? position - before : 0;
        heardMs += step;
        if (counted)
            Library.TotalMinutes += step / 60000;

        if (!counted && position > Math.Min(30000, duration * 0.5))
        {
            counted = true;
            firstListen = !Library.Plays.ContainsKey(current.Id);
            Library.LastPlayed[current.Id] = DateTime.UtcNow;
            Library.Plays[current.Id] = Library.Plays.GetValueOrDefault(current.Id) + 1;
            Library.TotalPlays++;
            Library.TotalMinutes += heardMs / 60000;
        }

        // hand over to the next song early enough for the two to overlap
        double fade = settings.Crossfade;
        if (playing && !handedOff && blending is null && fade > 0 && duration > (fade + 2) * 1000 && position >= duration - fade * 1000 && queue.PeekNext() == preloaded && preloaded is not null)
        {
            handedOff = true;
            if (queue.Advance() is { } next && Library.Tracks.TryGetValue(next, out var incoming))
            {
                // the old song is still what you hear: the display moves on halfway through the fade
                blending = incoming;
                lastProgress = Environment.TickCount64;
                Host.Send(new { cmd = "play", id = next, url = Url(incoming), fade, at = 0 });
                preloaded = null;
                Library.Queue = queue.Save();
                QueueChanged?.Invoke();
            }
        }
    }

    // The song is over or left: note it for the recap and see whether it unlocked a card skin.
    void FinishListen()
    {
        if (counted && current is { } track)
        {
            if (settings.MonthlyRecap)
                ListeningLog.Add(new Listen(DateTime.Now, track.Id, (int)(heardMs / 1000), IsDjFind(track.Id), firstListen));
            UnlockSkins(announce: true);
        }
        counted = false;
        heardMs = 0;
    }

    bool IsDjFind(long id) =>
        pickReasons.TryGetValue(id, out var reason) && reason.StartsWith("New", StringComparison.Ordinal)
        || Library.Sources.FirstOrDefault(s => s.Url == Library.DjFindsUrl)?.Tracks.Contains(id) == true;

    void OnFinished(long id)
    {
        // the next song is already on its way in
        if (current?.Id != id || !playing || blending is not null)
            return;
        if (settings.DjOn && DjRaw && queue.PeekNext() is null)
        {
            // the next pick is still on its way: it starts as soon as it's found
            watchdog.Stop();
            waitingForPick = true;
            ShowNotice("The DJ is picking");
            _ = ScheduleGuestAsync();
            return;
        }
        queue.Advance();
        PlayCurrent(0);
        AfterAdvance();
    }

    void OnFailed(long id, string? why)
    {
        if (blending?.Id == id)
        {
            SetCurrent(blending);
            blending = null;
        }

        if (current?.Id != id)
        {
            // only the song waiting in the wings failed, nothing is interrupted
            if (preloaded == id)
                preloaded = null;
            return;
        }

        // A song that can't play leaves this round without stopping the music.
        SetLoading(false);
        queue.Remove(id);
        if (why == "preview" && Library.Tracks.TryGetValue(id, out var track))
        {
            track.Policy = "SNIP";
            Library.Save();
        }

        if (++failures >= MaxFailuresInARow || queue.Count == 0)
        {
            SetPlaying(false);
            watchdog.Stop();
            ShowNotice("Can't reach SoundCloud right now");
            return;
        }
        if (Library.Tracks.TryGetValue(id, out var skipped))
            ShowNotice($"Couldn't play {skipped.Title}, skipped it");
        PlayCurrent(0);
        AfterAdvance();
    }

    void CheckStalled()
    {
        // nothing from the player for a long while: move on rather than sit in silence
        if (playing || loading)
        {
            // a song that's still loading gets longer than one that went quiet
            if (Environment.TickCount64 - lastProgress > (loading ? 60000 : 25000) && current is { } track)
                OnFailed(track.Id, "stalled");
        }
    }

    void ReadSpectrum(JsonElement bands)
    {
        var next = new float[24];
        int i = 0;
        foreach (var value in bands.EnumerateArray())
        {
            if (i >= next.Length)
                break;
            next[i++] = value.GetSingle();
        }
        Spectrum = next;
    }

    void SetPlaying(bool value)
    {
        if (playing == value)
            return;
        playing = value;
        settings.WasPlaying = value;
        settings.Save();
        if (!value)
            Spectrum = new float[24];
        Changed(nameof(IsPlaying));
        media?.SetPlaying(value);
    }

    void TimeChanged()
    {
        Changed(nameof(Position));
        Changed(nameof(Duration));
        Changed(nameof(Progress));
        Changed(nameof(Elapsed));
        Changed(nameof(Total));
    }

    void PushMedia()
    {
        if (current is null)
            return;
        media?.Show(current.Title, current.Artist, listenLabel ?? "Riffle", Theme.Still ? null : art.Bytes);
    }

    static string Clock(double ms)
    {
        var s = (int)(ms / 1000);
        return s >= 3600 ? $"{s / 3600}:{s / 60 % 60:00}:{s % 60:00}" : $"{s / 60}:{s % 60:00}";
    }

    // ---- library ----

    public void ToggleSource(SourceTile tile)
    {
        tile.Selected = !tile.Selected;
        if (tile.Selected)
            Library.Selected.Add(tile.Source.Id);
        else
            Library.Selected.Remove(tile.Source.Id);
        SelectionChanged();
    }

    public void SelectionChanged()
    {
        Changed(nameof(ShuffleLabel));
        Changed(nameof(SelectionDetail));
        Changed(nameof(CanShuffle));
        Library.Save();
    }

    public bool CanShuffle => SelectionPool.Tracks.Count > 0;

    public void SetWeight(SourceTile tile, double weight)
    {
        tile.Source.Weight = weight;
        tile.Refresh();
        Library.Save();
    }

    public void RemoveSource(SourceTile tile)
    {
        Tiles.Remove(tile);
        Library.Sources.Remove(tile.Source);
        Library.Selected.Remove(tile.Source.Id);
        var used = Library.Sources.SelectMany(s => s.Tracks).Concat(Library.NeverPlay).Concat(Library.Plays.Keys).Concat(Library.DjPicks.Keys).Concat(queue.Order).ToHashSet();
        foreach (var id in Library.Tracks.Keys.Where(id => !used.Contains(id)).ToList())
            Library.Tracks.Remove(id);
        foreach (var mix in Library.Mixes)
            mix.Sources.Remove(tile.Source.Id);
        SelectionChanged();
        RefreshPool();
    }

    public SavedMix SaveMix(string name)
    {
        var mix = new SavedMix { Name = name, Sources = Library.Selected.ToList() };
        Library.Mixes.Add(mix);
        Library.Save();
        Changed(nameof(Mixes));
        return mix;
    }

    public IReadOnlyList<SavedMix> Mixes => Library.Mixes;

    public void DeleteMix(SavedMix mix)
    {
        Library.Mixes.Remove(mix);
        Library.Save();
        Changed(nameof(Mixes));
    }

    public void ApplyMix(SavedMix mix)
    {
        Library.Selected = mix.Sources.ToList();
        foreach (var tile in Tiles)
            tile.Selected = Library.Selected.Contains(tile.Source.Id);
        SelectionChanged();
    }

    // Works out what a pasted link points at, following short share links first.
    public async Task<SoundCloudLink> UnderstandLinkAsync(string text)
    {
        var link = Links.Parse(text);
        if (link.Kind == LinkKind.Invalid || !text.Contains("on.soundcloud.com", StringComparison.OrdinalIgnoreCase))
            return link;

        try
        {
            var start = text.Trim().StartsWith("http", StringComparison.OrdinalIgnoreCase) ? text.Trim() : "https://" + text.Trim();
            using var reply = await Net.Client.GetAsync(start, HttpCompletionOption.ResponseHeadersRead);
            return Links.Parse(reply.RequestMessage?.RequestUri?.AbsoluteUri);
        }
        catch (Exception)
        {
            return default;
        }
    }

    public Task AddAsync(SoundCloudLink link, string shelf = Shelves.Playlists) => AddSourceAsync(link, shelf);

    public void MoveToShelf(SourceTile tile, string shelf)
    {
        tile.Source.Shelf = shelf;
        tile.Refresh();
        Library.Save();
        Changed(nameof(Tiles));
    }

    // Only lists what's there. Nothing gets added or loaded until it's picked.
    public async Task<List<(string Title, SoundCloudLink Link)>> FindPlaylistsAsync(SoundCloudLink profile, string? page, Action<int>? status, bool albums = false)
    {
        List<(string Url, string Title)> found;
        try
        {
            found = await Host.ScanLinksAsync(page ?? profile.Url + (albums ? "/albums" : "/sets"), status, CancellationToken.None);
        }
        catch (Exception)
        {
            found = [];
        }

        var user = profile.User ?? Host.LastUser;
        var list = new List<(string Title, SoundCloudLink Link)>();
        if (!string.IsNullOrEmpty(user) && !albums)
            list.Add(("Likes", new SoundCloudLink(LinkKind.Likes, $"https://soundcloud.com/{user}/likes", user)));

        foreach (var (url, title) in found)
        {
            var link = Links.Parse(url);
            if (link.Kind != LinkKind.Playlist || list.Any(e => e.Link.Url == link.Url))
                continue;
            if (page is null && !string.Equals(link.User, profile.User, StringComparison.OrdinalIgnoreCase))
                continue;
            list.Add((string.IsNullOrWhiteSpace(title) ? link.Url.Split('/').Last().Replace('-', ' ') : title, link));
        }
        return list;
    }

    public void MoveTile(SourceTile tile, int target)
    {
        int from = Tiles.IndexOf(tile);
        if (from < 0 || from == target || target < 0 || target >= Tiles.Count)
            return;
        Tiles.Move(from, target);
        Library.Sources.Remove(tile.Source);
        Library.Sources.Insert(target, tile.Source);
    }

    async Task AddSourceAsync(SoundCloudLink link, string shelf)
    {
        var existing = Library.Sources.FirstOrDefault(s => s.Url == link.Url);
        var source = existing ?? new Source { Url = link.Url, Title = Fallback(link), Owner = link.User ?? "", Shelf = shelf == Shelves.Albums ? shelf : null };
        SourceTile tile;
        if (existing is null)
        {
            Library.Sources.Add(source);
            tile = new SourceTile(source);
            Tiles.Add(tile);
        }
        else
        {
            tile = Tiles.First(t => t.Source == existing);
        }
        await SyncAsync(tile);
    }

    static string Fallback(SoundCloudLink link) => link.Kind switch
    {
        LinkKind.Likes => "Likes",
        LinkKind.Tracks => link.User ?? "Uploads",
        _ => link.Url.Split('/').Last().Replace('-', ' '),
    };

    // Only a few at once, the embed takes a moment per list and there's no rush.
    readonly SemaphoreSlim syncSlots = new(3);

    public async Task SyncAsync(SourceTile tile, bool manual = false)
    {
        var source = tile.Source;
        if (collecting.ContainsKey(source.Id) || source.Url.StartsWith("riffle:", StringComparison.Ordinal))
            return;

        tile.Status = "Waiting";
        var done = new TaskCompletionSource<bool>();
        collecting[source.Id] = (tile, [], done, manual);

        await syncSlots.WaitAsync();
        try
        {
            tile.Status = "Loading";
            var (title, owner, picture) = await ArtworkService.DescribeAsync(source.Url, CancellationToken.None);
            if (title is not null && !source.Url.EndsWith("/likes", StringComparison.Ordinal) && !source.Url.EndsWith("/tracks", StringComparison.Ordinal))
                source.Title = title;
            if (owner is not null)
                source.Owner = owner;
            if (owner is not null && source.Tab == Shelves.Artists)
                source.Title = owner;
            source.Art = picture ?? source.Art;
            tile.Refresh();

            Host.Send(new { cmd = "collect", id = source.Id, url = source.Url });
            await done.Task;
        }
        finally
        {
            syncSlots.Release();
        }
    }

    static async Task ClearStatusLaterAsync(SourceTile tile)
    {
        await Task.Delay(4000);
        if (tile.Status is "Up to date" || tile.Status.EndsWith("new songs", StringComparison.Ordinal) || tile.Status == "1 new song")
            tile.Status = "";
    }

    public void SyncAll()
    {
        foreach (var tile in Tiles.ToList())
            _ = SyncAsync(tile);
    }

    void FinishCollect(string id, bool ok)
    {
        if (!collecting.Remove(id, out var job))
            return;

        var source = job.Tile.Source;
        if (ok && job.Parts.Count > 0)
        {
            var before = source.Tracks.ToHashSet();
            source.Tracks = job.Parts.Select(t => t.Id).Distinct().ToList();
            int added = before.Count == 0 ? 0 : source.Tracks.Count(t => !before.Contains(t));
            foreach (var track in job.Parts)
                Library.Tracks[track.Id] = track;
            source.Synced = DateTime.UtcNow;
            ChooseCover(source, source.Art);
            job.Tile.Status = job.Manual ? added switch { 0 => "Up to date", 1 => "1 new song", _ => $"{added} new songs" } : "";
            job.Tile.Refresh();
            if (job.Manual)
                _ = ClearStatusLaterAsync(job.Tile);

            // something new in a playlist that's playing joins the current round
            if (Library.Selected.Contains(id))
                RefreshPool();
            Library.Save();
        }
        else
        {
            job.Tile.Status = source.Tracks.Count > 0 ? "" : source.Url.Contains("/s-", StringComparison.Ordinal) || !SignedIn
                ? "Couldn't load this one"
                : "Private? Paste its private link";
        }
        SelectionChanged();
        job.Done.TrySetResult(ok);
    }

    static Track ReadTrack(JsonElement t)
    {
        static string? Text(JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        return new Track
        {
            Id = t.GetProperty("id").GetInt64(),
            Title = Text(t, "title") ?? "",
            Artist = Text(t, "artist") ?? "",
            Art = Text(t, "art"),
            Link = Text(t, "link"),
            Wave = Text(t, "wave"),
            Seconds = t.TryGetProperty("seconds", out var s) && s.ValueKind == JsonValueKind.Number ? s.GetInt32() : 0,
            Policy = Text(t, "policy"),
            Secret = Text(t, "secret"),
        };
    }

    // ---- sleep timer ----

    public void SleepIn(TimeSpan? span)
    {
        sleepAt = span is { } d ? DateTime.Now + d : null;
        if (sleepAt is null)
            sleepTimer.Stop();
        else
            sleepTimer.Start();
        Changed(nameof(IsSleeping));
        Changed(nameof(SleepLabel));
    }

    void CheckSleep()
    {
        Changed(nameof(SleepLabel));
        if (sleepAt is not { } at || DateTime.Now < at)
            return;
        SleepIn(null);
        SetPlaying(false);
        watchdog.Stop();
        Host.Send(new { cmd = "pause", fade = 20.0 });
    }

    void ShowNotice(string text)
    {
        noticeTimer?.Cancel();
        notice = text;
        Changed(nameof(Notice));
        var cts = noticeTimer = new CancellationTokenSource();
        Task.Delay(3000, cts.Token).ContinueWith(_ =>
        {
            notice = null;
            Changed(nameof(Notice));
        }, cts.Token, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.FromCurrentSynchronizationContext());
    }

    void SaveProgress()
    {
        Library.ResumeMs = (int)position;
        Library.Queue = queue.Count > 0 ? queue.Save() : null;
        if (playing || loading)
            Library.Save();
    }

    void Changed([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    public void Dispose()
    {
        FinishListen();
        settings.WasPlaying = playing;
        artRequest?.Cancel();
        noticeTimer?.Cancel();
        watchdog.Stop();
        saver.Stop();
        coverTimer.Stop();
        sleepTimer.Stop();
        Library.ResumeMs = (int)position;
        Library.Queue = queue.Count > 0 ? queue.Save() : null;
        Library.Save();
        settings.Save();
        media?.Dispose();
    }
}

public sealed record BlockedSong(long Id, string Title, string Artist);
