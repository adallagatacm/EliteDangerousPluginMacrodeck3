using MacroDeck.Sdk.Variables;

namespace EliteDangerousPlugin;

/// <summary>
/// Una variabile esposta a Macro Deck. La stessa tabella (<see cref="EliteVariables.All"/>) fornisce le
/// definizioni dichiarate all'host, i valori restituiti da ReadAsync e il confronto che decide cosa
/// ripubblicare: così nomi, tipi e valori non possono andare fuori sincrono.
/// </summary>
internal sealed class EliteVariable
{
    private readonly Func<EliteStatusModel, object> _get;
    private readonly TimeSpan _refreshInterval;
    private readonly Func<VariableDefinition, VariableDefinition>? _configure;

    public EliteVariable(
        string name,
        VariableType type,
        Func<EliteStatusModel, object> get,
        bool needsGame,
        TimeSpan refreshInterval,
        Func<VariableDefinition, VariableDefinition>? configure)
    {
        Name = name;
        Type = type;
        NeedsGame = needsGame;
        _get = get;
        _refreshInterval = refreshInterval;
        _configure = configure;

        // "ed_pos_system" -> "pos-system": l'id è ciò che l'host passa a ReadAsync e salva nei profili.
        Id = name["ed_".Length..].Replace('_', '-');
    }

    /// <summary>Nome che l'utente scrive nei template, per esempio ed_pos_system.</summary>
    public string Name { get; }

    /// <summary>Id locale stabile, per esempio pos-system.</summary>
    public string Id { get; }

    public VariableType Type { get; }

    /// <summary>
    /// True per i valori che hanno senso solo con una partita in corso (Status.json e simili):
    /// a gioco chiuso risultano non disponibili invece di mostrare zeri.
    /// </summary>
    public bool NeedsGame { get; }

    /// <summary>Valore (bool, double o string) oppure null se la variabile non è disponibile.</summary>
    public object? Evaluate(EliteStatusModel model, bool journalFound)
    {
        if (!journalFound) return null;
        if (NeedsGame && !model.GameRunning) return null;
        return _get(model);
    }

    public VariableDefinition ToDefinition()
    {
        var definition = VariableDefinition.Eager(Name, Type, refreshInterval: _refreshInterval)
            with { Id = Id };
        return _configure?.Invoke(definition) ?? definition;
    }

    public static VariableReading ToReading(object? value) => value switch
    {
        bool b => VariableReading.Of(b),
        double d => VariableReading.Of(d),
        string s => VariableReading.Of(s),
        _ => VariableReading.Unavailable,
    };
}

internal static class EliteVariables
{
    // Ogni variabile viene riletta dall'host a questi intervalli come rete di sicurezza; i cambiamenti
    // veri arrivano subito grazie alla richiesta di refresh mirata (vedi PluginIntegration).
    private static readonly TimeSpan Fast = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan Slow = TimeSpan.FromSeconds(10);

    public static IReadOnlyList<EliteVariable> All { get; } = Build();

    private static List<EliteVariable> Build() =>
    [
        // ─── Sessione ───
        Flag("ed_game_running", m => m.GameRunning, needsGame: false),

        // ─── Posizione ───
        Text("ed_pos_system", m => m.System),
        Text("ed_pos_station", m => m.Station),
        Text("ed_pos_body", m => m.Body, needsGame: true),
        Num("ed_pos_latitude", m => m.Latitude, decimals: 4, needsGame: true, configure: d => d with { Unit = "°" }),
        Num("ed_pos_longitude", m => m.Longitude, decimals: 4, needsGame: true, configure: d => d with { Unit = "°" }),
        Num("ed_pos_altitude", m => m.Altitude, decimals: 1, needsGame: true, configure: d => d with { Unit = "m" }),
        Num("ed_pos_heading", m => m.Heading, needsGame: true, configure: d => d with { Unit = "°" }),
        Num("ed_pos_starpos_x", m => m.StarPosX, decimals: 2),
        Num("ed_pos_starpos_y", m => m.StarPosY, decimals: 2),
        Num("ed_pos_starpos_z", m => m.StarPosZ, decimals: 2),

        // ─── Nave ───
        Text("ed_ship_type", m => m.ShipType, slow: true),
        Text("ed_ship_name", m => m.ShipName, slow: true),
        Text("ed_ship_ident", m => m.ShipIdent, slow: true),
        // Il journal dà una frazione 0-1: qui è già in percentuale.
        Num("ed_ship_hull_health", m => m.HullHealth * 100.0, decimals: 0, slow: true,
            configure: d => d with { Unit = "%", SemanticKind = VariableSemanticKinds.Percentage }),
        Num("ed_ship_max_jump_range", m => m.MaxJumpRange, decimals: 2, slow: true,
            configure: d => d with { Unit = "ly" }),
        Num("ed_ship_rebuy_cost", m => m.RebuyCost, slow: true),
        Num("ed_ship_module_count", m => m.ModuleCount, slow: true),

        // ─── Stato (Status.json) ───
        Flag("ed_status_docked", m => m.IsDocked),
        Flag("ed_status_landed", m => m.IsLanded),
        Flag("ed_status_gear_down", m => m.LandingGearDown),
        Flag("ed_status_shields", m => m.ShieldsUp),
        Flag("ed_status_supercruise", m => m.Supercruise),
        Flag("ed_status_fa_off", m => m.FlightAssistOff),
        Flag("ed_status_hardpoints", m => m.HardpointsDeployed),
        Flag("ed_status_wing", m => m.InWing),
        Flag("ed_status_lights", m => m.LightsOn),
        Flag("ed_status_cargo_scoop", m => m.CargoScoopDeployed),
        Flag("ed_status_silent", m => m.SilentRunning),
        Flag("ed_status_scooping", m => m.ScoopingFuel),
        Flag("ed_status_fsd_masslock", m => m.FsdMassLocked),
        Flag("ed_status_fsd_charging", m => m.FsdCharging),
        Flag("ed_status_fsd_cooldown", m => m.FsdCooldown),
        Flag("ed_status_low_fuel", m => m.LowFuel),
        Flag("ed_status_overheat", m => m.Overheating),
        Flag("ed_status_danger", m => m.InDanger),
        Flag("ed_status_interdicted", m => m.BeingInterdicted),
        Flag("ed_status_main_ship", m => m.InMainShip),
        Flag("ed_status_fighter", m => m.InFighter),
        Flag("ed_status_srv", m => m.InSrv),
        Flag("ed_status_on_foot", m => m.OnFoot),
        Flag("ed_status_in_taxi", m => m.InTaxi),
        Flag("ed_status_multicrew", m => m.InMulticrew),
        Flag("ed_status_low_oxygen", m => m.LowOxygen),
        Flag("ed_status_low_health", m => m.LowHealth),

        // ─── Carburante ───
        Num("ed_fuel_main", m => m.FuelMain, decimals: 1, needsGame: true, configure: d => d with { Unit = "t" }),
        Num("ed_fuel_reservoir", m => m.FuelReservoir, decimals: 2, needsGame: true, configure: d => d with { Unit = "t" }),
        Num("ed_fuel_total", m => m.TotalFuel, decimals: 1, needsGame: true, configure: d => d with { Unit = "t" }),
        Num("ed_fuel_percent", m => m.FuelPercent, decimals: 0, needsGame: true,
            configure: d => d with { Unit = "%", SemanticKind = VariableSemanticKinds.Percentage }),
        Num("ed_fuel_capacity", m => m.FuelCapacity, decimals: 1, slow: true, configure: d => d with { Unit = "t" }),

        // ─── Carico ───
        Num("ed_cargo_tons", m => m.CargoTons, decimals: 1, needsGame: true, configure: d => d with { Unit = "t" }),
        Num("ed_cargo_percent", m => m.CargoPercent, decimals: 0, needsGame: true,
            configure: d => d with { Unit = "%", SemanticKind = VariableSemanticKinds.Percentage }),
        Num("ed_cargo_capacity", m => m.CargoCapacity, decimals: 0, slow: true, configure: d => d with { Unit = "t" }),

        // ─── Pips (0-8 per sistema) ───
        Num("ed_pips_sys", m => m.PipsSys, needsGame: true),
        Num("ed_pips_eng", m => m.PipsEng, needsGame: true),
        Num("ed_pips_wep", m => m.PipsWep, needsGame: true),

        // ─── Gradi e progressi ───
        Num("ed_rank_combat", m => m.RankCombat, slow: true),
        Num("ed_rank_trade", m => m.RankTrade, slow: true),
        Num("ed_rank_explore", m => m.RankExplore, slow: true),
        Num("ed_rank_empire", m => m.RankEmpire, slow: true),
        Num("ed_rank_federation", m => m.RankFederation, slow: true),
        Num("ed_rank_cqc", m => m.RankCqc, slow: true),
        Num("ed_progress_combat", m => m.ProgressCombat, slow: true),
        Num("ed_progress_trade", m => m.ProgressTrade, slow: true),
        Num("ed_progress_explore", m => m.ProgressExplore, slow: true),
        Num("ed_progress_empire", m => m.ProgressEmpire, slow: true),
        Num("ed_progress_federation", m => m.ProgressFederation, slow: true),
        Num("ed_progress_cqc", m => m.ProgressCqc, slow: true),

        // ─── Combattimento ───
        Flag("ed_combat_under_attack", m => m.UnderAttack),
        Flag("ed_combat_interdicted", m => m.Interdicted),
        Flag("ed_combat_escaped", m => m.EscapedInterdiction),
        Num("ed_combat_last_bounty", m => m.LastBounty, slow: true),
        Num("ed_combat_hull_damage", m => m.HullDamage * 100.0, decimals: 0, slow: true,
            configure: d => d with { Unit = "%", SemanticKind = VariableSemanticKinds.Percentage }),

        // ─── Missioni ───
        Num("ed_mission_count", m => m.MissionCount, slow: true),
        Text("ed_mission_last_name", m => m.LastMissionName, slow: true),
        Num("ed_mission_last_reward", m => m.LastMissionReward, slow: true),

        // ─── Esplorazione ───
        Text("ed_explore_last_scan", m => m.LastScanBody, slow: true),
        Text("ed_explore_last_scan_type", m => m.LastScanType, slow: true),
        Text("ed_explore_last_material", m => m.LastMaterial, slow: true),
        Num("ed_explore_fss_bodies", m => m.FssBodies, slow: true),

        // ─── Mercato ───
        Num("ed_market_last_profit", m => m.LastMarketProfit, slow: true),

        // ─── Comandante ───
        Text("ed_commander_name", m => m.Commander, slow: true),
        Num("ed_commander_credits", m => m.Credits, slow: true),
        Text("ed_legal_state", m => m.LegalState, needsGame: true),
        Num("ed_balance", m => m.Balance, needsGame: true),
    ];

    // ─────────────────────────────────────────────────────────────
    // Costruttori di comodo
    // ─────────────────────────────────────────────────────────────

    private static EliteVariable Text(
        string name, Func<EliteStatusModel, string> get,
        bool needsGame = false, bool slow = false) =>
        new(name, VariableType.Text, m => get(m), needsGame, slow ? Slow : Fast, null);

    private static EliteVariable Num(
        string name, Func<EliteStatusModel, double> get,
        int? decimals = null, bool needsGame = false, bool slow = false,
        Func<VariableDefinition, VariableDefinition>? configure = null) =>
        new(name, VariableType.Numeric, m => get(m), needsGame, slow ? Slow : Fast,
            d =>
            {
                if (decimals is int places) d = d with { DecimalPlaces = places };
                return configure?.Invoke(d) ?? d;
            });

    // I flag di Status.json e gli impulsi di combattimento hanno senso solo con una partita in corso.
    private static EliteVariable Flag(
        string name, Func<EliteStatusModel, bool> get,
        bool needsGame = true, bool slow = false) =>
        new(name, VariableType.Boolean, m => get(m), needsGame, slow ? Slow : Fast, null);
}
