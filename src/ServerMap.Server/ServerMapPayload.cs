using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Web;
using TCFModManager.ServerMap.Contract;

namespace TCFModManager.ServerMap;

//
// Everything this server mod does:
//
//   GET /tcfservermap/hello - the handshake TCFModManager probes to decide whether it can talk to
//                             this server. THE ONLY UNAUTHENTICATED ROUTE, on purpose: it is asked
//                             before the user has been given a key, it discloses nothing a port scan
//                             would not, and gating it would leave a client unable to tell "wrong
//                             address" from "right address, no key".
//   GET /tcfservermap/list  - the mod list this server publishes, served verbatim from the file the
//                             operator dropped into config\. See PublishedModList. Needs the key.
//   POST /tcfservermap/report   - a machine running TCFModManager says it is here, what it is,
//                                 whether the game is running, and (when asked) what it has
//                                 installed. Sent once a minute. Needs the key.
//   POST /tcfservermap/withdraw - a machine stops reporting and is taken off the map. Needs the key.
//   GET /tcfservermap/clients   - the map: every machine that reports here. Needs the key.
//   GET /tcfservermap/profile?id=<profile id>[&since=<written>]
//                               - one SPT profile as this server saved it, so a client can show its
//                                 money and raid record. "since" is the "written" of the copy the
//                                 client already holds; an unchanged profile comes back as
//                                 "unchanged": true without the profile. With hideOtherProfiles
//                                 on, a profile the calling machine (X-ServerMap-Client) didn't
//                                 make comes back as "hidden": true. Needs the key.
//   GET /tcfservermap/profiles  - the host's profile rules (hideOtherProfiles, protectOtherProfiles
//                                 in servermap.json), the profiles the calling machine made, and
//                                 the mod list each profile plays with (ProfilePlaylists), hidden
//                                 profiles left out. The server machine itself is under no rules.
//                                 Needs the key.
//   POST /tcfservermap/claim    - {clientId, profileId}: the machine that just made a profile says
//                                 so. Only a profile made in the last ten minutes that nobody owns
//                                 can be claimed. See ProfileOwners. Needs the key.
//   POST /tcfservermap/echo - diagnostic. Reports the request body exactly as it arrived. Kept from
//                             the transport spike because "the body arrived mangled" is the one
//                             class of bug that is impossible to reason about without it. Needs the
//                             key - a diagnostic that reflects input is still a route.
//
// This mod serves a LIST, never mod files. That is the whole design: TCFModManager installs from
// The Forge and nowhere else, so a server that could push bytes would break the one rule the app is
// built on. There is no file route, and adding one is not a small change.
//
public sealed class ServerMapPayload : IServerMapPayload
{
    private const int Protocol = 1;

    public const string ClientHeaderName = "X-ServerMap-Client";

    private const int MaxReportBytes = 1024 * 1024;

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private readonly string _configDirectory;

    private readonly Func<DateTimeOffset> _now;

    private readonly ClientRegistry _clients;

    private readonly string? _profilesDirectory;

    private readonly ProfileOwners _owners;

    private readonly ProfilePlaylists _playlists;

    // What the stub's loader calls: the config folder is found from where this assembly sits.
    public ServerMapPayload()
        : this(PublishedModList.ConfigDirectory(Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location) ?? "."),
            profilesDirectory: ServerProfiles.FindDirectory())
    {
    }

    // The tests' way in: a config folder of their own, a clock they can move, and a profiles folder.
    internal ServerMapPayload(string configDirectory, Func<DateTimeOffset>? now = null, string? profilesDirectory = null)
    {
        _configDirectory = configDirectory;
        _now = now ?? (() => DateTimeOffset.UtcNow);
        _profilesDirectory = profilesDirectory;
        _owners = new ProfileOwners(configDirectory);
        _playlists = new ProfilePlaylists(configDirectory);

        //
        // Generated when the server starts, not when someone first fails to authenticate.
        //
        // The operator needs the key BEFORE anyone connects - it is the thing they send out with the
        // address. Generating it lazily meant the file did not exist until a stranger had already
        // been refused, which is exactly backwards: the person who needs it first is the one running
        // the server, and they should find it waiting for them.
        //
        ServerMapKey.Current(_configDirectory);

        _clients = new ClientRegistry(_configDirectory, _now);

        AppDomain.CurrentDomain.ProcessExit += (_, _) => _clients.Flush();
    }

    public string RoutePrefix => "/tcfservermap";

    public Task<PayloadResponse> HandleAsync(PayloadRequest request, CancellationToken cancellationToken)
    {
        var route = request.Path.Length > RoutePrefix.Length ? request.Path[RoutePrefix.Length..] : "";

        var path = route.ToLowerInvariant();

        //
        // LAN-only comes first, before the handshake and before the key: the operator has said this
        // server answers its own network and nobody else, and that includes telling a stranger
        // anything about it. The refusal says why, so a player outside it is not left guessing.
        //
        if (ServerMapSettings.Current(_configDirectory).LanOnly && !FromLocalNetwork(request))
            return Task.FromResult(OutsideNetwork());

        //
        // Everything but the handshake is gated, checked here rather than per route so adding a
        // route cannot accidentally add an open one.
        //
        if (path != "/hello" && !Authorized(request)) return Task.FromResult(Unauthorized());

        return Task.FromResult(path switch
        {
            "/hello" => Hello(),
            "/list" => List(),
            "/report" => Post(request, Report),
            "/withdraw" => Post(request, Withdraw),
            "/clients" => Clients(request),
            "/profile" => Profile(request),
            "/profiles" => Profiles(request),
            "/claim" => Post(request, Claim),
            "/echo" => Echo(request),
            _ => NotFound(route),
        });
    }

    //
    // The handshake carries the published list's revision, on purpose: the cheap probe the client
    // already makes to see whether this server is reachable also answers "is there anything newer
    // than what I hold", so the list itself is only fetched when that number moves.
    //
    private PayloadResponse Hello()
    {
        var published = PublishedModList.Current(_configDirectory);

        var body = new
        {
            protocol = Protocol,
            modVersion = ModVersion(),
            serverName = Environment.MachineName,
            requiresKey = true,
            hasList = published is not null,
            listRevision = published?.Revision,
            listName = published?.Name,
            listEntryCount = published?.EntryCount,
            reportIntervalSeconds = ClientRegistry.IntervalSeconds,
            capabilities = published is not null
                ? new[] { "hello", "list", "map", "echo", "profile", "owners" }
                : new[] { "hello", "map", "echo", "profile", "owners" },
        };

        return new PayloadResponse(200, "application/json", JsonSerializer.Serialize(body, Json));
    }

    //
    // The file, byte for byte. It is already the format TCFModManager reads, so re-encoding it here
    // would be a second implementation of one format, free to drift from the real one.
    //
    // 404 when nothing is published, which the client reads as "this server has no list" rather than
    // as a failure - a server can run this mod and deliberately offer nothing.
    //
    private PayloadResponse List()
    {
        var published = PublishedModList.Current(_configDirectory);

        if (published is null)
        {
            //
            // Deliberately does NOT name the config folder. An earlier version returned the full
            // path so an operator reading their own server's reply would know where to put a list -
            // helpful, and also a directory layout handed to anyone who can reach the port. The
            // operator has the app and the README; a stranger gets nothing.
            //
            var body = new
            {
                protocol = Protocol,
                error = "This server does not publish a mod list.",
            };

            return new PayloadResponse(404, "application/json", JsonSerializer.Serialize(body, Json));
        }

        return new PayloadResponse(200, "application/json", published.Json);
    }

    //
    // What arrived, how long it was, whether the first bytes carry a compression header, and whether
    // it reads back as the text that was sent. SPT's own listener zlib-decompresses request bodies;
    // ours handles the request outright so nothing in that path runs, and this is what proves it.
    //
    private static PayloadResponse Echo(PayloadRequest request)
    {
        var body = request.Body;

        var looksZlib = body.Length >= 2 && body[0] == 0x78 && body[1] is 0x01 or 0x5E or 0x9C or 0xDA;
        var looksGzip = body.Length >= 2 && body[0] == 0x1F && body[1] == 0x8B;

        string? asText = null;
        try
        {
            asText = new UTF8Encoding(false, true).GetString(body);
        }
        catch (DecoderFallbackException)
        {
            // Not valid UTF-8, which would itself mean something rewrote it.
        }

        var report = new
        {
            protocol = Protocol,
            method = request.Method,
            query = request.Query,
            receivedBytes = body.Length,
            firstBytesHex = Convert.ToHexString(body.AsSpan(0, Math.Min(16, body.Length))),
            looksZlibCompressed = looksZlib,
            looksGzipCompressed = looksGzip,
            isValidUtf8 = asText is not null,
            bodyAsText = asText,
            contentType = Header(request, "Content-Type"),
            contentLength = Header(request, "Content-Length"),
            contentEncoding = Header(request, "Content-Encoding"),
            requestCompressed = Header(request, "requestcompressed"),
            allHeaders = request.Headers,
        };

        return new PayloadResponse(200, "application/json", JsonSerializer.Serialize(report, Json));
    }

    private static PayloadResponse Post(PayloadRequest request, Func<PayloadRequest, PayloadResponse> handler) =>
        string.Equals(request.Method, "POST", StringComparison.OrdinalIgnoreCase)
            ? handler(request)
            : Error(405, "This route takes a POST.");

    private PayloadResponse Report(PayloadRequest request)
    {
        if (request.Body.Length > MaxReportBytes) return Error(413, "The report is too large.");

        ClientReport? report;
        try
        {
            report = JsonSerializer.Deserialize<ClientReport>(request.Body, ClientRegistry.Json);
        }
        catch (JsonException)
        {
            return Error(400, "The report is not valid JSON.");
        }

        if (report is null) return Error(400, "The report is empty.");
        if (report.Protocol != Protocol) return Error(409, $"This server speaks protocol {Protocol}.");

        var outcome = _clients.Report(report);
        if (!outcome.Accepted) return Error(400, outcome.Error ?? "The report was refused.");

        var body = new
        {
            protocol = Protocol,
            intervalSeconds = ClientRegistry.IntervalSeconds,
            resend = outcome.Resend,
        };

        return new PayloadResponse(200, "application/json", JsonSerializer.Serialize(body, Json));
    }

    private PayloadResponse Withdraw(PayloadRequest request)
    {
        string? clientId = null;
        try
        {
            using var document = JsonDocument.Parse(request.Body);
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (property.NameEquals("clientId") && property.Value.ValueKind == JsonValueKind.String)
                    clientId = property.Value.GetString();
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return Error(400, "The request is not valid JSON.");
        }

        var body = new { protocol = Protocol, removed = _clients.Withdraw(clientId) };

        return new PayloadResponse(200, "application/json", JsonSerializer.Serialize(body, Json));
    }

    //
    // Client ids are never sent back out. Anyone holding the key could otherwise read everybody's
    // id and withdraw them; instead a machine names itself in a header and its own row comes back
    // marked isYou.
    //
    private PayloadResponse Clients(PayloadRequest request)
    {
        var you = Header(request, ClientHeaderName);
        var now = _now();

        var clients = _clients.Snapshot().Select(c => new
        {
            isYou = you is not null && string.Equals(you, c.ClientId, StringComparison.OrdinalIgnoreCase),
            displayName = c.DisplayName,
            hosts = c.Hosts,
            plays = c.Plays,
            headless = c.Headless,
            gameRunning = c.GameRunning,
            sptVersion = c.SptVersion,
            appVersion = c.AppVersion,
            firstSeen = c.FirstSeen,
            lastSeen = c.LastSeen,
            secondsSinceSeen = (long)Math.Max(0, (now - c.LastSeen).TotalSeconds),
            inventoryReportedAt = c.InventoryReportedAt,
            mods = c.Mods,
        });

        var body = new
        {
            protocol = Protocol,
            serverTime = now,
            intervalSeconds = ClientRegistry.IntervalSeconds,
            clients,
        };

        return new PayloadResponse(200, "application/json", JsonSerializer.Serialize(body, Json));
    }

    private PayloadResponse Profile(PayloadRequest request)
    {
        if (!string.Equals(request.Method, "GET", StringComparison.OrdinalIgnoreCase))
            return Error(405, "This route takes a GET.");

        var query = HttpUtility.ParseQueryString(request.Query ?? string.Empty);
        var id = query["id"];
        if (!ServerProfiles.IsProfileId(id)) return Error(400, "Name a profile: ?id= and its 24-character id.");

        if (_profilesDirectory is null) return Error(500, "This server's profiles folder wasn't found.");

        if (Rules(request).HideOtherProfiles && !_owners.IsOwner(id!, Header(request, ClientHeaderName)))
        {
            var hidden = new { protocol = Protocol, profileId = id, hidden = true, profile = (object?)null };
            return new PayloadResponse(200, "application/json", JsonSerializer.Serialize(hidden, Json));
        }

        long? since = long.TryParse(query["since"], out var held) ? held : null;
        var read = ServerProfiles.Read(_profilesDirectory, id!, since);

        var head = JsonSerializer.Serialize(new
        {
            protocol = Protocol,
            profileId = id,
            written = read.Written,
            unchanged = read.State == ProfileReadState.Unchanged,
            busy = read.State == ProfileReadState.Busy,
        });

        var profile = read.State == ProfileReadState.Found ? read.Json! : "null";

        return new PayloadResponse(200, "application/json", head[..^1] + ",\"profile\":" + profile + "}");
    }

    private PayloadResponse Profiles(PayloadRequest request)
    {
        if (!string.Equals(request.Method, "GET", StringComparison.OrdinalIgnoreCase))
            return Error(405, "This route takes a GET.");

        var rules = Rules(request);
        var owned = _owners.OwnedBy(Header(request, ClientHeaderName));
        var body = new
        {
            protocol = Protocol,
            hideOtherProfiles = rules.HideOtherProfiles,
            protectOtherProfiles = rules.ProtectOtherProfiles,
            owned,
            playlists = _playlists.Current()
                .Where(p => !rules.HideOtherProfiles || owned.Contains(p.Key, StringComparer.OrdinalIgnoreCase))
                .ToDictionary(p => p.Key, p => p.Value),
        };

        return new PayloadResponse(200, "application/json", JsonSerializer.Serialize(body, Json));
    }

    private PayloadResponse Claim(PayloadRequest request)
    {
        string? clientId = null, profileId = null;
        try
        {
            using var document = JsonDocument.Parse(request.Body);
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (property.Value.ValueKind != JsonValueKind.String) continue;
                if (property.NameEquals("clientId")) clientId = property.Value.GetString();
                else if (property.NameEquals("profileId")) profileId = property.Value.GetString();
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return Error(400, "The request is not valid JSON.");
        }

        if (!ClientReport.IsClientId(clientId)) return Error(400, "clientId must be a GUID.");
        if (!ServerProfiles.IsProfileId(profileId)) return Error(400, "profileId must be a profile id.");
        if (_profilesDirectory is null) return Error(500, "This server's profiles folder wasn't found.");

        var outcome = _owners.Claim(profileId!, clientId!, ServerProfiles.CreatedUtc(_profilesDirectory, profileId!), _now());

        var body = new
        {
            protocol = Protocol,
            claimed = outcome == ClaimOutcome.Claimed,
            reason = outcome switch
            {
                ClaimOutcome.Claimed => null,
                ClaimOutcome.OwnedByAnother => "ownedByAnother",
                ClaimOutcome.NoSuchProfile => "noSuchProfile",
                ClaimOutcome.TooOld => "tooOld",
                _ => "notSaved",
            },
        };

        return new PayloadResponse(200, "application/json", JsonSerializer.Serialize(body, Json));
    }

    // The host's profile rules as they apply to this caller: none for the server machine itself.
    private ServerMapSettings Rules(PayloadRequest request) =>
        IsServerMachine(request) ? ServerMapSettings.Defaults : ServerMapSettings.Current(_configDirectory);

    private static bool IsServerMachine(PayloadRequest request) =>
        System.Net.IPAddress.TryParse(Header(request, PayloadHeaders.RemoteAddress), out var address)
        && System.Net.IPAddress.IsLoopback(address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address);

    private static PayloadResponse Error(int status, string message) =>
        new(status, "application/json", JsonSerializer.Serialize(new { protocol = Protocol, error = message }, Json));

    private static bool _warnedNoAddress;

    //
    // The address comes from the stub, which takes it from the socket and drops any copy a caller
    // sent. A stub older than 0.2.0 sends none, and then nothing can be checked - so with LAN-only
    // on, an unknown address is treated as outside: the operator asked for the stricter answer.
    //
    private static bool FromLocalNetwork(PayloadRequest request)
    {
        var address = Header(request, PayloadHeaders.RemoteAddress);

        if (address is null)
        {
            if (!_warnedNoAddress)
            {
                _warnedNoAddress = true;
                Console.Error.WriteLine(
                    "[TCFMM ServerMap] LAN-only is on, but the stub in user\\mods does not pass the caller's address " +
                    "- every request is refused. Install the stub from the same zip as this payload.");
            }

            return false;
        }

        return LocalNetwork.IsLocal(address);
    }

    private static PayloadResponse OutsideNetwork()
    {
        var body = new
        {
            protocol = Protocol,
            error = "This server only answers machines on its own network.",
            reason = "lanOnly",
        };

        return new PayloadResponse(403, "application/json", JsonSerializer.Serialize(body, Json));
    }

    private bool Authorized(PayloadRequest request) =>
        ServerMapKey.Verify(ServerMapKey.Current(_configDirectory), Header(request, ServerMapKey.HeaderName));

    //
    // 401 and nothing else. It does not say whether a key was sent, whether it was close, or what
    // the server expects - the client already knows from the handshake that a key is needed, and
    // anyone who does not is not owed the detail.
    //
    private static PayloadResponse Unauthorized()
    {
        var body = new
        {
            protocol = Protocol,
            error = "This route needs the server's shared key. Ask whoever runs the server for it.",
        };

        return new PayloadResponse(401, "application/json", JsonSerializer.Serialize(body, Json));
    }

    private static string? Header(PayloadRequest request, string name) =>
        request.Headers.TryGetValue(name, out var value) ? value : null;

    private static PayloadResponse NotFound(string route)
    {
        var body = new
        {
            protocol = Protocol,
            error = $"No route '{route}'.",
            routes = new[] { "/hello", "/list", "/report", "/withdraw", "/clients", "/profile", "/profiles", "/claim", "/echo" },
        };

        return new PayloadResponse(404, "application/json", JsonSerializer.Serialize(body, Json));
    }

    private static string ModVersion() =>
        Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion
        ?? "0.0.0";
}
