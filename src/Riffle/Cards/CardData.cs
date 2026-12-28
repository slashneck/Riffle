using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Riffle.Core;

namespace Riffle.Cards;

public sealed record CardSong(Track Track, string Title, string Artist, int Plays, int ArtistPlays);

// The numbers on a card, for one month or for all time. Null when there isn't enough to show yet.
public sealed partial record CardData(string Name, bool Month, int Year, double Minutes, int Plays, List<CardSong> Songs,
    (string Name, int Plays) TopArtist, CardSong? Find, int Fresh, int Different, int Artists, int[] Bars)
{
    public const int SongsNeeded = 5;

    static readonly CultureInfo English = CultureInfo.GetCultureInfo("en-US");

    public static CardData? AllTime(Library library)
    {
        var finds = library.Sources.FirstOrDefault(s => s.Url == Library.DjFindsUrl)?.Tracks.ToHashSet() ?? [];
        return Build("All time", null, library, library.Plays, library.TotalMinutes, library.TotalPlays, finds, 0, null);
    }

    public static CardData? ForMonth(Library library, IEnumerable<Listen> listens, DateTime month)
    {
        var inside = listens.Where(l => l.At.Year == month.Year && l.At.Month == month.Month).ToList();
        var days = new int[DateTime.DaysInMonth(month.Year, month.Month)];
        foreach (var listen in inside)
            days[listen.At.Day - 1]++;
        return Build(month.ToString("MMMM", English), month, library, inside.GroupBy(l => l.Id).ToDictionary(g => g.Key, g => g.Count()),
            inside.Sum(l => l.Seconds) / 60.0, inside.Count, inside.Where(l => l.Dj).Select(l => l.Id).ToHashSet(),
            inside.Where(l => l.New).Select(l => l.Id).Distinct().Count(), days);
    }

    static CardData? Build(string name, DateTime? month, Library library, Dictionary<long, int> plays, double minutes, int total,
        HashSet<long> finds, int fresh, int[]? days)
    {
        var heard = plays.Where(p => library.Tracks.ContainsKey(p.Key)).Select(p => (Track: library.Tracks[p.Key], Plays: p.Value)).ToList();
        if (heard.Count < SongsNeeded)
            return null;

        var artists = heard.GroupBy(h => h.Track.Artist, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Sum(h => h.Plays), StringComparer.OrdinalIgnoreCase);
        // ties go to the song heard last
        var ranked = heard.OrderByDescending(h => h.Plays).ThenByDescending(h => library.LastPlayed.GetValueOrDefault(h.Track.Id)).ToList();
        CardSong Song((Track Track, int Plays) h) => new(h.Track, Clean(h.Track), h.Track.Artist, h.Plays, artists[h.Track.Artist]);

        var top = artists.MaxBy(a => a.Value);
        var find = ranked.Where(h => finds.Contains(h.Track.Id)).Take(1).Select(Song).FirstOrDefault();
        return new CardData(name, month is not null, (month ?? DateTime.Now).Year, minutes, total, ranked.Take(SongsNeeded).Select(Song).ToList(),
            (top.Key, top.Value), find, fresh, plays.Count, artists.Count, days ?? ranked.Take(31).Select(h => h.Plays).ToArray());
    }

    // Leaves out what only makes sense on SoundCloud: the artist in front of the title, download tags.
    static string Clean(Track track)
    {
        var title = track.Title.StartsWith(track.Artist + " - ", StringComparison.OrdinalIgnoreCase) ? track.Title[(track.Artist.Length + 3)..] : track.Title;
        var tidy = Spaces().Replace(Tags().Replace(title, " "), " ").Trim();
        return tidy.Length > 0 ? tidy : track.Title;
    }

    [GeneratedRegex(@"[\(\[\{][^\)\]\}]*(free\s*(dl|d/l|download)|out\s+now|premiere)[^\)\]\}]*[\)\]\}]", RegexOptions.IgnoreCase)]
    private static partial Regex Tags();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    string HoursOnly => Minutes < 600 ? (Minutes / 60).ToString("0.#", English) : (Minutes / 60).ToString("N0", English);
    string Hours => Minutes < 60 ? $"{Math.Max(1, (int)Minutes)} {((int)Minutes <= 1 ? "minute" : "minutes")}" : $"{HoursOnly} {(HoursOnly == "1" ? "hour" : "hours")}";

    // What the card page reads. Covers and waveforms are passed in, in the order of Songs.
    public string ToJson(IReadOnlyList<(string Cover, double Hue, double Saturation, float[]? Wave)> pictures) => JsonSerializer.Serialize(new
    {
        month = Month,
        name = Name,
        year = Year,
        hours = Hours,
        hoursOnly = HoursOnly,
        plays = Plays,
        songs = Songs.Select((s, i) => new
        {
            title = s.Title, artist = s.Artist, plays = s.Plays, artistPlays = s.ArtistPlays, length = s.Track.Length,
            cover = pictures[i].Cover, hue = Math.Round(pictures[i].Hue), sat = Math.Round(pictures[i].Saturation, 2), wave = pictures[i].Wave,
        }),
        topArtist = new { name = TopArtist.Name, plays = TopArtist.Plays },
        find = Find is null ? null : new { title = Find.Title, artist = Find.Artist, plays = Find.Plays },
        fresh = Fresh,
        different = Different,
        artists = Artists,
        bars = Bars,
        busiest = Array.IndexOf(Bars, Bars.Max()) + 1,
    });
}
