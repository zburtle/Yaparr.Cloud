using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Yaparr.Cloud;

/// <summary>A log report as the Yaparr app sends it (the app's <c>docs/log-reports.md</c>). Every field is whatever the sender put there: show it only encoded.</summary>
public sealed record LogReport(int Format, string? Id, DateTimeOffset? Created, string? App, string? Version, string? System, string? Name,
    string[]? Triggers, string? Comment, string[]? Summary, string? Log);

/// <summary>What the list of reports shows of one, without opening it.</summary>
public sealed record LogReportEntry(string Id, DateTimeOffset Received, string Name, string App, string Version, string System, string[] Triggers, string Comment, long Bytes);

/// <summary>
/// The log reports people have sent, as files in the data folder (also with a database and a bucket: they are for finding problems, and go after
/// <see cref="ServiceOptions.LogReportKeepDays"/> days). Each is two files: the report as it came, compressed, and a few facts about it for the list.
/// Since anyone can send one, there is a limit to how many are held; the oldest go first.
/// </summary>
public sealed partial class LogReportStore
{
    private const string Body = ".json.gz";
    private const string Facts = ".meta.json";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly ServiceOptions _options;
    private readonly Func<DateTimeOffset> _now;
    private readonly string _folder;
    private readonly object _gate = new();

    public LogReportStore(ServiceOptions options) : this(options, () => DateTimeOffset.UtcNow) { }

    internal LogReportStore(ServiceOptions options, Func<DateTimeOffset> now)
    {
        _options = options;
        _now = now;
        _folder = Path.Combine(Path.GetFullPath(options.DataDirectory), "log-reports");
    }

    [GeneratedRegex(@"\A[0-9a-f]{32}\z")]
    private static partial Regex IdShape();

    /// <summary>An id is used in a file name, so nothing but the 32 hex digits the app makes is taken.</summary>
    public static bool IsId(string? id) => id != null && IdShape().IsMatch(id);

    /// <summary>Keeps a report. One with an id already held is the same report sent again, and is not kept twice.</summary>
    public void Save(LogReport report, byte[] compressed)
    {
        if (!IsId(report.Id)) throw new ArgumentException("Not an id.", nameof(report));
        var entry = new LogReportEntry(report.Id!, _now(), Short(report.Name, 60), Short(report.App, 20), Short(report.Version, 40), Short(report.System, 200),
            (report.Triggers ?? []).Take(20).Select(t => Short(t, 40)).ToArray(), Short(report.Comment, 500), compressed.Length);
        lock (_gate)
        {
            Directory.CreateDirectory(_folder);
            if (File.Exists(PathOf(entry.Id, Facts))) return;
            File.WriteAllBytes(PathOf(entry.Id, Body), compressed);
            // The facts are written last: a report is there when they are.
            File.WriteAllText(PathOf(entry.Id, Facts), JsonSerializer.Serialize(entry, Json));
            Tidy();
        }
    }

    /// <summary>The reports held, newest first.</summary>
    public IReadOnlyList<LogReportEntry> List()
    {
        lock (_gate) return Tidy();
    }

    /// <summary>One report, or null if there is none by that id (or it cannot be read).</summary>
    public (LogReportEntry Entry, LogReport Report)? Open(string? id)
    {
        if (!IsId(id)) return null;
        lock (_gate)
        {
            if (Tidy().FirstOrDefault(e => e.Id == id) is not { } entry) return null;
            try
            {
                using var zip = new GZipStream(File.OpenRead(PathOf(entry.Id, Body)), CompressionMode.Decompress);
                return JsonSerializer.Deserialize<LogReport>(zip, Json) is { } report ? (entry, report) : null;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException) { return null; }
        }
    }

    public bool Delete(string? id)
    {
        if (!IsId(id)) return false;
        lock (_gate)
        {
            if (!File.Exists(PathOf(id!, Facts))) return false;
            Remove(id!);
            return true;
        }
    }

    /// <summary>Removes the reports that are too old, and the oldest of those that do not fit; returns the rest, newest first. Called with the lock held.</summary>
    private List<LogReportEntry> Tidy()
    {
        var kept = new List<LogReportEntry>();
        if (!Directory.Exists(_folder)) return kept;
        var all = new List<LogReportEntry>();
        foreach (var file in Directory.GetFiles(_folder, "*" + Facts))
        {
            try
            {
                if (JsonSerializer.Deserialize<LogReportEntry>(File.ReadAllText(file), Json) is { } entry && IsId(entry.Id)) all.Add(entry);
            }
            catch (Exception ex) when (ex is IOException or JsonException) { }
        }

        var oldest = _now() - TimeSpan.FromDays(Math.Max(1, _options.LogReportKeepDays));
        long bytes = 0;
        foreach (var entry in all.OrderByDescending(e => e.Received))
        {
            bytes += entry.Bytes;
            if (entry.Received < oldest || kept.Count >= Math.Max(1, _options.LogReportMaxCount) || bytes > _options.LogReportMaxTotalBytes) Remove(entry.Id);
            else kept.Add(entry);
        }
        return kept;
    }

    private void Remove(string id)
    {
        File.Delete(PathOf(id, Facts));
        File.Delete(PathOf(id, Body));
    }

    private string PathOf(string id, string kind) => Path.Combine(_folder, id + kind);

    // One line, not too long: what goes in the list.
    private static string Short(string? text, int max)
    {
        var line = new string((text ?? "").Select(c => char.IsControl(c) ? ' ' : c).ToArray()).Trim();
        return line.Length <= max ? line : line[..max] + "…";
    }
}
