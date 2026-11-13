using System.Collections.Concurrent;
using System.Globalization;
using System.Threading.Channels;
using MacroDeck.Localization;
using MacroDeck.Sdk;
using MacroDeck.Sdk.Actions;
using MacroDeck.Sdk.Variables;
using Serilog;

namespace EliteDangerousPlugin;

public sealed class PluginIntegration : IPluginIntegration, IDisposable
{
    private readonly ILogger _logger;
    private readonly EliteJournalWatcher _watcher;
    private readonly ConcurrentDictionary<string, Guid> _variableIds = new();
    private readonly ConcurrentDictionary<string, VariableType> _variableTypes = new();
    private readonly ConcurrentDictionary<string, bool> _textOnly = new();
    private readonly CancellationTokenSource _cts = new();

    private readonly Channel<(string Name, object? Value)> _writes =
        Channel.CreateUnbounded<(string, object?)>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false
        });

    private readonly Task _writerTask;
    private IIntegrationContext? _context;
    private bool _disposed;

    private static readonly TimeSpan WriteDelay = TimeSpan.FromMilliseconds(80);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(500);
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public PluginIntegration(ILogger logger)
    {
        _logger = logger.ForContext<PluginIntegration>();
        _watcher = new EliteJournalWatcher(logger);

        // ─── Posizione ───────────────────────────────────────────
        _watcher.SystemChanged += (_, v) => Enqueue("ed_pos_system", v);
        _watcher.StationChanged += (_, v) => Enqueue("ed_pos_station", v);
        _watcher.BodyNameChanged += (_, v) => Enqueue("ed_pos_body", v);
        _watcher.PositionChanged += (_, p) =>
        {
            Enqueue("ed_pos_latitude", p.Lat);
            Enqueue("ed_pos_longitude", p.Lon);
            Enqueue("ed_pos_altitude", p.Alt);
            Enqueue("ed_pos_heading", p.Head);
        };
        _watcher.StarPosChanged += (_, p) =>
        {
            Enqueue("ed_pos_starpos_x", p.X);
            Enqueue("ed_pos_starpos_y", p.Y);
            Enqueue("ed_pos_starpos_z", p.Z);
        };

        // ─── Nave ────────────────────────────────────────────────
        _watcher.CommanderChanged += (_, e) =>
        {
            Enqueue("ed_commander_name", e.Commander);
            Enqueue("ed_ship_type", e.Ship);
        };
        _watcher.ShipChanged += (_, e) =>
        {
            Enqueue("ed_ship_type", e.Ship);
            Enqueue("ed_ship_name", e.Name);
            Enqueue("ed_ship_ident", e.Ident);
        };

        // ─── Stato (Flags) ───────────────────────────────────────
        _watcher.DockedChanged += (_, v) => Enqueue("ed_status_docked", v);
        _watcher.LandedChanged += (_, v) => Enqueue("ed_status_landed", v);
        _watcher.LandingGearChanged += (_, v) => Enqueue("ed_status_gear_down", v);
        _watcher.ShieldsChanged += (_, v) => Enqueue("ed_status_shields", v);
        _watcher.SupercruiseChanged += (_, v) => Enqueue("ed_status_supercruise", v);
        _watcher.FlightAssistChanged += (_, v) => Enqueue("ed_status_fa_off", v);
        _watcher.HardpointsChanged += (_, v) => Enqueue("ed_status_hardpoints", v);
        _watcher.InWingChanged += (_, v) => Enqueue("ed_status_wing", v);
        _watcher.LightsOnChanged += (_, v) => Enqueue("ed_status_lights", v);
        _watcher.CargoScoopChanged += (_, v) => Enqueue("ed_status_cargo_scoop", v);
        _watcher.SilentRunningChanged += (_, v) => Enqueue("ed_status_silent", v);
        _watcher.ScoopingFuelChanged += (_, v) => Enqueue("ed_status_scooping", v);
        _watcher.FsdMassLockedChanged += (_, v) => Enqueue("ed_status_fsd_masslock", v);
        _watcher.FsdChargingChanged += (_, v) => Enqueue("ed_status_fsd_charging", v);
        _watcher.FsdCooldownChanged += (_, v) => Enqueue("ed_status_fsd_cooldown", v);
        _watcher.LowFuelChanged += (_, v) => Enqueue("ed_status_low_fuel", v);
        _watcher.OverheatingChanged += (_, v) => Enqueue("ed_status_overheat", v);
        _watcher.InDangerChanged += (_, v) => Enqueue("ed_status_danger", v);
        _watcher.BeingInterdictedChanged += (_, v) => Enqueue("ed_status_interdicted", v);
        _watcher.InMainShipChanged += (_, v) => Enqueue("ed_status_main_ship", v);
        _watcher.InFighterChanged += (_, v) => Enqueue("ed_status_fighter", v);
        _watcher.InSrvChanged += (_, v) => Enqueue("ed_status_srv", v);

        // ─── Flags2 (Odyssey) ────────────────────────────────────
        _watcher.OnFootChanged += (_, v) => Enqueue("ed_status_on_foot", v);
        _watcher.InTaxiChanged += (_, v) => Enqueue("ed_status_in_taxi", v);
        _watcher.InMulticrewChanged += (_, v) => Enqueue("ed_status_multicrew", v);
        _watcher.LowOxygenChanged += (_, v) => Enqueue("ed_status_low_oxygen", v);
        _watcher.LowHealthChanged += (_, v) => Enqueue("ed_status_low_health", v);

        // ─── Carburante ──────────────────────────────────────────
        _watcher.FuelChanged += (_, f) =>
        {
            Enqueue("ed_fuel_main", f.Main);
            Enqueue("ed_fuel_reservoir", f.Reservoir);
            Enqueue("ed_fuel_total", f.Main + f.Reservoir);
            if (f.Capacity > 0.01)
                Enqueue("ed_fuel_percent", (f.Main + f.Reservoir) / f.Capacity * 100);
            Enqueue("ed_fuel_capacity", f.Capacity);
        };

        // ─── Carico ──────────────────────────────────────────────
        _watcher.CargoChanged += (_, c) =>
        {
            Enqueue("ed_cargo_tons", c.Tons);
            if (c.Capacity > 0.01)
                Enqueue("ed_cargo_percent", c.Tons / c.Capacity * 100);
            Enqueue("ed_cargo_capacity", c.Capacity);
        };

        // ─── Pips ────────────────────────────────────────────────
        _watcher.PipsChanged += (_, p) =>
        {
            Enqueue("ed_pips_sys", p.Sys);
            Enqueue("ed_pips_eng", p.Eng);
            Enqueue("ed_pips_wep", p.Wep);
        };

        // ─── Gradi e progressi ───────────────────────────────────
        _watcher.RankChanged += (_, r) =>
        {
            Enqueue("ed_rank_combat", r.Combat);
            Enqueue("ed_rank_trade", r.Trade);
            Enqueue("ed_rank_explore", r.Explore);
            Enqueue("ed_rank_empire", r.Empire);
            Enqueue("ed_rank_federation", r.Federation);
            Enqueue("ed_rank_cqc", r.Cqc);
        };
        _watcher.ProgressChanged += (_, p) =>
        {
            Enqueue("ed_progress_combat", p.Combat);
            Enqueue("ed_progress_trade", p.Trade);
            Enqueue("ed_progress_explore", p.Explore);
            Enqueue("ed_progress_empire", p.Empire);
            Enqueue("ed_progress_federation", p.Federation);
            Enqueue("ed_progress_cqc", p.Cqc);
        };

        // ─── Combattimento ───────────────────────────────────────
        _watcher.UnderAttackChanged += (_, v) => Enqueue("ed_combat_under_attack", v);
        _watcher.InterdictedChanged += (_, v) => Enqueue("ed_combat_interdicted", v);
        _watcher.EscapedInterdictionChanged += (_, v) => Enqueue("ed_combat_escaped", v);
        _watcher.BountyChanged += (_, v) => Enqueue("ed_combat_last_bounty", v);
        _watcher.HullDamageChanged += (_, v) => Enqueue("ed_combat_hull_damage", v);

        // ─── Missioni ────────────────────────────────────────────
        _watcher.MissionCountChanged += (_, v) => Enqueue("ed_mission_count", v);
        _watcher.MissionNameChanged += (_, v) => Enqueue("ed_mission_last_name", v);
        _watcher.MissionRewardChanged += (_, v) => Enqueue("ed_mission_last_reward", v);

        // ─── Esplorazione ────────────────────────────────────────
        _watcher.ScanBodyChanged += (_, v) => Enqueue("ed_explore_last_scan", v);
        _watcher.ScanTypeChanged += (_, v) => Enqueue("ed_explore_last_scan_type", v);
        _watcher.MaterialChanged += (_, v) => Enqueue("ed_explore_last_material", v);
        _watcher.FssBodiesChanged += (_, v) => Enqueue("ed_explore_fss_bodies", v);

        // ─── Mercato ─────────────────────────────────────────────
        _watcher.MarketProfitChanged += (_, v) => Enqueue("ed_market_last_profit", v);

        // ─── Comandante ──────────────────────────────────────────
        _watcher.LegalStateChanged += (_, v) => Enqueue("ed_legal_state", v);
        _watcher.BalanceChanged += (_, v) => Enqueue("ed_balance", v);

        Actions = [new ResyncAction(this)];
        _writerTask = Task.Run(() => WriterLoopAsync(_cts.Token));
    }

    public IReadOnlyList<IActionDefinition> Actions { get; }

    // ─────────────────────────────────────────────────────────────
    // IPluginIntegration
    // ─────────────────────────────────────────────────────────────

    public async Task InitializeAsync(IIntegrationContext context)
    {
        _context = context;
        _logger.Information("Starting Elite Dangerous watcher...");

        await EnsureVariablesAsync(context);
        _watcher.Start();
        await PushAllAsync();
    }

    public async Task ShutdownAsync() => await DisposeAsync();

    public void Dispose() => _ = DisposeAsync();

    private async Task DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;

        _writes.Writer.TryComplete();
        _cts.Cancel();

        try { await _writerTask; } catch { }

        _watcher.Dispose();
        _cts.Dispose();
    }

    // ─────────────────────────────────────────────────────────────
    // Azione
    // ─────────────────────────────────────────────────────────────

    public async Task ResyncAsync()
    {
        _logger.Information("Manual resync requested");
        await PushAllAsync();
    }

    private sealed class ResyncAction : IActionDefinition
    {
        private readonly PluginIntegration _owner;
        public ResyncAction(PluginIntegration owner) => _owner = owner;

        public string Id => "resync-variables";
        public LocalizedText Name => Strings.Actions.Resync.Name();
        public LocalizedText Description => Strings.Actions.Resync.Description();
        public IReadOnlyList<ActionParameter> Parameters => [];
        public MacroDeckPlatform Platforms => MacroDeckPlatform.All;
        public IActionExecutor CreateExecutor() => new Executor(_owner);

        private sealed class Executor : IActionExecutor
        {
            private readonly PluginIntegration _owner;
            public Executor(PluginIntegration owner) => _owner = owner;

            public Task<ActionResult> ExecuteAsync(ActionExecutionContext context)
            {
                _ = _owner.ResyncAsync();
                return ActionResult.SucceededTask;
            }
        }
    }

    // ─────────────────────────────────────────────────────────────
    // Definizioni variabili con tipi corretti
    // ─────────────────────────────────────────────────────────────

    private static readonly (string Name, VariableType Type)[] Definitions =
    [
        // ─── Posizione ───
        ("ed_pos_system",           VariableType.Text),
        ("ed_pos_station",          VariableType.Text),
        ("ed_pos_body",             VariableType.Text),
        ("ed_pos_latitude",         VariableType.Numeric),
        ("ed_pos_longitude",        VariableType.Numeric),
        ("ed_pos_altitude",         VariableType.Numeric),
        ("ed_pos_heading",          VariableType.Numeric),
        ("ed_pos_starpos_x",        VariableType.Numeric),
        ("ed_pos_starpos_y",        VariableType.Numeric),
        ("ed_pos_starpos_z",        VariableType.Numeric),
        // ─── Nave ───
        ("ed_ship_type",            VariableType.Text),
        ("ed_ship_name",            VariableType.Text),
        ("ed_ship_ident",           VariableType.Text),
        ("ed_ship_hull_health",     VariableType.Numeric),
        ("ed_ship_max_jump_range",  VariableType.Numeric),
        ("ed_ship_rebuy_cost",      VariableType.Numeric),
        ("ed_ship_module_count",    VariableType.Numeric),
        // ─── Stato (boolean) ───
        ("ed_status_docked",        VariableType.Boolean),
        ("ed_status_landed",        VariableType.Boolean),
        ("ed_status_gear_down",     VariableType.Boolean),
        ("ed_status_shields",       VariableType.Boolean),
        ("ed_status_supercruise",   VariableType.Boolean),
        ("ed_status_fa_off",        VariableType.Boolean),
        ("ed_status_hardpoints",    VariableType.Boolean),
        ("ed_status_wing",          VariableType.Boolean),
        ("ed_status_lights",        VariableType.Boolean),
        ("ed_status_cargo_scoop",   VariableType.Boolean),
        ("ed_status_silent",        VariableType.Boolean),
        ("ed_status_scooping",      VariableType.Boolean),
        ("ed_status_fsd_masslock",  VariableType.Boolean),
        ("ed_status_fsd_charging",  VariableType.Boolean),
        ("ed_status_fsd_cooldown",  VariableType.Boolean),
        ("ed_status_low_fuel",      VariableType.Boolean),
        ("ed_status_overheat",      VariableType.Boolean),
        ("ed_status_danger",        VariableType.Boolean),
        ("ed_status_interdicted",   VariableType.Boolean),
        ("ed_status_main_ship",     VariableType.Boolean),
        ("ed_status_fighter",       VariableType.Boolean),
        ("ed_status_srv",           VariableType.Boolean),
        ("ed_status_on_foot",       VariableType.Boolean),
        ("ed_status_in_taxi",       VariableType.Boolean),
        ("ed_status_multicrew",     VariableType.Boolean),
        ("ed_status_low_oxygen",    VariableType.Boolean),
        ("ed_status_low_health",    VariableType.Boolean),
        // ─── Carburante ───
        ("ed_fuel_main",            VariableType.Numeric),
        ("ed_fuel_reservoir",       VariableType.Numeric),
        ("ed_fuel_total",           VariableType.Numeric),
        ("ed_fuel_percent",         VariableType.Numeric),
        ("ed_fuel_capacity",        VariableType.Numeric),
        // ─── Carico ───
        ("ed_cargo_tons",           VariableType.Numeric),
        ("ed_cargo_percent",        VariableType.Numeric),
        ("ed_cargo_capacity",       VariableType.Numeric),
        // ─── Pips ───
        ("ed_pips_sys",             VariableType.Numeric),
        ("ed_pips_eng",             VariableType.Numeric),
        ("ed_pips_wep",             VariableType.Numeric),
        // ─── Gradi ───
        ("ed_rank_combat",          VariableType.Numeric),
        ("ed_rank_trade",           VariableType.Numeric),
        ("ed_rank_explore",         VariableType.Numeric),
        ("ed_rank_empire",          VariableType.Numeric),
        ("ed_rank_federation",      VariableType.Numeric),
        ("ed_rank_cqc",             VariableType.Numeric),
        ("ed_progress_combat",      VariableType.Numeric),
        ("ed_progress_trade",       VariableType.Numeric),
        ("ed_progress_explore",     VariableType.Numeric),
        ("ed_progress_empire",      VariableType.Numeric),
        ("ed_progress_federation",  VariableType.Numeric),
        ("ed_progress_cqc",         VariableType.Numeric),
        // ─── Combattimento ───
        ("ed_combat_under_attack",  VariableType.Boolean),
        ("ed_combat_interdicted",   VariableType.Boolean),
        ("ed_combat_escaped",       VariableType.Boolean),
        ("ed_combat_last_bounty",   VariableType.Numeric),
        ("ed_combat_hull_damage",   VariableType.Numeric),
        // ─── Missioni ───
        ("ed_mission_count",        VariableType.Numeric),
        ("ed_mission_last_name",    VariableType.Text),
        ("ed_mission_last_reward",  VariableType.Numeric),
        // ─── Esplorazione ───
        ("ed_explore_last_scan",    VariableType.Text),
        ("ed_explore_last_scan_type", VariableType.Text),
        ("ed_explore_last_material", VariableType.Text),
        ("ed_explore_fss_bodies",   VariableType.Numeric),
        // ─── Mercato ───
        ("ed_market_last_profit",   VariableType.Numeric),
        // ─── Comandante ───
        ("ed_commander_name",       VariableType.Text),
        ("ed_commander_credits",    VariableType.Numeric),
        ("ed_legal_state",          VariableType.Text),
        ("ed_balance",              VariableType.Numeric),
    ];

    private async Task EnsureVariablesAsync(IIntegrationContext context)
    {
        // FASE 1 (cancellazione) RIMOSSA — le variabili esistono già con il tipo corretto.
        // Se in futuro devi ricrearle, riattiva temporaneamente il blocco seguente:

        // foreach (var (name, _) in Definitions)
        // {
        //     try
        //     {
        //         var existing = await context.Variables.GetByNameAsync(name);
        //         if (existing is not null)
        //         {
        //             await context.Variables.DeleteAsync(existing.Id);
        //             _logger.Information("Deleted old variable: {Name}", name);
        //         }
        //         await Task.Delay(80);
        //     }
        //     catch (Exception ex)
        //     {
        //         _logger.Warning(ex, "Error deleting {Name}", name);
        //     }
        // }

        foreach (var (name, type) in Definitions)
        {
            _variableTypes[name] = type;
            for (int attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    var existing = await context.Variables.GetByNameAsync(name);
                    if (existing is null)
                    {
                        var created = await context.Variables.CreateAsync(name, type);
                        _variableIds[name] = created.Id;
                        _logger.Information("Variable created: {Name} ({Type})", name, type);
                    }
                    else
                    {
                        _variableIds[name] = existing.Id;
                    }
                    await Task.Delay(80);
                    break;
                }
                catch (Exception ex) when (ex.Message.Contains("too quickly") && attempt < 2)
                {
                    await Task.Delay(RetryDelay);
                }
                catch (Exception ex)
                {
                    _logger.Error(ex, "Error creating {Name}", name);
                    await Task.Delay(80);
                    break;
                }
            }
        }
        _logger.Information("Initialized {Count} variables", _variableIds.Count);
    }

    // ─────────────────────────────────────────────────────────────
    // Coda di scrittura
    // ─────────────────────────────────────────────────────────────

    private void Enqueue(string name, object? value)
    {
        if (_disposed) return;
        _writes.Writer.TryWrite((name, value));
    }

    private async Task WriterLoopAsync(CancellationToken ct)
    {
        var pending = new Dictionary<string, object?>();
        try
        {
            while (await _writes.Reader.WaitToReadAsync(ct))
            {
                while (_writes.Reader.TryRead(out var w))
                    pending[w.Name] = w.Value;

                foreach (var (name, value) in pending)
                    await WriteWithRetryAsync(name, value, ct);

                pending.Clear();
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _logger.Error(ex, "Writer loop crashed");
        }
    }

    private async Task WriteWithRetryAsync(string name, object? value, CancellationToken ct)
    {
        if (!_variableIds.TryGetValue(name, out var id)) return;

        // Se già marcata text-only, formatta subito come stringa
        if (_textOnly.TryGetValue(name, out var textOnly) && textOnly)
        {
            await SendValue(id, name, FormatAsText(value), ct);
            return;
        }

        // Prova il valore nativo (bool/double)
        if (value is bool || value is double || value is long || value is int)
        {
            var sent = await SendValue(id, name, value, ct);
            if (sent) return;

            // Fallback a stringa
            _logger.Warning("Numeric/Boolean rejected for {Name}, falling back to text", name);
            _textOnly[name] = true;
            await SendValue(id, name, FormatAsText(value), ct);
            return;
        }

        // Valore già stringa: invia direttamente
        await SendValue(id, name, value?.ToString() ?? "", ct);
    }

    private async Task<bool> SendValue(Guid id, string name, object? payload, CancellationToken ct)
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                await _context!.Variables.SetValueAsync(id, payload);
                await Task.Delay(WriteDelay, ct);
                return true;
            }
            catch (OperationCanceledException) { return true; }
            catch (Exception ex) when (ex.Message.Contains("too quickly") && attempt < 2)
            {
                await Task.Delay(RetryDelay, ct);
            }
            catch (Exception ex)
            {
                _logger.Debug(ex, "SetValue failed for {Name}", name);
                return false;
            }
        }
        return false;
    }

    private static string FormatAsText(object? value) => value switch
    {
        null => "",
        bool b => b ? "true" : "false",
        double d => d.ToString("G", Inv),
        long l => l.ToString(Inv),
        int i => i.ToString(Inv),
        _ => value.ToString() ?? ""
    };

    // ─────────────────────────────────────────────────────────────
    // Push iniziale
    // ─────────────────────────────────────────────────────────────

    private async Task PushAllAsync()
    {
        var ctx = _context;
        if (ctx == null) return;

        var s = _watcher.Status;
        var list = new List<(string Name, object? Value)>
        {
            ("ed_pos_system", s.System),
            ("ed_pos_station", s.Station),
            ("ed_pos_body", s.Body),
            ("ed_pos_latitude", s.Latitude),
            ("ed_pos_longitude", s.Longitude),
            ("ed_pos_altitude", s.Altitude),
            ("ed_pos_heading", s.Heading),
            ("ed_pos_starpos_x", s.StarPosX),
            ("ed_pos_starpos_y", s.StarPosY),
            ("ed_pos_starpos_z", s.StarPosZ),
            ("ed_ship_type", s.ShipType),
            ("ed_ship_name", s.ShipName),
            ("ed_ship_ident", s.ShipIdent),
            ("ed_ship_hull_health", s.HullHealth),
            ("ed_ship_max_jump_range", s.MaxJumpRange),
            ("ed_ship_rebuy_cost", s.RebuyCost),
            ("ed_ship_module_count", s.ModuleCount),
            ("ed_status_docked", s.IsDocked),
            ("ed_status_landed", s.IsLanded),
            ("ed_status_gear_down", s.LandingGearDown),
            ("ed_status_shields", s.ShieldsUp),
            ("ed_status_supercruise", s.Supercruise),
            ("ed_status_fa_off", s.FlightAssistOff),
            ("ed_status_hardpoints", s.HardpointsDeployed),
            ("ed_status_wing", s.InWing),
            ("ed_status_lights", s.LightsOn),
            ("ed_status_cargo_scoop", s.CargoScoopDeployed),
            ("ed_status_silent", s.SilentRunning),
            ("ed_status_scooping", s.ScoopingFuel),
            ("ed_status_fsd_masslock", s.FsdMassLocked),
            ("ed_status_fsd_charging", s.FsdCharging),
            ("ed_status_fsd_cooldown", s.FsdCooldown),
            ("ed_status_low_fuel", s.LowFuel),
            ("ed_status_overheat", s.Overheating),
            ("ed_status_danger", s.InDanger),
            ("ed_status_interdicted", s.BeingInterdicted),
            ("ed_status_main_ship", s.InMainShip),
            ("ed_status_fighter", s.InFighter),
            ("ed_status_srv", s.InSrv),
            ("ed_status_on_foot", s.OnFoot),
            ("ed_status_in_taxi", s.InTaxi),
            ("ed_status_multicrew", s.InMulticrew),
            ("ed_status_low_oxygen", s.LowOxygen),
            ("ed_status_low_health", s.LowHealth),
            ("ed_fuel_main", s.FuelMain),
            ("ed_fuel_reservoir", s.FuelReservoir),
            ("ed_fuel_total", s.TotalFuel),
            ("ed_fuel_percent", s.FuelPercent),
            ("ed_fuel_capacity", s.FuelCapacity),
            ("ed_cargo_tons", s.CargoTons),
            ("ed_cargo_percent", s.CargoPercent),
            ("ed_cargo_capacity", s.CargoCapacity),
            ("ed_pips_sys", s.PipsSys),
            ("ed_pips_eng", s.PipsEng),
            ("ed_pips_wep", s.PipsWep),
            ("ed_rank_combat", s.RankCombat),
            ("ed_rank_trade", s.RankTrade),
            ("ed_rank_explore", s.RankExplore),
            ("ed_rank_empire", s.RankEmpire),
            ("ed_rank_federation", s.RankFederation),
            ("ed_rank_cqc", s.RankCqc),
            ("ed_progress_combat", s.ProgressCombat),
            ("ed_progress_trade", s.ProgressTrade),
            ("ed_progress_explore", s.ProgressExplore),
            ("ed_progress_empire", s.ProgressEmpire),
            ("ed_progress_federation", s.ProgressFederation),
            ("ed_progress_cqc", s.ProgressCqc),
            ("ed_combat_under_attack", s.UnderAttack),
            ("ed_combat_interdicted", s.Interdicted),
            ("ed_combat_escaped", s.EscapedInterdiction),
            ("ed_combat_last_bounty", s.LastBounty),
            ("ed_combat_hull_damage", s.HullDamage),
            ("ed_mission_count", s.MissionCount),
            ("ed_mission_last_name", s.LastMissionName),
            ("ed_mission_last_reward", s.LastMissionReward),
            ("ed_explore_last_scan", s.LastScanBody),
            ("ed_explore_last_scan_type", s.LastScanType),
            ("ed_explore_last_material", s.LastMaterial),
            ("ed_explore_fss_bodies", s.FssBodies),
            ("ed_market_last_profit", s.LastMarketProfit),
            ("ed_commander_name", s.Commander),
            ("ed_commander_credits", s.Credits),
            ("ed_legal_state", s.LegalState),
            ("ed_balance", s.Balance),
        };

        foreach (var (name, value) in list)
        {
            if (!_variableIds.TryGetValue(name, out var id)) continue;
            await WriteWithRetryAsync(name, value, _cts.Token);
        }
    }
}