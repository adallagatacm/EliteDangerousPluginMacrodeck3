using System.Collections.Concurrent;
using System.Threading.Channels;
using MacroDeck.Localization;
using MacroDeck.Sdk;
using MacroDeck.Sdk.Actions;
using MacroDeck.Sdk.Variables;
using Serilog;

namespace EliteDangerousPlugin;

/// <summary>
/// Espone lo stato di Elite Dangerous come variabili di Macro Deck tramite <see cref="IVariableProvider"/>:
/// il plugin dichiara le variabili e risponde a ReadAsync dall'ultimo stato letto, senza scrivere nulla
/// verso l'host. Quando lo stato cambia chiede all'host di rileggere solo le variabili interessate.
/// </summary>
public sealed class PluginIntegration : IPluginIntegration, IVariableProvider, IDisposable
{
    // Segnaposto: "non ancora comunicato", diverso da qualunque valore reale (anche null).
    private static readonly object NotPublished = new();

    // Una raffica di cambiamenti (per esempio la posizione su un pianeta) diventa una sola richiesta.
    private static readonly TimeSpan RefreshBatchDelay = TimeSpan.FromMilliseconds(100);

    private readonly ILogger _logger;
    private readonly EliteJournalWatcher _watcher;
    private readonly Dictionary<string, EliteVariable> _byId;

    // Ultimo stato pubblicato e ultimi valori comunicati, per capire quali variabili sono cambiate.
    private readonly object _publishLock = new();
    private readonly object?[] _published;
    private volatile PublishedState _state = PublishedState.Empty;

    // Id delle variabili da far rileggere all'host e segnale per il ciclo che le invia.
    private readonly ConcurrentDictionary<string, byte> _dirtyIds = new();
    private readonly Channel<bool> _refreshSignal = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true });

    private readonly object _lifecycle = new();
    private CancellationTokenSource? _loopCts;
    private Task _loopTask = Task.CompletedTask;
    private volatile IIntegrationContext? _context;
    private volatile bool _disposed;

    public PluginIntegration(ILogger logger)
    {
        _logger = logger.ForContext<PluginIntegration>();

        _byId = EliteVariables.All.ToDictionary(v => v.Id, StringComparer.Ordinal);
        Variables = EliteVariables.All.Select(v => v.ToDefinition()).ToList();

        _published = new object?[EliteVariables.All.Count];
        Array.Fill(_published, NotPublished);

        _watcher = new EliteJournalWatcher(logger);
        _watcher.Changed += OnWatcherChanged;

        Actions = [new ResyncAction(this)];
    }

    public IReadOnlyList<IActionDefinition> Actions { get; }

    // ─────────────────────────────────────────────────────────────
    // IVariableProvider
    // ─────────────────────────────────────────────────────────────

    public IReadOnlyList<VariableDefinition> Variables { get; }

    // Risponde dalla memoria, senza attese: l'host la chiama per ogni variabile a ogni intervallo.
    public ValueTask<VariableReading> ReadAsync(string localId, CancellationToken cancellationToken = default)
    {
        if (!_byId.TryGetValue(localId, out var variable))
            return ValueTask.FromResult(VariableReading.Unavailable);

        var state = _state;
        return ValueTask.FromResult(
            EliteVariable.ToReading(variable.Evaluate(state.Model, state.JournalFound)));
    }

    // ─────────────────────────────────────────────────────────────
    // IPluginIntegration
    // ─────────────────────────────────────────────────────────────

    public Task InitializeAsync(IIntegrationContext context)
    {
        lock (_lifecycle)
        {
            if (_disposed) return Task.CompletedTask;

            _context = context;
            _loopCts?.Cancel();
            _loopCts = new CancellationTokenSource();
            var token = _loopCts.Token;
            _loopTask = Task.Run(() => RefreshLoopAsync(token));
        }

        _logger.Information("Starting Elite Dangerous watcher ({Count} variables)", Variables.Count);
        _watcher.Start();
        return Task.CompletedTask;
    }

    // L'host può fare Shutdown e poi di nuovo Initialize sulla stessa istanza (sessione persa e ripresa):
    // qui si ferma tutto, ma senza chiudere per sempre; la chiusura definitiva è in Dispose.
    public async Task ShutdownAsync()
    {
        Task loop;
        lock (_lifecycle)
        {
            _context = null;
            _loopCts?.Cancel();
            loop = _loopTask;
        }

        _watcher.Stop();

        try { await loop; } catch { /* il ciclo registra già i propri errori */ }

        lock (_lifecycle)
        {
            _loopCts?.Dispose();
            _loopCts = null;
        }

        // A watcher fermo i valori non sono più garantiti: si torna a "non disponibile".
        lock (_publishLock)
        {
            _state = PublishedState.Empty;
            Array.Fill(_published, NotPublished);
        }
        _dirtyIds.Clear();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        ShutdownAsync().GetAwaiter().GetResult();
        _watcher.Dispose();
    }

    // ─────────────────────────────────────────────────────────────
    // Cambiamenti di stato -> refresh mirato
    // ─────────────────────────────────────────────────────────────

    private void OnWatcherChanged(object? sender, EventArgs e)
    {
        if (_disposed) return;

        var state = new PublishedState(_watcher.GetSnapshot(), _watcher.JournalFound);
        var all = EliteVariables.All;
        List<string>? changed = null;

        lock (_publishLock)
        {
            // Lo stato nuovo va visibile a ReadAsync prima di chiedere all'host di rileggere.
            _state = state;

            for (var i = 0; i < all.Count; i++)
            {
                var value = all[i].Evaluate(state.Model, state.JournalFound);
                if (Equals(value, _published[i])) continue;

                _published[i] = value;
                changed ??= new List<string>();
                changed.Add(all[i].Id);
            }
        }

        if (changed == null) return;

        foreach (var id in changed) _dirtyIds[id] = 0;
        _refreshSignal.Writer.TryWrite(true);
    }

    private async Task RefreshLoopAsync(CancellationToken ct)
    {
        try
        {
            while (await _refreshSignal.Reader.WaitToReadAsync(ct))
            {
                _refreshSignal.Reader.TryRead(out _);

                // Lascia accumulare gli altri cambiamenti di questa raffica.
                await Task.Delay(RefreshBatchDelay, ct);

                var context = _context;
                if (context == null) continue;

                var ids = TakeDirtyIds();
                if (ids.Length == 0) continue;

                try
                {
                    await context.Variables.RequestDefinitionRefreshAsync(ids, ct);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    // Best effort: in ogni caso l'host rilegge le variabili al loro intervallo.
                    _logger.Debug(ex, "Refresh request failed");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Chiusura normale.
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Refresh loop crashed");
        }
    }

    private string[] TakeDirtyIds()
    {
        var ids = new List<string>();
        foreach (var id in _dirtyIds.Keys)
        {
            if (_dirtyIds.TryRemove(id, out _)) ids.Add(id);
        }
        return ids.ToArray();
    }

    // ─────────────────────────────────────────────────────────────
    // Azione: rilegge i file e fa rileggere tutte le variabili
    // ─────────────────────────────────────────────────────────────

    public async Task ResyncAsync()
    {
        _logger.Information("Manual resync requested");

        _watcher.Refresh();

        var context = _context;
        if (context == null) return;

        try
        {
            await context.Variables.RequestRefreshAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.Debug(ex, "Refresh request failed");
        }
    }

    private sealed record PublishedState(EliteStatusModel Model, bool JournalFound)
    {
        public static PublishedState Empty { get; } = new(new EliteStatusModel(), false);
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

            public async Task<ActionResult> ExecuteAsync(ActionExecutionContext context)
            {
                await _owner.ResyncAsync();
                return await ActionResult.SucceededTask;
            }
        }
    }
}
