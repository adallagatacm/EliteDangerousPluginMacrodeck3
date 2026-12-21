using System.Text;
using System.Text.Json;
using Serilog;

namespace EliteDangerousPlugin;

/// <summary>
/// Legge Status.json e i journal di Elite Dangerous e ne ricostruisce lo stato in
/// <see cref="EliteStatusModel"/>. Non conosce Macro Deck: avvisa con un solo evento,
/// <see cref="Changed"/>, e chi ascolta legge lo stato con <see cref="GetSnapshot"/>.
/// </summary>
public sealed class EliteJournalWatcher : IDisposable
{
    // Per forzare una cartella diversa (per esempio un prefisso Proton non standard).
    private const string JournalDirEnvVar = "ED_JOURNAL_DIR";

    // UnderAttack ed EscapeInterdiction sono impulsi: restano veri per qualche secondo.
    private static readonly TimeSpan PulseDuration = TimeSpan.FromSeconds(10);

    private readonly ILogger _logger;

    // _gate serializza ogni lettura di file (timer e FileSystemWatcher arrivano da thread diversi);
    // _stateLock protegge _status e _dirty, perché GetSnapshot() è chiamato da altri thread.
    private readonly object _gate = new();
    private readonly object _stateLock = new();

    private EliteStatusModel _status = new();
    private bool _dirty;

    // Tutto ciò che segue è toccato solo sotto _gate.
    private string? _journalDirectory;
    private FileSystemWatcher? _statusWatcher;
    private FileSystemWatcher? _journalWatcher;
    private Timer? _timer;
    private string? _currentJournal;
    private long _offset;
    private int _tick;
    private int _searchTick;
    private bool _warnedMissingDirectory;
    private Live _lastLive;
    private DateTime _underAttackUntil = DateTime.MinValue;
    private DateTime _escapedUntil = DateTime.MinValue;

    private volatile bool _started;
    private volatile bool _disposed;
    private volatile bool _journalFound;
    private volatile bool _rescan;   // un file journal è comparso: va riesaminata la cartella subito

    public EliteJournalWatcher(ILogger logger)
    {
        _logger = logger.ForContext<EliteJournalWatcher>();
    }

    /// <summary>Lo stato è cambiato (anche solo di poco): chi ascolta rilegge <see cref="GetSnapshot"/>.</summary>
    public event EventHandler? Changed;

    /// <summary>True quando la cartella dei journal è stata trovata.</summary>
    public bool JournalFound => _journalFound;

    /// <summary>Copia consistente dello stato corrente.</summary>
    public EliteStatusModel GetSnapshot()
    {
        lock (_stateLock) { return _status.Clone(); }
    }

    // ─────────────────────────────────────────────────────────────
    // Ciclo di vita (riavviabile: l'host può fare Shutdown e poi Initialize)
    // ─────────────────────────────────────────────────────────────

    public void Start()
    {
        if (_disposed || _started) return;

        lock (_gate)
        {
            if (_started) return;
            _started = true;

            // Ripartenza pulita: i journal vengono riletti dall'inizio e lo stato ricostruito.
            lock (_stateLock)
            {
                _status = new EliteStatusModel();
                _dirty = true;
            }
            _journalDirectory = null;
            _currentJournal = null;
            _offset = 0;
            _tick = 0;
            _searchTick = 0;
            _lastLive = default;
            _underAttackUntil = DateTime.MinValue;
            _escapedUntil = DateTime.MinValue;
            _journalFound = false;
            _rescan = false;

            _timer = new Timer(_ => Pump(wait: false), null, TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(1));
        }
    }

    public void Stop()
    {
        Timer? timer;
        FileSystemWatcher? statusWatcher, journalWatcher;

        lock (_gate)
        {
            _started = false;
            timer = _timer; _timer = null;
            statusWatcher = _statusWatcher; _statusWatcher = null;
            journalWatcher = _journalWatcher; _journalWatcher = null;
            _journalDirectory = null;
            _journalFound = false;
        }

        // Fuori dal lock: i callback dei FileSystemWatcher aspettano _gate, e Dispose() potrebbe
        // attendere proprio quei callback.
        timer?.Dispose();
        statusWatcher?.Dispose();
        journalWatcher?.Dispose();
    }

    /// <summary>Rilegge subito Status.json e i journal (azione di resync).</summary>
    public void Refresh() => Pump(wait: true);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
    }

    // ─────────────────────────────────────────────────────────────
    // Giro di lettura
    // ─────────────────────────────────────────────────────────────

    private void Pump(bool wait)
    {
        if (_disposed || !_started) return;
        if (!Monitor.TryEnter(_gate, wait ? Timeout.Infinite : 0)) return;

        try
        {
            if (!_started || !EnsureJournalDirectory()) return;

            // La scansione della cartella costa: di norma la si fa ogni 5 giri. Un nuovo journal lo
            // segnala però il FileSystemWatcher (_rescan) e in quel caso si guarda subito.
            if (_currentJournal == null || _rescan || _tick++ % 5 == 0)
            {
                _rescan = false;
                SelectCurrentJournal();
            }

            ReadJournal();
            ReadStatusFile();
            ExpirePulses();
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Error while reading Elite Dangerous files");
        }
        finally
        {
            Monitor.Exit(_gate);
        }

        FlushChanged();
    }

    private void FlushChanged()
    {
        bool raise;
        lock (_stateLock)
        {
            raise = _dirty;
            _dirty = false;
        }
        if (!raise) return;

        try { Changed?.Invoke(this, EventArgs.Empty); }
        catch (Exception ex) { _logger.Error(ex, "A Changed handler threw"); }
    }

    private void Update(Action<EliteStatusModel> change)
    {
        lock (_stateLock)
        {
            change(_status);
            _dirty = true;
        }
    }

    // ─────────────────────────────────────────────────────────────
    // Cartella dei journal (Windows, Linux/Proton, override)
    // ─────────────────────────────────────────────────────────────

    private static IEnumerable<string> CandidateJournalDirectories()
    {
        var overrideDir = Environment.GetEnvironmentVariable(JournalDirEnvVar);
        if (!string.IsNullOrWhiteSpace(overrideDir))
            yield return overrideDir;

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var savedGames = Path.Combine("Saved Games", "Frontier Developments", "Elite Dangerous");

        if (OperatingSystem.IsWindows())
        {
            yield return Path.Combine(home, savedGames);
            yield break;
        }

        if (OperatingSystem.IsLinux())
        {
            // Elite Dangerous (Steam app id 359320) gira sotto Proton: il journal sta nel prefisso Wine.
            var insidePrefix = Path.Combine("pfx", "drive_c", "users", "steamuser", savedGames);
            var steamRoots = new[]
            {
                Path.Combine(home, ".local", "share", "Steam"),
                Path.Combine(home, ".steam", "steam"),
                Path.Combine(home, ".var", "app", "com.valvesoftware.Steam", ".local", "share", "Steam"),
            };

            foreach (var root in steamRoots)
                yield return Path.Combine(root, "steamapps", "compatdata", "359320", insidePrefix);
        }
    }

    private bool EnsureJournalDirectory()
    {
        if (_journalDirectory != null) return true;

        // Cartella assente: riprova ogni 10 giri (circa 10 secondi).
        if (_searchTick++ % 10 != 0) return false;

        var dir = CandidateJournalDirectories().FirstOrDefault(Directory.Exists);
        if (dir == null)
        {
            if (!_warnedMissingDirectory)
            {
                _warnedMissingDirectory = true;
                _logger.Warning("Journal directory not found (looked in: {Dirs}) - will keep retrying. " +
                                "Set {Env} to override.",
                    string.Join(" | ", CandidateJournalDirectories()), JournalDirEnvVar);
            }
            return false;
        }

        _warnedMissingDirectory = false;
        _journalDirectory = dir;
        _journalFound = true;
        _logger.Information("Journal directory: {Dir}", dir);
        Update(_ => { });   // lo stato "cartella trovata" va comunicato anche se il resto non cambia
        CreateFileWatchers(dir);
        return true;
    }

    private void CreateFileWatchers(string dir)
    {
        // I watcher servono solo a ridurre la latenza: il timer da un secondo funziona anche senza.
        try
        {
            _statusWatcher = new FileSystemWatcher(dir, "Status.json")
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size,
                EnableRaisingEvents = true,
            };
            _statusWatcher.Changed += (_, _) => Pump(wait: true);

            _journalWatcher = new FileSystemWatcher(dir, "Journal.*.log")
            {
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
                EnableRaisingEvents = true,
            };
            _journalWatcher.Created += (_, _) =>
            {
                _rescan = true;
                Pump(wait: true);
            };
            _journalWatcher.Changed += (_, _) => Pump(wait: true);
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "FileSystemWatcher unavailable, relying on polling only");
        }
    }

    // ─────────────────────────────────────────────────────────────
    // Journal
    // ─────────────────────────────────────────────────────────────

    private void SelectCurrentJournal()
    {
        if (_journalDirectory == null) return;

        // I nomi (Journal.2026-11-13T145012.01.log) sono cronologici: il più grande è il più recente.
        var latest = Directory.EnumerateFiles(_journalDirectory, "Journal.*.log")
            .OrderByDescending(f => Path.GetFileName(f), StringComparer.Ordinal)
            .FirstOrDefault();

        if (latest == null || string.Equals(latest, _currentJournal, StringComparison.Ordinal)) return;

        _logger.Information("Current journal: {File}", Path.GetFileName(latest));
        _currentJournal = latest;
        _offset = 0;   // un journal nuovo si legge per intero: lo stato si ricostruisce dal suo inizio
    }

    private void ReadJournal()
    {
        var path = _currentJournal;
        if (path == null) return;

        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);

            if (fs.Length < _offset) _offset = 0;   // file troncato o sostituito
            if (fs.Length == _offset) return;

            var toRead = (int)(fs.Length - _offset);
            var buffer = new byte[toRead];
            fs.Seek(_offset, SeekOrigin.Begin);
            var read = fs.Read(buffer, 0, toRead);
            if (read <= 0) return;

            // Si consumano solo le righe complete: l'ultima potrebbe essere ancora in scrittura.
            var lastNewline = Array.LastIndexOf(buffer, (byte)'\n', read - 1);
            if (lastNewline < 0) return;

            _offset += lastNewline + 1;

            var text = Encoding.UTF8.GetString(buffer, 0, lastNewline + 1);
            foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                if (!string.IsNullOrWhiteSpace(line)) ProcessJournalLine(line);
            }
        }
        catch (IOException)
        {
            // File momentaneamente bloccato: si riprova al giro dopo.
        }
    }

    private void ProcessJournalLine(string line)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (!root.TryGetProperty("event", out var evt)) return;

            switch (evt.GetString())
            {
                // ── Sessione ──────────────────────────────────────
                case "LoadGame":
                    {
                        var commander = Str(root, "Commander");
                        var ship = NormalizeShip(Str(root, "Ship"));
                        var shipName = Str(root, "ShipName");
                        var shipIdent = Str(root, "ShipIdent");
                        Update(s =>
                        {
                            s.GameRunning = true;
                            if (commander != null) s.Commander = commander;
                            if (ship.Length > 0) s.ShipType = ship;
                            if (shipName != null) s.ShipName = shipName;
                            if (shipIdent != null) s.ShipIdent = shipIdent;
                            if (root.TryGetProperty("Credits", out var cr) && cr.TryGetInt64(out var credits))
                                s.Credits = credits;
                        });
                        _logger.Information("LoadGame -> {Commander} ({Ship})", commander, ship);
                        break;
                    }

                case "Shutdown":
                    // Status.json resta con gli ultimi valori: a gioco chiuso azzeriamo noi.
                    Update(s => s.ResetSession());
                    _lastLive = default;
                    _underAttackUntil = DateTime.MinValue;
                    _escapedUntil = DateTime.MinValue;
                    _logger.Information("Shutdown -> session state cleared");
                    break;

                // ── Posizione ─────────────────────────────────────
                case "FSDJump":
                case "CarrierJump":
                    {
                        var system = Str(root, "StarSystem");
                        var station = root.TryGetProperty("Docked", out var docked) &&
                                      docked.ValueKind == JsonValueKind.True
                            ? Str(root, "StationName") ?? ""
                            : "";
                        Update(s =>
                        {
                            if (!string.IsNullOrEmpty(system)) s.System = system;
                            s.Station = station;
                            s.Interdicted = false;
                            ApplyStarPos(root, s);
                        });
                        break;
                    }

                case "Location":
                    {
                        var system = Str(root, "StarSystem");
                        var station = Str(root, "StationName") ?? "";
                        Update(s =>
                        {
                            if (!string.IsNullOrEmpty(system)) s.System = system;
                            s.Station = station;
                            ApplyStarPos(root, s);
                        });
                        break;
                    }

                case "Docked":
                    {
                        var station = Str(root, "StationName");
                        if (station != null) Update(s => { s.Station = station; s.Interdicted = false; });
                        break;
                    }

                case "Undocked":
                    Update(s => s.Station = "");
                    break;

                // ── Nave ──────────────────────────────────────────
                case "Loadout":
                    {
                        var ship = NormalizeShip(Str(root, "Ship"));
                        var name = Str(root, "ShipName");
                        var ident = Str(root, "ShipIdent");
                        Update(s =>
                        {
                            if (ship.Length > 0) s.ShipType = ship;
                            if (name != null) s.ShipName = name;
                            if (ident != null) s.ShipIdent = ident;
                            if (root.TryGetProperty("FuelCapacity", out var fc) &&
                                fc.ValueKind == JsonValueKind.Object &&
                                fc.TryGetProperty("Main", out var main) && main.TryGetDouble(out var cap))
                                s.FuelCapacity = cap;
                            if (root.TryGetProperty("CargoCapacity", out var cc) && cc.TryGetDouble(out var cargoCap))
                                s.CargoCapacity = cargoCap;
                            if (root.TryGetProperty("MaxJumpRange", out var mjr) && mjr.TryGetDouble(out var jump))
                                s.MaxJumpRange = jump;
                            if (root.TryGetProperty("HullHealth", out var hh) && hh.TryGetDouble(out var hull))
                                s.HullHealth = hull;
                            if (root.TryGetProperty("Rebuy", out var rb) && rb.TryGetInt64(out var rebuy))
                                s.RebuyCost = rebuy;
                            if (root.TryGetProperty("Modules", out var mods) && mods.ValueKind == JsonValueKind.Array)
                                s.ModuleCount = mods.GetArrayLength();
                        });
                        break;
                    }

                case "SetUserShipName":
                    {
                        var name = Str(root, "UserShipName");
                        var ident = Str(root, "UserShipId");
                        Update(s =>
                        {
                            if (name != null) s.ShipName = name;
                            if (ident != null) s.ShipIdent = ident;
                        });
                        break;
                    }

                // ── Gradi ─────────────────────────────────────────
                case "Rank":
                case "Promotion":   // Promotion contiene solo il grado appena cambiato: gli altri restano com'erano
                    Update(s =>
                    {
                        s.RankCombat = Int(root, "Combat", s.RankCombat);
                        s.RankTrade = Int(root, "Trade", s.RankTrade);
                        s.RankExplore = Int(root, "Explore", s.RankExplore);
                        s.RankEmpire = Int(root, "Empire", s.RankEmpire);
                        s.RankFederation = Int(root, "Federation", s.RankFederation);
                        s.RankCqc = Int(root, "CQC", s.RankCqc);
                    });
                    break;

                case "Progress":
                    Update(s =>
                    {
                        s.ProgressCombat = Int(root, "Combat", s.ProgressCombat);
                        s.ProgressTrade = Int(root, "Trade", s.ProgressTrade);
                        s.ProgressExplore = Int(root, "Explore", s.ProgressExplore);
                        s.ProgressEmpire = Int(root, "Empire", s.ProgressEmpire);
                        s.ProgressFederation = Int(root, "Federation", s.ProgressFederation);
                        s.ProgressCqc = Int(root, "CQC", s.ProgressCqc);
                    });
                    break;

                // ── Combattimento ─────────────────────────────────
                case "UnderAttack":
                    {
                        // Solo se colpiscono noi, e solo se l'evento è recente: rileggendo un journal
                        // vecchio non deve risultare "sotto attacco" per dieci secondi.
                        var target = Str(root, "Target");
                        if ((target == null || target == "You") && EventTime(root) is { } at && IsRecent(at))
                        {
                            _underAttackUntil = at + PulseDuration;
                            Update(s => s.UnderAttack = true);
                        }
                        break;
                    }

                case "Interdicted":
                    Update(s => { s.Interdicted = true; s.EscapedInterdiction = false; });
                    break;

                case "EscapeInterdiction":
                    {
                        Update(s => s.Interdicted = false);
                        if (EventTime(root) is { } at && IsRecent(at))
                        {
                            _escapedUntil = at + PulseDuration;
                            Update(s => s.EscapedInterdiction = true);
                        }
                        break;
                    }

                case "SupercruiseEntry":
                case "SupercruiseExit":
                    Update(s => s.Interdicted = false);
                    break;

                case "Died":
                    Update(s => { s.Interdicted = false; s.UnderAttack = false; });
                    break;

                case "Bounty":
                    {
                        long reward = 0;
                        if (root.TryGetProperty("TotalReward", out var total) && total.TryGetInt64(out var t))
                            reward = t;
                        else if (root.TryGetProperty("Reward", out var r) && r.TryGetInt64(out var single))
                            reward = single;
                        if (reward > 0) Update(s => s.LastBounty = reward);
                        break;
                    }

                case "HullDamage":
                    if (root.TryGetProperty("Health", out var health) && health.TryGetDouble(out var h))
                        Update(s => { s.HullDamage = h; s.HullHealth = h; });
                    break;

                // ── Missioni ──────────────────────────────────────
                case "Missions":
                    // All'avvio il gioco elenca le missioni attive: è l'unico modo di avere il conteggio giusto.
                    if (root.TryGetProperty("Active", out var active) && active.ValueKind == JsonValueKind.Array)
                    {
                        var count = active.GetArrayLength();
                        Update(s => s.MissionCount = count);
                    }
                    break;

                case "MissionAccepted":
                    {
                        var name = Str(root, "LocalisedName") ?? Str(root, "Name");
                        Update(s =>
                        {
                            s.MissionCount++;
                            if (!string.IsNullOrEmpty(name)) s.LastMissionName = name;
                        });
                        break;
                    }

                case "MissionCompleted":
                    {
                        long reward = 0;
                        if (root.TryGetProperty("Reward", out var rw) && rw.TryGetInt64(out var rv)) reward = rv;
                        Update(s =>
                        {
                            if (s.MissionCount > 0) s.MissionCount--;
                            if (reward > 0) s.LastMissionReward = reward;
                        });
                        break;
                    }

                case "MissionAbandoned":
                case "MissionFailed":
                    Update(s => { if (s.MissionCount > 0) s.MissionCount--; });
                    break;

                // ── Esplorazione ──────────────────────────────────
                case "Scan":
                    {
                        var body = Str(root, "BodyName");
                        var type = Str(root, "StarType") ?? Str(root, "PlanetClass");
                        if (!string.IsNullOrEmpty(body))
                            Update(s =>
                            {
                                s.LastScanBody = body;
                                s.LastScanType = type ?? "";
                            });
                        break;
                    }

                case "MaterialCollected":
                    {
                        var material = Str(root, "Name");
                        if (!string.IsNullOrEmpty(material)) Update(s => s.LastMaterial = material);
                        break;
                    }

                case "FSSDiscoveryScan":
                    if (root.TryGetProperty("BodyCount", out var bodies) && bodies.TryGetInt32(out var bodyCount))
                        Update(s => s.FssBodies = bodyCount);
                    break;

                // ── Mercato ───────────────────────────────────────
                case "MarketSell":
                    if (root.TryGetProperty("TotalSale", out var sale) && sale.TryGetInt64(out var sold))
                        Update(s => s.LastMarketProfit = sold);
                    break;
            }
        }
        catch (JsonException)
        {
            _logger.Debug("Invalid journal line: {Line}", line);
        }
        catch (Exception ex)
        {
            _logger.Debug(ex, "Error processing journal line");
        }
    }

    private static void ApplyStarPos(JsonElement root, EliteStatusModel s)
    {
        if (root.TryGetProperty("StarPos", out var pos) &&
            pos.ValueKind == JsonValueKind.Array && pos.GetArrayLength() >= 3)
        {
            s.StarPosX = pos[0].GetDouble();
            s.StarPosY = pos[1].GetDouble();
            s.StarPosZ = pos[2].GetDouble();
        }
    }

    // ─────────────────────────────────────────────────────────────
    // Status.json
    // ─────────────────────────────────────────────────────────────

    // Valori "vivi" di Status.json, arrotondati: due letture uguali non devono generare un cambio.
    private readonly record struct Live(
        uint Flags, uint Flags2,
        double FuelMain, double FuelReservoir, double Cargo, long Balance,
        string Legal, string Body,
        int Sys, int Eng, int Wep,
        double Lat, double Lon, double Alt, int Heading);

    private void ReadStatusFile()
    {
        // Status.json resta con gli ultimi valori anche a gioco chiuso: finché il journal non dice
        // che una partita è in corso (LoadGame), non lo si applica.
        bool running;
        lock (_stateLock) { running = _status.GameRunning; }
        if (!running || _journalDirectory == null) return;

        var path = Path.Combine(_journalDirectory, "Status.json");
        if (!File.Exists(path)) return;

        StatusJson? json;
        try
        {
            var text = ReadFileWithRetry(path);
            if (string.IsNullOrWhiteSpace(text)) return;
            json = JsonSerializer.Deserialize<StatusJson>(text, JsonOptions);
        }
        catch (JsonException)
        {
            return;   // il gioco lo sta riscrivendo: si riprova al giro dopo
        }
        catch (IOException)
        {
            return;
        }

        if (json == null) return;

        var pips = json.Pips is { Length: >= 3 } p ? p : null;
        var live = new Live(
            json.Flags, json.Flags2 ?? 0,
            Math.Round(json.Fuel?.FuelMain ?? 0, 1), Math.Round(json.Fuel?.FuelReservoir ?? 0, 2),
            Math.Round(json.Cargo ?? 0, 1), json.Balance ?? 0,
            json.LegalState ?? "Unknown", json.BodyName ?? "",
            pips?[0] ?? _lastLive.Sys, pips?[1] ?? _lastLive.Eng, pips?[2] ?? _lastLive.Wep,
            Math.Round(json.Latitude ?? 0, 4), Math.Round(json.Longitude ?? 0, 4),
            Math.Round(json.Altitude ?? 0, 1), json.Heading ?? 0);

        if (live == _lastLive) return;
        _lastLive = live;

        Update(s =>
        {
            s.Flags = live.Flags;
            s.Flags2 = live.Flags2;
            s.FuelMain = live.FuelMain;
            s.FuelReservoir = live.FuelReservoir;
            s.CargoTons = live.Cargo;
            s.Balance = live.Balance;
            s.LegalState = live.Legal;
            s.Body = live.Body;
            s.PipsSys = live.Sys;
            s.PipsEng = live.Eng;
            s.PipsWep = live.Wep;
            s.Latitude = live.Lat;
            s.Longitude = live.Lon;
            s.Altitude = live.Alt;
            s.Heading = live.Heading;
        });
    }

    private void ExpirePulses()
    {
        var now = DateTime.UtcNow;

        bool underAttack, escaped;
        lock (_stateLock)
        {
            underAttack = _status.UnderAttack;
            escaped = _status.EscapedInterdiction;
        }

        if (underAttack && now >= _underAttackUntil) Update(s => s.UnderAttack = false);
        if (escaped && now >= _escapedUntil) Update(s => s.EscapedInterdiction = false);
    }

    // ─────────────────────────────────────────────────────────────
    // Utility
    // ─────────────────────────────────────────────────────────────

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    private static string? Str(JsonElement root, string name) =>
        root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static int Int(JsonElement root, string name, int fallback) =>
        root.TryGetProperty(name, out var v) && v.TryGetInt32(out var n) ? n : fallback;

    private static DateTime? EventTime(JsonElement root) =>
        root.TryGetProperty("timestamp", out var t) && t.TryGetDateTime(out var dt)
            ? dt.ToUniversalTime()
            : null;

    private static bool IsRecent(DateTime eventTimeUtc) => DateTime.UtcNow - eventTimeUtc < PulseDuration;

    // LoadGame riporta "Anaconda", Loadout "anaconda": si uniforma per non far ballare le maiuscole.
    private static string NormalizeShip(string? ship) =>
        string.IsNullOrEmpty(ship) ? "" : char.ToUpperInvariant(ship[0]) + ship[1..];

    private static string ReadFileWithRetry(string path, int attempts = 4)
    {
        for (var i = 0; ; i++)
        {
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(fs);
                return reader.ReadToEnd();
            }
            catch (IOException) when (i < attempts - 1)
            {
                Thread.Sleep(30);
            }
        }
    }

    private sealed class StatusJson
    {
        public uint Flags { get; set; }
        public uint? Flags2 { get; set; }
        public FuelJson? Fuel { get; set; }
        public string? LegalState { get; set; }
        public string? BodyName { get; set; }
        public long? Balance { get; set; }
        public double? Cargo { get; set; }
        public int[]? Pips { get; set; }
        public double? Latitude { get; set; }
        public double? Longitude { get; set; }
        public double? Altitude { get; set; }
        public int? Heading { get; set; }
    }

    private sealed class FuelJson
    {
        public double FuelMain { get; set; }
        public double FuelReservoir { get; set; }
    }
}
