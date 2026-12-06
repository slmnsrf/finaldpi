using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace FinalDPI.Core.Lists;

/// <summary>
/// Keeps the OISD NSFW list (GPL-3.0, sjhgvr/oisd; see <c>data/lists/LICENSE-oisd.txt</c>) up to date for the
/// <see cref="GroupId.Adult"/> group (spec §9). FinalDPI never edits the list: the download is validated and stored
/// gzip-compressed as received. Files: <c>&lt;dataDir&gt;\lists\adult-oisd-nsfw.txt.gz</c> and the refresh record
/// <c>&lt;dataDir&gt;\lists\adult-oisd-nsfw.json</c>. Failures keep the last good copy.
/// Call <see cref="RefreshIfDueAsync"/> only while the group is enabled; the HTTP timeout is the caller's
/// <see cref="HttpClient"/> setting.
/// </summary>
public sealed class AdultListUpdater
{
    /// <summary>Upstream URL (pinned in the plan's Global Constraints).</summary>
    public const string SourceUrl = "https://nsfw.oisd.nl/domainswild2";

    /// <summary>A download with fewer entries is treated as truncated and rejected.</summary>
    public const int MinimumEntries = 100_000;

    /// <summary>Header line that identifies the list.</summary>
    public const string ExpectedTitle = "# Title: oisd nsfw";

    /// <summary>Minimum time between successful refreshes.</summary>
    public static readonly TimeSpan RefreshInterval = TimeSpan.FromHours(24);

    /// <summary>Minimum time between attempts after a failed one.</summary>
    public static readonly TimeSpan RetryInterval = TimeSpan.FromHours(1);

    private const long MaxDownloadBytes = 64L * 1024 * 1024;

    private readonly HttpClient _http;
    private readonly TimeProvider _clock;
    private readonly string? _bundledPath;

    /// <summary>Creates an updater.</summary>
    /// <param name="http">Client used for the download (tests pass a fake handler).</param>
    /// <param name="dataDir">Service data directory (e.g. <c>%ProgramData%\FinalDPI</c>).</param>
    /// <param name="clock">Time source for the 24 h rule.</param>
    /// <param name="bundledPath">The copy shipped with the installer (<c>data\lists\adult-oisd-nsfw.txt.gz</c>), used
    /// by <see cref="Load"/> until a download has succeeded. Optional.</param>
    public AdultListUpdater(HttpClient http, string dataDir, TimeProvider clock, string? bundledPath = null)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentException.ThrowIfNullOrEmpty(dataDir);
        ArgumentNullException.ThrowIfNull(clock);
        _http = http;
        _clock = clock;
        _bundledPath = bundledPath;
        ListPath = Path.Combine(dataDir, "lists", "adult-oisd-nsfw.txt.gz");
        StatePath = Path.Combine(dataDir, "lists", "adult-oisd-nsfw.json");
    }

    /// <summary>Where the downloaded list is stored (gzip).</summary>
    public string ListPath { get; }

    /// <summary>Where the last success / attempt times are stored.</summary>
    public string StatePath { get; }

    /// <summary>When the last download was accepted, or null if never.</summary>
    public DateTimeOffset? LastSuccess => ReadState().LastSuccess;

    /// <summary>
    /// Downloads and installs a fresh list when the last success is at least 24 h old (and no attempt failed in the
    /// last hour). The download must have the <c># Title: oisd nsfw</c> header and at least 100,000 entries;
    /// otherwise the previous copy stays.
    /// </summary>
    /// <returns>True when a new list was installed; false when not due or the download failed or was rejected.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    public async Task<bool> RefreshIfDueAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var state = ReadState();
        var now = _clock.GetUtcNow();
        if (state.LastSuccess is { } ok && now - ok < RefreshInterval)
        {
            return false;
        }

        if (state.LastAttempt is { } tried && now - tried < RetryInterval)
        {
            return false;
        }

        state.LastAttempt = now;
        WriteState(state);

        byte[] body;
        try
        {
            body = await DownloadAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException or InvalidDataException)
        {
            return false; // network failure, timeout or oversize: keep the last good copy
        }

        if (!IsValid(body))
        {
            return false;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(ListPath)!);
        AtomicFile.Write(ListPath, stream =>
        {
            using var gz = new GZipStream(stream, CompressionLevel.Optimal, leaveOpen: true);
            gz.Write(body);
        });

        state.LastSuccess = now;
        WriteState(state);
        return true;
    }

    /// <summary>
    /// Parses the stored list (or the bundled copy before the first successful download). Each line is a domain that
    /// covers its subdomains (whole TLDs such as <c>porn</c> included, as OISD intends); comments, blanks and invalid lines are skipped. Reads and parses the whole file on each
    /// call, so cache the result. Returns no entries when neither file exists.
    /// </summary>
    public IEnumerable<Entry> Load()
    {
        if (File.Exists(ListPath))
        {
            return ListFile.ReadFile(ListPath, allowTopLevelDomains: true);
        }

        if (_bundledPath is not null && File.Exists(_bundledPath))
        {
            return ListFile.ReadFile(_bundledPath, allowTopLevelDomains: true);
        }

        return [];
    }

    private async Task<byte[]> DownloadAsync(CancellationToken ct)
    {
        using var response = await _http.GetAsync(SourceUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is > MaxDownloadBytes)
        {
            throw new InvalidDataException("Adult list download is larger than allowed.");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > MaxDownloadBytes)
            {
                throw new InvalidDataException("Adult list download is larger than allowed.");
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    private static bool IsValid(byte[] body)
    {
        using var reader = new StreamReader(new MemoryStream(body), Encoding.UTF8);
        var titleSeen = false;
        var inHeader = true;
        var entries = 0;
        while (reader.ReadLine() is { } line)
        {
            var t = line.AsSpan().Trim();
            if (t.IsEmpty)
            {
                continue;
            }

            if (t[0] == '#')
            {
                if (inHeader && t.Equals(ExpectedTitle, StringComparison.OrdinalIgnoreCase))
                {
                    titleSeen = true;
                }

                continue;
            }

            inHeader = false;
            entries++;
        }

        return titleSeen && entries >= MinimumEntries;
    }

    private AdultListStateDto ReadState()
    {
        try
        {
            if (File.Exists(StatePath))
            {
                using var fs = new FileStream(StatePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                return JsonSerializer.Deserialize(fs, ListsJsonContext.Default.AdultListStateDto) ?? new AdultListStateDto();
            }
        }
        catch (JsonException)
        {
            // Corrupt record: treat as never refreshed. The list file itself is untouched.
        }

        return new AdultListStateDto();
    }

    private void WriteState(AdultListStateDto state)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(StatePath)!);
        AtomicFile.Write(StatePath, stream => JsonSerializer.Serialize(stream, state, ListsJsonContext.Default.AdultListStateDto));
    }
}
