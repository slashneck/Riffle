using System.Text.Json;
using Riffle.Services;

namespace Riffle.Core;

public sealed record Listen(DateTime At, long Id, int Seconds, bool Dj, bool New);

// One line per song heard, for the monthly recap. Only written while the recap is on,
// and it never leaves the PC.
public static class ListeningLog
{
    static string FilePath => Path.Combine(Settings.Folder, "listening.jsonl");

    public static bool Exists => File.Exists(FilePath);

    public static void Add(Listen listen)
    {
        try
        {
            Directory.CreateDirectory(Settings.Folder);
            File.AppendAllText(FilePath, JsonSerializer.Serialize(listen) + "\n");
        }
        catch (Exception)
        {
        }
    }

    public static List<Listen> Read()
    {
        var all = new List<Listen>();
        try
        {
            if (!Exists)
                return all;
            foreach (var line in File.ReadLines(FilePath))
            {
                // a line cut short by a crash only costs that one song
                try
                {
                    if (JsonSerializer.Deserialize<Listen>(line) is { } listen)
                        all.Add(listen);
                }
                catch (JsonException)
                {
                }
            }
        }
        catch (Exception)
        {
        }
        return all;
    }

    public static void Delete()
    {
        try { File.Delete(FilePath); }
        catch (Exception) { }
    }
}
