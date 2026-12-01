using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using Microsoft.Extensions.Logging;

namespace EveBoardComputer.Computer;

/// <summary>
/// Keeps the hour-of-week hazard prior current for the systems that matter to this pilot: counts
/// the systems they enter, and looks up (zKillboard, at most weekly per system, a few a minute at
/// most, <see cref="HazardPriorService.DailyBudget"/> a day) frequented systems and a sample from
/// the constellations ahead. Off with the killfeed.
/// </summary>
public sealed class HazardPriorFeature : IBoardFeature
{
    private readonly HazardPriorService _hazard;
    private readonly SettingsStore _settings;
    private readonly IPilotContext _pilot;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;
    private readonly object _lock = new();
    private SdeLite? _wantedMap;
    private HashSet<long> _wantedAreas = [];
    private long[] _wanted = [];
    private long _lastSystem;
    private DateTime _flushed;
    private TimeSpan _backoff;

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    public HazardPriorFeature(HazardPriorService hazard, SettingsStore settings, IPilotContext pilot, ILogger<HazardPriorFeature> logger, TimeProvider? time = null)
    {
        _hazard = hazard;
        _settings = settings;
        _pilot = pilot;
        _logger = logger;
        _time = time ?? TimeProvider.System;
    }

    public string Name => "hazard";

    internal void Want(SdeLite map, IEnumerable<long> systems)
    {
        var ahead = systems.Distinct().Take(12).ToArray();
        var areas = HazardPriorService.Constellations(map, ahead);
        lock (_lock)
        {
            if (ReferenceEquals(_wantedMap, map) && _wantedAreas.SetEquals(areas)) return;
            _wantedMap = map;
            _wantedAreas = areas;
            _wanted = HazardPriorService.SampleSystems(map, areas, ahead.Length);
        }
    }

    public async Task RunAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
            await Task.Delay(await StepAsync(stop), _time, stop);
    }

    /// <summary>One round: note a new system, look up at most two profiles; returns the wait before the next round.</summary>
    internal async Task<TimeSpan> StepAsync(CancellationToken stop)
    {
        var config = _settings.Current;
        var fix = _pilot.Now;
        if (!config.Enabled || !config.Killfeed || fix.Sde is not { } sde)
            return TimeSpan.FromMinutes(1);
        var store = _hazard.Store;
        if (fix.SystemId != 0 && fix.SystemId != _lastSystem)
        {
            _lastSystem = fix.SystemId;
            store.NoteVisit(fix.SystemId, Now);
        }
        List<long> wanted;
        lock (_lock) wanted = ReferenceEquals(_wantedMap, sde) ? _wanted.ToList() : [];
        if (fix.SystemId != 0 && HazardPriorService.Frequented(sde, fix.SystemId, store.Visits(fix.SystemId)))
            wanted.Insert(0, fix.SystemId);
        try
        {
            if (wanted.Count > 0 && await _hazard.EnsureAsync(wanted, 2, stop) > 0)
                _logger.LogDebug("Hazard prior: profiles updated ({Left} lookups left today)", _hazard.Budget);
            _backoff = TimeSpan.Zero;
        }
        catch (ZkillBusyException busy) when (!stop.IsCancellationRequested)
        {
            _backoff = busy.RetryAfter is { } ra && ra > TimeSpan.Zero ? ra : Next(_backoff);
            _logger.LogInformation("Hazard prior: zKillboard answered {Status}; pausing {Minutes:0} min", busy.Status, _backoff.TotalMinutes);
            return _backoff;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !stop.IsCancellationRequested)
        {
            _backoff = Next(_backoff);
            _logger.LogDebug("Hazard prior lookup failed ({Error}); pausing {Minutes:0} min", ex.Message, _backoff.TotalMinutes);
            return _backoff;
        }
        if (Now - _flushed > TimeSpan.FromMinutes(2))
        {
            _flushed = Now;
            store.Flush(); // the visit counts
        }
        return TimeSpan.FromSeconds(30);
    }

    /// <summary>5 minutes, doubling to 2 hours.</summary>
    private static TimeSpan Next(TimeSpan backoff)
        => backoff == TimeSpan.Zero ? TimeSpan.FromMinutes(5) : TimeSpan.FromTicks(Math.Min(backoff.Ticks * 2, TimeSpan.FromHours(2).Ticks));
}
