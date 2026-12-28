using System.ComponentModel;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using Riffle.Controls;
using Riffle.Core;
using Riffle.Playback;
using Riffle.Services;

namespace Riffle.Views;

public partial class SettingsPage : UserControl
{
    Player player = null!;
    MainWindow window = null!;
    UpdateService? updates;
    Shortcuts? shortcuts;
    readonly List<HotkeyBox> boxes = [];
    bool filling;

    public SettingsPage()
    {
        InitializeComponent();
        IsVisibleChanged += (_, _) => { if (!IsVisible) BlockedPage.Visibility = Visibility.Collapsed; };
    }

    public void Attach(Player target, MainWindow owner)
    {
        player = target;
        window = owner;
        DataContext = target;
        VersionText.Text = $"Riffle {Assembly.GetExecutingAssembly().GetName().Version?.ToString(3)} beta";

        player.PropertyChanged += OnChanged;
        IsVisibleChanged += (_, _) => { if (IsVisible) Fill(); };
        Fill();
    }

    public void AttachShortcuts(Shortcuts service)
    {
        shortcuts = service;
        HotkeyBox.RecordingChanged += recording => { if (recording) shortcuts.Pause(); else shortcuts.Apply(); };
        foreach (var (id, label) in Shortcuts.Actions)
        {
            var box = new HotkeyBox { Tag = id, Style = (Style)FindResource("TextButton"), HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 0, -8, 0) };
            box.Picked += (picked, key) =>
            {
                shortcuts.Set((string)picked.Tag, key);
                ShowHotkeys();
            };
            boxes.Add(box);
            var row = new Grid { Margin = new Thickness(0, 2, 0, 2) };
            row.Children.Add(new TextBlock { Text = label, FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center });
            row.Children.Add(box);
            HotkeyRows.Items.Add(row);
        }
        ShowHotkeys();
    }

    void ShowHotkeys()
    {
        if (shortcuts is null)
            return;
        foreach (var box in boxes)
        {
            var id = (string)box.Tag;
            box.SetValue(shortcuts.Get(id), shortcuts.Taken.Contains(id));
        }
    }

    void OnCorner(object sender, RoutedEventArgs e)
    {
        if (!filling && sender is RadioButton { Tag: string corner })
            player.OverlayCorner = corner;
    }

    public void AttachUpdates(UpdateService service)
    {
        updates = service;
        updates.Changed += ShowUpdates;
        ShowUpdates();
    }

    void ShowUpdates()
    {
        if (updates is null)
            return;
        UpdateText.Text = updates.State switch
        {
            UpdateState.Checking => "Checking",
            UpdateState.Latest => "Riffle is up to date",
            UpdateState.Available => $"Riffle {updates.Version} is out",
            UpdateState.Downloading => $"Downloading {updates.Version}  ·  {updates.Progress * 100:0}%",
            UpdateState.Ready => $"Riffle {updates.Version} is ready",
            UpdateState.Failed => updates.Error,
            _ => "Not checked yet",
        };
        UpdateButton.Content = updates.State switch
        {
            UpdateState.Ready => "Restart to update",
            UpdateState.Available => "Get it",
            _ => "Check now",
        };
        UpdateButton.IsEnabled = updates.State is not (UpdateState.Checking or UpdateState.Downloading);
    }

    async void OnUpdateButton(object sender, RoutedEventArgs e)
    {
        if (updates is null)
            return;
        switch (updates.State)
        {
            case UpdateState.Ready:
                updates.Install();
                break;
            case UpdateState.Available:
                try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(updates.PageUrl) { UseShellExecute = true }); }
                catch (Exception) { }
                break;
            default:
                await updates.CheckAsync();
                break;
        }
    }

    void OnChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(Player.NeverCount) or nameof(Player.SignedIn) or nameof(Player.AccountName) or nameof(Player.AdsBlocked)
            or nameof(Player.SavingFinds) or nameof(Player.SaveStatus) or nameof(Player.DjPlaylistLabel) or nameof(Player.MonthlyRecap))
            Fill();
    }

    void Fill()
    {
        filling = true;

        (player.Mode switch { "SpreadArtists" => ModeSpread, "FreshFirst" => ModeFresh, _ => ModeTrue }).IsChecked = true;
        (player.LongestMinutes switch { 15 => Long15, 30 => Long30, _ => LongOff }).IsChecked = true;
        (player.DjAmount switch { "Light" => DjLight, "Heavy" => DjHeavy, "Raw" => DjRaw, _ => DjMedium }).IsChecked = true;
        (player.OverlayCorner switch { "TopLeft" => CornerTopLeft, "BottomLeft" => CornerBottomLeft, "BottomRight" => CornerBottomRight, _ => CornerTopRight }).IsChecked = true;

        int never = player.NeverCount;
        NeverText.Text = never == 0 ? "No songs blocked" : never == 1 ? "1 song blocked" : $"{never:N0} songs blocked";
        NeverButton.Visibility = never > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (BlockedPage.Visibility == Visibility.Visible)
            FillBlocked();

        AccountText.Text = !player.SignedIn ? "Not signed in" : player.AccountName is { } name ? $"Signed in as {name}" : "Signed in to SoundCloud";
        SignOutButton.Visibility = player.SignedIn ? Visibility.Visible : Visibility.Collapsed;
        CloudTarget.Text = player.DjPlaylistLabel;
        CloudSave.Content = player.SavingFinds ? "Saving" : "Save now";
        CloudSave.IsEnabled = CloudChoose.IsEnabled = player.SignedIn && !player.SavingFinds;
        CloudStatus.Text = player.SaveStatus;
        CloudStatus.Visibility = player.SaveStatus.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        AdsToggle.Content = player.AdsBlocked > 0 ? $"Block ads  ·  {player.AdsBlocked:N0} blocked" : "Block ads";

        var library = player.Library;
        Stats.Text = library.TotalPlays == 0
            ? "Nothing counted yet."
            : $"{library.TotalPlays:N0} plays  ·  {library.TotalMinutes / 60:0.#} hours  ·  {library.Plays.Count:N0} different songs";

        RecapHistory.Visibility = ListeningLog.Exists ? Visibility.Visible : Visibility.Collapsed;

        filling = false;
    }

    void OnCard(object sender, RoutedEventArgs e) => CardWindow.Open(player);

    void OnDeleteRecap(object sender, RoutedEventArgs e)
    {
        window.HoldOpen(true);
        if (DarkDialog.Show("Delete recap history?", "The list of what you played and when is deleted, and with it the cards of past months. This can't be undone. Your play counts stay.", "Delete", "Cancel"))
            player.DeleteRecapHistory();
        window.HoldOpen(false);
    }

    void OnMode(object sender, RoutedEventArgs e)
    {
        if (!filling && sender is RadioButton { Tag: string mode })
            player.Mode = mode;
    }

    void OnLong(object sender, RoutedEventArgs e)
    {
        if (!filling && sender is RadioButton { Tag: string minutes })
            player.LongestMinutes = int.Parse(minutes);
    }

    void OnClearNever(object sender, RoutedEventArgs e)
    {
        FillBlocked();
        BlockedPage.Visibility = Visibility.Visible;
    }

    void FillBlocked()
    {
        var songs = player.BlockedSongs;
        BlockedList.ItemsSource = songs;
        BlockedEmpty.Visibility = songs.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    void OnAllow(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: BlockedSong song })
            player.Allow(song.Id);
        FillBlocked();
    }

    void OnAllowAll(object sender, RoutedEventArgs e)
    {
        player.ClearNever();
        FillBlocked();
    }

    void OnCloseBlocked(object sender, RoutedEventArgs e) => BlockedPage.Visibility = Visibility.Collapsed;

    void OnDjAmount(object sender, RoutedEventArgs e)
    {
        if (!filling && sender is RadioButton { Tag: string amount })
            player.DjAmount = amount;
    }

    void OnChooseCloud(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = CloudChoose };
        var fresh = new MenuItem { Header = "A new private playlist", IsCheckable = true, IsChecked = player.DjPlaylistLabel == "Saves to a new private playlist" };
        fresh.Click += (_, _) => player.ChooseSaveTarget(null);
        menu.Items.Add(fresh);
        foreach (var source in player.SaveTargets)
        {
            var item = new MenuItem { Header = $"{source.Title}  ·  {source.Owner}", IsCheckable = true, IsChecked = player.DjPlaylistLabel == "Saves to " + source.Title };
            item.Click += (_, _) => player.ChooseSaveTarget(source);
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
    }

    void OnSaveCloud(object sender, RoutedEventArgs e) => player.SaveFindsToSoundCloud();

    void OnPage(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton { Tag: string name } || PagePlayback is null)
            return;
        foreach (var page in new FrameworkElement[] { PagePlayback, PageDj, PageKeys, PageApp })
            page.Visibility = page.Name == name ? Visibility.Visible : Visibility.Collapsed;
        BlockedPage.Visibility = Visibility.Collapsed;
        PageScroller.ScrollToTop();
    }

    void OnSignOut(object sender, RoutedEventArgs e) => player.SignOut();

    void OnQuit(object sender, RoutedEventArgs e) => window.RequestQuit();
}
