using System.Text.Json;

namespace TCFModManager.ServerMap;

//
// The mod list each profile plays with, by name, in data\ServerMap\profile-playlists.json beside the
// key. TCF Mod Manager on the server machine writes it; this only reads it, whenever it changes.
//
public sealed class ProfilePlaylists
{
    public const string FileName = "profile-playlists.json";

    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    private readonly object _gate = new();
    private readonly string _path;
    private IReadOnlyDictionary<string, string> _playlists = new Dictionary<string, string>();
    private long _length = -1;
    private DateTime _written;

    public ProfilePlaylists(string configDirectory) => _path = Path.Combine(configDirectory, FileName);

    public IReadOnlyDictionary<string, string> Current()
    {
        lock (_gate)
        {
            try
            {
                var info = new FileInfo(_path);
                if (!info.Exists)
                {
                    _length = -1;
                    return _playlists = new Dictionary<string, string>();
                }

                if (info.Length == _length && info.LastWriteTimeUtc == _written) return _playlists;

                var stored = JsonSerializer.Deserialize<StoredPlaylists>(File.ReadAllText(_path), Json);
                _playlists = (stored?.Playlists ?? [])
                    .Where(p => ServerProfiles.IsProfileId(p.Key) && !string.IsNullOrWhiteSpace(p.Value))
                    .ToDictionary(p => p.Key, p => p.Value!);
                _length = info.Length;
                _written = info.LastWriteTimeUtc;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                // Mid-write or hand-edited into something unreadable: the last good read stands.
            }

            return _playlists;
        }
    }

    private sealed class StoredPlaylists
    {
        public Dictionary<string, string?>? Playlists { get; set; }
    }
}
