using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace KoVideo;

internal sealed class KoreanCaptionSrt(string filename, string mediaStamp, string mediaName, int stream,
    CaptionProvider? provider)
{
    public const int WindowSeconds = 8;
    private const int MaxFileBytes = 16 * 1024 * 1024;
    private static readonly Regex SrtTiming = new(
        @"^(\d{2,}:\d{2}:\d{2},\d{3})\s+-->\s+(\d{2,}:\d{2}:\d{2},\d{3})(?:\s.*)?$");
    private static readonly Regex LegacySync = new(
        @"<SYNC\s+Start\s*=\s*(\d+)\s*>\s*<P\s+Class\s*=\s*KOCC\s*>([^<]*)", RegexOptions.IgnoreCase);
    private readonly SortedDictionary<int, KoreanCaption[]> windows = new();
    private Dictionary<int, string> originals = new();
    private DateTime? lastWrite;
    private DateTime? lastMetadataWrite;
    private bool readOnly;
    private bool migrate;
    private string MetadataFile => filename + ".koview.json";
    public CaptionProvider? Provider { get; } = provider;
    public bool HasCaptions => windows.Count > 0;
    public bool CanSave => !readOnly;
    public bool IsManaged { get; private set; }

    private sealed record Metadata(string MediaStamp, CaptionProvider Provider, Dictionary<int, string> Originals,
        string? MediaName, int? AudioStream);

    public static KoreanCaptionSrt Open(string source, int stream)
    {
        var media = new FileInfo(source);
        string stamp = FormattableString.Invariant($"{media.Length} {media.LastWriteTimeUtc.Ticks}");
        string filename = Path.ChangeExtension(source, ".srt");
        var file = new FileInfo(filename);
        if (!file.Exists)
        {
            string legacyName = FormattableString.Invariant($"{source}.audio-{stream}.ko");
            var legacy = OpenLegacy(filename, legacyName, stamp, media.Name, stream);
            legacy.lastMetadataWrite = LastWrite(legacy.MetadataFile);
            return legacy;
        }

        var metadata = ReadMetadata(filename);
        bool owned = metadata is { MediaName.Length: > 0, AudioStream: not null };
        bool sameSource = owned && string.Equals(metadata!.MediaName, media.Name, StringComparison.OrdinalIgnoreCase);
        bool sameStream = sameSource && metadata!.AudioStream == stream;
        bool sameMedia = sameStream && metadata!.MediaStamp == stamp;
        var store = new KoreanCaptionSrt(filename, stamp, media.Name, stream, sameMedia ? metadata!.Provider : null)
        {
            lastWrite = file.LastWriteTimeUtc,
            originals = (sameMedia ? metadata!.Originals : null) ?? new(),
            readOnly = !sameStream,
            IsManaged = owned
        };
        store.lastMetadataWrite = LastWrite(store.MetadataFile);
        if (sameMedia)
            store.LoadCues(ReadSrt(ReadFile(file)));
        return store;
    }

    private static Metadata? ReadMetadata(string path)
    {
        var file = new FileInfo(path + ".koview.json");
        if (!file.Exists)
            return null;
        try
        {
            var metadata = JsonSerializer.Deserialize<Metadata>(ReadFile(file));
            return metadata is { MediaStamp.Length: > 0, Originals: not null } &&
                Enum.IsDefined(metadata.Provider) ? metadata : null;
        }
        catch (JsonException) { return null; }
    }

    private static KoreanCaptionSrt OpenLegacy(string filename, string legacyName, string stamp, string mediaName, int stream)
    {
        var oldSrt = new FileInfo(legacyName + ".srt");
        if (oldSrt.Exists && ReadMetadata(oldSrt.FullName) is { } metadata && metadata.MediaStamp == stamp)
        {
            var migrated = new KoreanCaptionSrt(filename, stamp, mediaName, stream, metadata.Provider)
            {
                migrate = true,
                originals = metadata.Originals
            };
            migrated.LoadCues(ReadSrt(ReadFile(oldSrt)));
            return migrated;
        }

        var file = new FileInfo(legacyName + ".smi");
        if (!file.Exists)
            return new(filename, stamp, mediaName, stream, null);
        string content = ReadFile(file);
        var owner = Regex.Match(content, @"<!-- KoView captions v1 (\d+ \d+) (\w+) -->");
        if (!owner.Success || owner.Groups[1].Value != stamp ||
            !Enum.TryParse<CaptionProvider>(owner.Groups[2].Value, out var savedProvider) || !Enum.IsDefined(savedProvider))
            return new(filename, stamp, mediaName, stream, null);

        var store = new KoreanCaptionSrt(filename, stamp, mediaName, stream, savedProvider) { migrate = true };
        var cues = new List<KoreanCaption>();
        long previousTime = -1;
        string? previousText = null;
        foreach (Match cue in LegacySync.Matches(content))
        {
            if (!long.TryParse(cue.Groups[1].Value, out long time) || time <= previousTime ||
                time / (1000L * WindowSeconds) >= int.MaxValue)
                continue;
            if (previousText is { Length: > 0 } && previousTime >= 0)
                cues.Add(new(previousTime / 1000d, time / 1000d, previousText));
            previousTime = time;
            previousText = Normalize(WebUtility.HtmlDecode(cue.Groups[2].Value));
        }
        store.LoadCues(cues);
        foreach (Match original in Regex.Matches(content, @"<!-- KoView window (\d+) ([A-F0-9]{64}) -->"))
        {
            if (int.TryParse(original.Groups[1].Value, out int window))
                store.originals[window] = original.Groups[2].Value;
        }
        return store;
    }

    private void LoadCues(IEnumerable<KoreanCaption> cues)
    {
        foreach (var group in cues.OrderBy(caption => caption.Start).GroupBy(caption => (int)(caption.Start / WindowSeconds)))
            windows[group.Key] = group.ToArray();
    }

    private static IEnumerable<KoreanCaption> ReadSrt(string content)
    {
        foreach (string block in Regex.Split(content.ReplaceLineEndings("\n"), @"\n[ \t]*\n"))
        {
            string[] lines = block.Trim().Split('\n');
            if (lines.Length < 3 || !int.TryParse(lines[0], out _))
                continue;
            var timing = SrtTiming.Match(lines[1].Trim());
            if (timing.Success && TryParseTime(timing.Groups[1].Value, out long start) &&
                TryParseTime(timing.Groups[2].Value, out long end) && end > start)
                yield return new(start / 1000d, end / 1000d, string.Join("\n", lines.Skip(2)));
        }
    }

    private static bool TryParseTime(string value, out long milliseconds)
    {
        milliseconds = 0;
        int separator = value.IndexOf(':');
        if (!int.TryParse(value.AsSpan(0, separator), NumberStyles.None, CultureInfo.InvariantCulture, out int hours))
            return false;
        int minutes = int.Parse(value.AsSpan(separator + 1, 2), CultureInfo.InvariantCulture);
        int seconds = int.Parse(value.AsSpan(separator + 4, 2), CultureInfo.InvariantCulture);
        int fraction = int.Parse(value.AsSpan(separator + 7, 3), CultureInfo.InvariantCulture);
        milliseconds = ((hours * 60L + minutes) * 60 + seconds) * 1000 + fraction;
        return minutes < 60 && seconds < 60 && milliseconds / (1000L * WindowSeconds) < int.MaxValue;
    }

    private static string ReadFile(FileInfo file) =>
        file.Length <= MaxFileBytes ? File.ReadAllText(file.FullName) : throw new IOException();

    public KoreanCaption[] Read(int index) => windows.GetValueOrDefault(index) ?? [];

    public bool MatchesSubtitleFile(string path) => string.Equals(filename, path, StringComparison.OrdinalIgnoreCase);

    public void MigrateLegacy()
    {
        if (migrate && HasCaptions && Provider is { } savedProvider)
            Save(-1, [], savedProvider);
    }

    public bool IsEdited(int index) => originals.TryGetValue(index, out string? hash)
        ? hash != Fingerprint(Read(index))
        : windows.ContainsKey(index);

    public void Save(int index, KoreanCaption[] captions, CaptionProvider activeProvider)
    {
        if (readOnly)
            return;
        bool update = captions.Length > 0 && !SameText(Read(index), captions) && !IsEdited(index);
        if (!update && !migrate)
            return;
        if (LastWrite(filename) != lastWrite || LastWrite(MetadataFile) != lastMetadataWrite)
            throw new IOException();

        if (update)
        {
            windows[index] = captions.Select(caption => caption with { Text = Normalize(caption.Text) })
                .Where(caption => Milliseconds(caption.End) > Milliseconds(caption.Start)).ToArray();
            originals[index] = Fingerprint(windows[index]);
        }
        var srt = new StringBuilder();
        int number = 0;
        foreach (var caption in windows.Values.SelectMany(captions => captions))
        {
            srt.AppendLine((++number).ToString(CultureInfo.InvariantCulture))
                .Append(FormatTime(caption.Start)).Append(" --> ").AppendLine(FormatTime(caption.End))
                .AppendLine(caption.Text.ReplaceLineEndings(Environment.NewLine)).AppendLine();
        }

        // Write the playable file first. If metadata writing fails, existing subtitles remain readable.
        WriteFile(filename, srt.ToString(), lastWrite.HasValue);
        lastWrite = LastWrite(filename);
        WriteFile(MetadataFile, JsonSerializer.Serialize(new Metadata(mediaStamp, activeProvider, originals, mediaName, stream)),
            lastMetadataWrite.HasValue);
        lastMetadataWrite = LastWrite(MetadataFile);
        migrate = false;
        IsManaged = true;
    }

    private static DateTime? LastWrite(string target)
    {
        var file = new FileInfo(target);
        return file.Exists ? file.LastWriteTimeUtc : null;
    }

    private static void WriteFile(string target, string content, bool overwrite)
    {
        string temporary = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, content);
            File.Move(temporary, target, overwrite);
        }
        finally
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
        }
    }

    public static bool SameText(KoreanCaption[] left, KoreanCaption[] right) =>
        left.Select(caption => Normalize(caption.Text)).SequenceEqual(right.Select(caption => Normalize(caption.Text)));

    private static string Normalize(string text) =>
        string.Join(" ", text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static long Milliseconds(double seconds) => (long)Math.Round(seconds * 1000);

    private static string FormatTime(double seconds)
    {
        long milliseconds = Milliseconds(seconds);
        return FormattableString.Invariant(
            $"{milliseconds / 3600000:00}:{milliseconds / 60000 % 60:00}:{milliseconds / 1000 % 60:00},{milliseconds % 1000:000}");
    }

    private static string Fingerprint(KoreanCaption[] captions) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", captions.Select(caption =>
            FormattableString.Invariant($"{Milliseconds(caption.Start)} {Milliseconds(caption.End)} {Normalize(caption.Text)}"))))));
}
