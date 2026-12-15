using System.Text.RegularExpressions;

namespace Rct.Api.Services;

/// <summary>
/// Findet lokal abgelegte Review-Videos anhand ihrer YouTube-Id. Der Ordner kommt aus
/// <c>Videos:Path</c> (leer = Funktion aus), die Dateien heißen „… [Id].mp4" (yt-dlp/Pinchflat).
///
/// <para>Im selben Ordner dürfen fremde Videos liegen: diese Klasse gibt NICHTS von sich aus
/// heraus, sie beantwortet nur „welche Datei gehört zu dieser Id". Welche Id erlaubt ist,
/// entscheidet der Aufrufer aus der Datenbank, nie aus Nutzereingaben.</para>
/// </summary>
public sealed partial class VideoLibrary
{
    /// <summary>So lange gilt das Verzeichnis-Abbild. Kurz, weil neue Videos oft erst Stunden
    /// nach dem Kapitel kommen und ohne Neustart auftauchen müssen.</summary>
    private static readonly TimeSpan IndexTtl = TimeSpan.FromSeconds(30);

    // Symlinks (ReparsePoint) werden weder gelistet noch betreten — nichts außerhalb des Ordners.
    private static readonly EnumerationOptions Listing = new()
    {
        RecurseSubdirectories = true,
        MaxRecursionDepth = 3,
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint,
    };

    private readonly string? _root;
    private readonly ILogger<VideoLibrary> _logger;
    private readonly object _lock = new();
    private Dictionary<string, string> _index = new(StringComparer.Ordinal);
    private DateTime _indexedAt = DateTime.MinValue;

    public VideoLibrary(IConfiguration config, ILogger<VideoLibrary> logger)
    {
        _logger = logger;
        var path = config["Videos:Path"];
        _root = string.IsNullOrWhiteSpace(path) ? null : Path.GetFullPath(path.Trim());
        if (_root != null && !Directory.Exists(_root))
            _logger.LogWarning("Videos:Path {Path} does not exist — review videos are unavailable.", _root);
    }

    /// <summary>Ist der Videoordner konfiguriert und gerade erreichbar?</summary>
    public bool IsAvailable => _root != null && Directory.Exists(_root);

    /// <summary>Pfad der Datei zu einer Video-Id; <c>null</c> = (noch) nicht da.</summary>
    public string? Find(string videoId)
    {
        if (_root == null || !VideoId().IsMatch(videoId)) return null;
        lock (_lock)
        {
            if (DateTime.UtcNow - _indexedAt > IndexTtl)
            {
                _index = BuildIndex(_root);
                _indexedAt = DateTime.UtcNow;
            }
            return _index.GetValueOrDefault(videoId);
        }
    }

    private Dictionary<string, string> BuildIndex(string root)
    {
        var index = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            foreach (var file in new DirectoryInfo(root).EnumerateFiles("*.mp4", Listing))
            {
                var match = FileNameId().Match(file.Name);
                if (match.Success && file.Length > 0) index[match.Groups[1].Value] = file.FullName;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Video folder could not be read.");
        }
        return index;
    }

    /// <summary>YouTube-Id aus einer Video-Adresse; <c>null</c>, wenn es keine YouTube-Adresse ist.</summary>
    public static string? ExtractId(string? url)
    {
        if (!Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var uri)
            || uri.Scheme is not ("https" or "http")) return null;
        string? id = null;
        switch (uri.Host.ToLowerInvariant())
        {
            case "youtu.be":
                id = uri.AbsolutePath.Trim('/');
                break;
            case "youtube.com" or "www.youtube.com" or "m.youtube.com" or "www.youtube-nocookie.com":
                var parts = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
                if (parts is ["watch"])
                    id = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(uri.Query)["v"].FirstOrDefault();
                else if (parts is ["embed" or "shorts" or "live", var last])
                    id = last;
                break;
        }
        return id != null && VideoId().IsMatch(id) ? id : null;
    }

    [GeneratedRegex(@"\A[A-Za-z0-9_-]{11}\z")]
    private static partial Regex VideoId();

    [GeneratedRegex(@"\[([A-Za-z0-9_-]{11})\]\.mp4\z")]
    private static partial Regex FileNameId();
}
