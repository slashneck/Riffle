using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using Riffle.Cards;
using Riffle.Core;
using Riffle.Playback;
using Riffle.Services;
using Riffle.Shell;
using Riffle.Themes;

namespace Riffle.Views;

// Your listening as a picture to share: pick a period and a skin, then copy or save it.
public partial class CardWindow : Window
{
    const string Link = "https://github.com/slashneck/Riffle";
    static readonly CultureInfo English = CultureInfo.GetCultureInfo("en-US");
    static CardWindow? open;

    readonly Player player;
    readonly List<Listen> listens = ListeningLog.Read();
    readonly List<DateTime> months;
    readonly List<SkinTile> tiles;
    CancellationTokenSource work = new();
    CardPage? page;
    CardRenderer? renderer;
    int month;
    string? data;
    bool busy, closed;

    sealed class SkinTile(CardSkin skin) : INotifyPropertyChanged
    {
        ImageSource? picture;

        public CardSkin Skin => skin;
        public string Name => skin.Name;
        public string? Goal => Locked ? skin.Goal : null;
        public string Note => skin.Rare ? "Rare" : " ";
        public bool Locked { get; init; }
        public bool Chosen { get; set; }
        public ImageSource? Picture
        {
            get => picture;
            set { picture = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Picture))); }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
    }

    public static void Open(Player player)
    {
        if (open is null)
        {
            open = new CardWindow(player);
            open.Show();
        }
        if (open.WindowState == WindowState.Minimized)
            open.WindowState = WindowState.Normal;
        open.Activate();
    }

    CardWindow(Player player)
    {
        this.player = player;
        player.UnlockSkins(announce: false);
        months = listens.GroupBy(l => new DateTime(l.At.Year, l.At.Month, 1))
            .Where(g => CardData.ForMonth(player.Library, g, g.Key) is not null).Select(g => g.Key).Order().ToList();
        month = months.Count - 1;
        tiles = CardSkin.All.Select(s => new SkinTile(s) { Locked = !player.IsUnlocked(s), Chosen = s.Id == player.CardSkin }).ToList();
        if (!tiles.Any(t => t.Chosen))
            tiles[0].Chosen = true;

        InitializeComponent();
        Skins.ItemsSource = tiles;
        Monthly.IsEnabled = months.Count > 0;
        Hint.Text = months.Count > 0 ? "" : player.MonthlyRecap ? "Your first monthly card is on its way" : "For monthly cards, switch on the monthly recap in Settings";
        SourceInitialized += (_, _) => Native.SetDwm(new WindowInteropHelper(this).Handle, Native.DWMWA_USE_IMMERSIVE_DARK_MODE, 1);
        Loaded += async (_, _) => await StartAsync();
        ShowButtons();
    }

    SkinTile Chosen => tiles.First(t => t.Chosen);
    bool IsMonth => Monthly.IsChecked == true && months.Count > 0;
    string FileName => $"Riffle {(IsMonth ? months[month].ToString("MMMM yyyy", English) : "all time")}";

    async Task StartAsync()
    {
        try
        {
            if (player.Host.Environment is not { } environment)
            {
                Empty.Text = "Riffle is still starting, open this again in a moment";
                return;
            }
            await Preview.EnsureCoreWebView2Async(environment);
            var ready = new CardPage(Preview.CoreWebView2);
            await ready.LoadAsync();
            var drawing = await CardRenderer.StartAsync(environment);
            if (closed)
            {
                drawing.Dispose();
                return;
            }
            renderer = drawing;
            page = ready;
            (months.Count > 0 && player.MonthlyRecap ? Monthly : AllTime).IsChecked = true;
        }
        catch (Exception)
        {
            Fail();
        }
    }

    void Fail()
    {
        if (closed)
            return;
        Preview.Visibility = Visibility.Hidden;
        Empty.Text = "Couldn't draw the card";
        data = null;
        ShowButtons();
    }

    async void OnPeriod(object sender, RoutedEventArgs e)
    {
        if (page is not null)
            await LoadAsync();
    }

    async void OnEarlier(object sender, RoutedEventArgs e) => await StepAsync(-1);

    async void OnLater(object sender, RoutedEventArgs e) => await StepAsync(1);

    async Task StepAsync(int by)
    {
        month = Math.Clamp(month + by, 0, months.Count - 1);
        await LoadAsync();
    }

    // Collects numbers, covers and waveforms for the chosen period, then draws the card and the small ones.
    async Task LoadAsync()
    {
        work.Cancel();
        var token = (work = new CancellationTokenSource()).Token;
        data = null;
        Months.Visibility = IsMonth ? Visibility.Visible : Visibility.Collapsed;
        if (IsMonth)
        {
            MonthText.Text = months[month].ToString("MMMM yyyy", English);
            Earlier.IsEnabled = month > 0;
            Later.IsEnabled = month < months.Count - 1;
        }
        ShowButtons();

        try
        {
            var card = IsMonth ? CardData.ForMonth(player.Library, listens, months[month]) : CardData.AllTime(player.Library);
            if (card is null)
            {
                Preview.Visibility = Visibility.Hidden;
                Empty.Text = $"Listen to at least {CardData.SongsNeeded} different songs first";
                return;
            }
            var pictures = await Task.WhenAll(card.Songs.Select(s => PictureAsync(s.Track, token)));
            token.ThrowIfCancellationRequested();
            data = card.ToJson(pictures);
            await DrawAsync();
            foreach (var tile in tiles)
            {
                var small = await renderer!.PictureAsync(tile.Skin.Id, data, 0.125);
                token.ThrowIfCancellationRequested();
                tile.Picture = ArtworkService.Bitmap(small, 200);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
            if (!token.IsCancellationRequested)
                Fail();
        }
    }

    static async Task<(string, double, double, float[]?)> PictureAsync(Track track, CancellationToken token)
    {
        var art = ArtworkService.LoadAsync(track.Art, token);
        var wave = ArtworkService.WaveformAsync(track.Wave, token);
        var cover = await art ?? ArtworkService.Placeholder(track.Artist);
        var (hue, saturation, _) = Palette.ToHsl(cover.Palette.Accent);
        var kind = cover.Bytes is [0x89, ..] ? "png" : "jpeg";
        return ($"data:image/{kind};base64,{Convert.ToBase64String(cover.Bytes)}", hue, saturation, await wave);
    }

    async Task DrawAsync()
    {
        if (page is null || data is not { } json)
            return;
        var tile = Chosen;
        if (tile.Locked)
        {
            await page.DrawAsync(tile.Skin.Id, json, tile.Skin.Goal, Progress(tile.Skin));
        }
        else
        {
            var motion = await page.DrawAsync(tile.Skin.Id, json);
            if (motion.Frames > 0 && !Theme.Still)
                await page.PlayAsync();
        }
        Preview.Visibility = Visibility.Visible;
        ShowButtons();
    }

    string Progress(CardSkin skin)
    {
        double have = Math.Min(player.SkinProgress(skin), skin.Need);
        if (skin.Id == CardSkin.Skyline && !player.MonthlyRecap)
            return $"{have:0} of {skin.Need:0} months. Switch on the monthly recap in Settings to start";
        // rounded down, so it never says done before it is
        return $"{Math.Floor(have).ToString("N0", English)} of {skin.Need.ToString("N0", English)} {skin.Unit}";
    }

    void ShowButtons()
    {
        var tile = Chosen;
        bool ready = data is not null && !tile.Locked && !busy;
        Copy.IsEnabled = Save.IsEnabled = CopyGif.IsEnabled = SaveGif.IsEnabled = ready;
        CopyGif.Visibility = SaveGif.Visibility = tile.Skin.Rare ? Visibility.Visible : Visibility.Collapsed;
        if (!busy)
            Status.Text = tile.Locked ? $"{tile.Skin.Goal}  ·  {Progress(tile.Skin)}" : "";
    }

    async void OnSkin(object sender, RoutedEventArgs e)
    {
        if (!Chosen.Locked)
            player.CardSkin = Chosen.Skin.Id;
        ShowButtons();
        try { await DrawAsync(); }
        catch (Exception) { Fail(); }
    }

    async void OnCopy(object sender, RoutedEventArgs e) => await MakeAsync(async (skin, json) =>
    {
        var png = await renderer!.PictureAsync(skin, json, 2);
        var content = new DataObject();
        content.SetData("PNG", new MemoryStream(png));
        content.SetImage(ArtworkService.Bitmap(png, 3200));
        return await CopyAsync(content) ? "Copied, paste it anywhere" : "Another program is using the clipboard, try again";
    });

    async void OnSave(object sender, RoutedEventArgs e)
    {
        if (AskWhere("Picture|*.png", ".png") is { } path)
            await MakeAsync(async (skin, json) =>
            {
                await File.WriteAllBytesAsync(path, await renderer!.PictureAsync(skin, json, 2));
                return "Saved";
            });
    }

    // Programs only take a moving picture as a file, so the copied one sits in Riffle's own folder.
    async void OnCopyGif(object sender, RoutedEventArgs e) => await MakeAsync(async (skin, json) =>
    {
        var gif = await renderer!.AnimationAsync(skin, json, ShowProgress);
        var folder = Path.Combine(Settings.LocalFolder, "Cards");
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, FileName + ".gif");
        await File.WriteAllBytesAsync(path, gif);
        var content = new DataObject();
        content.SetFileDropList(new StringCollection { path });
        return await CopyAsync(content) ? "GIF copied, paste it anywhere" : "Another program is using the clipboard, try again";
    });

    async void OnSaveGif(object sender, RoutedEventArgs e)
    {
        if (AskWhere("Animation|*.gif", ".gif") is { } path)
            await MakeAsync(async (skin, json) =>
            {
                await File.WriteAllBytesAsync(path, await renderer!.AnimationAsync(skin, json, ShowProgress));
                return "Saved";
            });
    }

    async void OnCopyLink(object sender, RoutedEventArgs e)
    {
        var content = new DataObject();
        content.SetText(Link);
        Status.Text = await CopyAsync(content) ? "Link copied" : "Another program is using the clipboard, try again";
    }

    void ShowProgress(double done) => Status.Text = $"Making the GIF  ·  {done * 100:0}%";

    async Task MakeAsync(Func<string, string, Task<string>> make)
    {
        if (busy || data is not { } json || renderer is null || Chosen.Locked)
            return;
        busy = true;
        ShowButtons();
        Status.Text = "Making your card";
        string result;
        try { result = await make(Chosen.Skin.Id, json); }
        catch (Exception) { result = "That didn't work, try again"; }
        busy = false;
        if (closed)
            return;
        ShowButtons();
        if (!Chosen.Locked)
            Status.Text = result;
    }

    string? AskWhere(string filter, string extension)
    {
        var dialog = new SaveFileDialog
        {
            FileName = FileName, Filter = filter, DefaultExt = extension,
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
        };
        return dialog.ShowDialog(this) == true ? dialog.FileName : null;
    }

    static async Task<bool> CopyAsync(DataObject content)
    {
        for (int attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                Clipboard.SetDataObject(content, copy: true);
                return true;
            }
            catch (ExternalException)
            {
                await Task.Delay(100);
            }
        }
        return false;
    }

    protected override void OnClosed(EventArgs e)
    {
        closed = true;
        open = null;
        work.Cancel();
        renderer?.Dispose();
        Preview.Dispose();
        base.OnClosed(e);
    }
}
