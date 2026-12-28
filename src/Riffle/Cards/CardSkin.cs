using Riffle.Core;

namespace Riffle.Cards;

// A look for the share card. The ones with a goal unlock by listening and stay unlocked.
public sealed record CardSkin(string Id, string Name, bool Rare, string Goal, double Need, string Unit, Func<Library, double>? Have)
{
    public const string Skyline = "skyline";

    public static readonly CardSkin[] All =
    [
        new("strips", "Strips", false, "", 0, "", null),
        new("hand", "The hand", false, "Reach 250 plays", 250, "plays", l => l.TotalPlays),
        new("departures", "Departures", false, "Play 250 different songs", 250, "songs", l => l.Plays.Count),
        new("loud", "Loud", false, "Play one song 50 times", 50, "plays", l => l.Plays.Values.DefaultIfEmpty().Max()),
        new("metro", "Metro", false, "Listen to 150 different artists", 150, "artists", Artists),
        new("foil", "Foil", false, "Keep 25 DJ finds", 25, "finds", l => l.Sources.FirstOrDefault(s => s.Url == Library.DjFindsUrl)?.Tracks.Count ?? 0),
        new("ticket", "Ticket", true, "Listen for 500 hours", 500, "hours", l => l.TotalMinutes / 60),
        new("highscore", "High score", true, "Reach 10,000 plays", 10000, "plays", l => l.TotalPlays),
        new("decks", "Decks", true, "Let the DJ pick 500 songs", 500, "picks", l => l.DjPicks.Count),
        new(Skyline, "Skyline", true, "Finish 3 full monthly recaps", 3, "months", null),
    ];

    static double Artists(Library library) =>
        library.Plays.Keys.Where(library.Tracks.ContainsKey).Select(id => library.Tracks[id].Artist.ToLowerInvariant()).Distinct().Count();

    // Months that are over, that the recap was on for from their first day, and that have music in them.
    public static int FullMonths(DateTime? since, IEnumerable<Listen> listens, DateTime now)
    {
        if (since is not { } start)
            return 0;
        var first = new DateTime(start.Year, start.Month, 1);
        if (start.Date > first)
            first = first.AddMonths(1);
        var current = new DateTime(now.Year, now.Month, 1);
        return listens.Where(l => l.At >= first && l.At < current).Select(l => (l.At.Year, l.At.Month)).Distinct().Count();
    }
}
