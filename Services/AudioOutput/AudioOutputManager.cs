// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using System.Text.Json;
using Serilog;

namespace OrgZ.Services.AudioOutput;

/// <summary>
/// Top-level coordinator for OrgZ's audio output: knows every available
/// provider (waveOut, CoreAudio, PulseAudio, AirPlay...), owns the
/// <see cref="AudioSinkBus"/> that actually plays audio, and persists the
/// user's device selection + per-device volumes between sessions.
/// </summary>
/// <remarks>
/// <para>
/// Settings schema (stored under <c>OrgZ.AudioOutput.Sinks</c> as a JSON string):
/// <code>
/// [
///   { "Id": "waveout:default", "Volume": 1.0, "IsMuted": false },
///   { "Id": "waveout:2",       "Volume": 0.5, "IsMuted": false },
///   { "Id": "airplay:Kitchen._raop._tcp.local", "Volume": 0.8, "IsMuted": false }
/// ]
/// </code>
/// </para>
/// </remarks>
public sealed class AudioOutputManager : IDisposable
{
    internal const string SettingsKey = "OrgZ.AudioOutput.Sinks";

    private static readonly ILogger _log = Logging.For("AudioOutput");

    private readonly List<IAudioSinkProvider> _providers = [];
    private readonly AudioSinkBus _bus = new();
    private AudioFormat? _format;

    private readonly Dictionary<string, HashSet<string>> _lastSeenIds = [];
    private System.Threading.Timer? _pollTimer;
    private bool _disposed;

    /// <summary>1 while a poll runs. See <see cref="PollForChanges"/>.</summary>
    private int _polling;

    /// <summary>
    /// Fires when any provider's device list changes - e.g., a USB DAC plugs
    /// in, PulseAudio registers a new sink, or an AirPlay receiver wakes up.
    /// The Settings dialog subscribes to refresh its list; downstream
    /// consumers (the bus) keep whatever sinks are already open.
    /// </summary>
    public event EventHandler? DevicesChanged;

    public AudioSinkBus Bus => _bus;

    public AudioOutputManager()
    {
#if WINDOWS
        AddProvider(new Windows.WaveOutDeviceProvider());
#endif
        if (OperatingSystem.IsLinux())
        {
            AddProvider(new Linux.PulseAudioDeviceProvider());
        }
        if (OperatingSystem.IsMacOS())
        {
            AddProvider(new MacOS.CoreAudioDeviceProvider());
        }

        // AirPlay works on any OS - mDNS discovery is cross-platform. Its sinks connect
        // after Open returns, so they report late failures back through the bus.
        AddProvider(new AirPlay.AirPlayDeviceProvider { FailureReportBus = _bus });

        // Snapshot current device IDs so the first poll tick doesn't fire
        // a spurious DevicesChanged event.
        SnapshotProviderIds();

        // Poll-based hotplug detection - 5s cadence keeps CPU negligible
        // while still making USB-DAC plug/unplug and AirPlay arrivals show
        // up in the Settings UI without a manual Refresh click.
        _pollTimer = new System.Threading.Timer(_ => PollForChanges(), null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
    }

    /// <summary>
    /// Replaces the real providers with one supplied by the caller. Docs screenshot harness
    /// only - it makes the output picker render a fixed set of speakers instead of whatever
    /// hardware and AirPlay receivers happen to be on the machine taking the shot.
    /// </summary>
    internal void UseOnlyProvidersForScreenshots(params IAudioSinkProvider[] providers)
    {
        _providers.Clear();
        _providers.AddRange(providers);
    }

    private void AddProvider(IAudioSinkProvider provider)
    {
        if (!provider.IsSupported)
        {
            return;
        }

        _providers.Add(provider);
        provider.DevicesChanged += OnProviderDevicesChanged;
    }

    private void SnapshotProviderIds()
    {
        foreach (var provider in _providers)
        {
            try
            {
                _lastSeenIds[provider.ProviderId] = provider.EnumerateDevices().Select(d => d.DeviceId).ToHashSet();
            }
            catch
            {
                _lastSeenIds[provider.ProviderId] = [];
            }
        }
    }

    internal void PollForChanges()
    {
        if (_disposed)
        {
            return;
        }

        // The timer fires every five seconds whether or not its last tick has finished. A
        // provider that is slow to answer (a sound server that hangs) would be asked again
        // on a second thread, and both threads would write _lastSeenIds. A tick that finds
        // the last one still running does nothing; the next tick sees whatever changed.
        if (Interlocked.Exchange(ref _polling, 1) != 0)
        {
            return;
        }

        bool anyChanged = false;
        try
        {
            foreach (var provider in _providers)
            {
                HashSet<string> current;
                try
                {
                    current = provider.EnumerateDevices().Select(d => d.DeviceId).ToHashSet();
                }
                catch
                {
                    continue;
                }

                if (!_lastSeenIds.TryGetValue(provider.ProviderId, out var previous) || !previous.SetEquals(current))
                {
                    _lastSeenIds[provider.ProviderId] = current;
                    anyChanged = true;
                }
            }
        }
        finally
        {
            Volatile.Write(ref _polling, 0);
        }

        if (anyChanged)
        {
            _log.Debug("AudioOutputManager: device topology changed");
            DevicesChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private void OnProviderDevicesChanged(object? sender, EventArgs e)
    {
        // Mirror provider-level events up to the manager's consumers.  Used
        // by providers that raise their own notifications (none today, but
        // AirPlay-RAOP and Windows MMNotificationClient will eventually).
        DevicesChanged?.Invoke(this, EventArgs.Empty);
    }

    public IReadOnlyList<IAudioSinkProvider> Providers => _providers;

    /// <summary>
    /// Returns every device from every provider - one flat list for UI
    /// display.  Providers are queried fresh each call so hot-plug /
    /// newly-discovered AirPlay receivers show up.
    /// </summary>
    public IReadOnlyList<AudioDeviceInfo> EnumerateAllDevices()
    {
        var all = new List<AudioDeviceInfo>();
        foreach (var provider in _providers)
        {
            try
            {
                all.AddRange(provider.EnumerateDevices());
            }
            catch (Exception ex)
            {
                _log.Warning(ex, "Provider {Id} enumeration failed", provider.ProviderId);
            }
        }
        return all;
    }

    /// <summary>
    /// Sets the bus's expected stream format.  Sinks are opened against this
    /// format when added and when the format changes.
    /// </summary>
    public void SetFormat(AudioFormat format)
    {
        _format = format;
        _bus.SetFormat(format);
    }

    /// <summary>
    /// Replaces the active sink set with sinks created from
    /// <paramref name="selections"/>.  Sinks no longer selected are disposed;
    /// new sinks are opened against the current format.
    /// </summary>
    public void ApplySelections(IEnumerable<SinkSelection> selections) => ApplySelections(selections, unattended: false);

    /// <summary>
    /// As above, but <paramref name="unattended"/> marks the case where nobody asked for this
    /// right now - restoring what was selected at the last shutdown.
    ///
    /// That distinction matters for AirPlay. Selecting a receiver opens a session immediately,
    /// and an AirPlay 2 receiver hands itself over silently, mid-song, to whoever asks last. The
    /// picker asks the user before doing that to a speaker somebody else is using; a restore at
    /// launch has no user to ask, so it declines instead - starting OrgZ must never cut off the
    /// music playing in another room.
    /// </summary>
    public void ApplySelections(IEnumerable<SinkSelection> selections, bool unattended)
    {
        var desired = selections.ToList();
        var desiredIds = desired.Select(s => s.QualifiedId).ToHashSet();

        // Remove sinks that are no longer selected.
        foreach (var existing in _bus.Sinks)
        {
            if (!desiredIds.Contains(existing.Id))
            {
                _bus.Remove(existing.Id);
            }
        }

        // Add sinks that are newly selected.
        var existingIds = _bus.Sinks.Select(s => s.Id).ToHashSet();
        foreach (var sel in desired)
        {
            if (existingIds.Contains(sel.QualifiedId))
            {
                var existing = _bus.Sinks.First(s => s.Id == sel.QualifiedId);
                existing.Volume = sel.Volume;
                existing.IsMuted = sel.IsMuted;
                continue;
            }

            var (providerId, deviceId) = AudioDeviceInfo.SplitQualified(sel.QualifiedId);
            var provider = _providers.FirstOrDefault(p => p.ProviderId == providerId);
            if (provider == null)
            {
                _log.Debug("ApplySelections: no provider {ProviderId} for device {DeviceId}", providerId, deviceId);
                continue;
            }

            var deviceInfo = provider.EnumerateDevices().FirstOrDefault(d => d.DeviceId == deviceId);
            if (deviceInfo == null)
            {
                _log.Debug("ApplySelections: device {DeviceId} not currently available on {ProviderId}", deviceId, providerId);
                continue;
            }

            // An unavailable device must never become a live sink: the AirPlay placeholder
            // Opens successfully and then silently drops every sample - a persisted
            // "airplay:*" selection used to kill audio as a placebo. The picker shows these
            // disabled for the same reason; ApplySelections is the enforcement.
            if (!deviceInfo.IsAvailable)
            {
                _log.Information("ApplySelections: {Id} is not available for playback (discovery-only) — skipping", sel.QualifiedId);
                continue;
            }

            if (unattended && deviceInfo.IsBusy)
            {
                _log.Information("ApplySelections: {Id} is in use by another sender — not reconnecting unattended", sel.QualifiedId);
                continue;
            }

            try
            {
                var sink = provider.CreateSink(deviceInfo);
                sink.Volume = sel.Volume;
                sink.IsMuted = sel.IsMuted;
                _bus.Add(sink);
            }
            catch (Exception ex)
            {
                _log.Warning(ex, "ApplySelections: failed to create sink for {Id}", sel.QualifiedId);
            }
        }
    }

    /// <summary>
    /// Selected AirPlay receivers that advertise a password requirement but have none
    /// stored yet - the set worth asking about before a handshake burns a failed attempt.
    /// Only selected devices count; prompting for a speaker nobody chose is just noise.
    /// </summary>
    public IReadOnlyList<AudioDeviceInfo> AirPlayDevicesNeedingPassword()
    {
        if (_providers.FirstOrDefault(p => p.ProviderId == AirPlay.AirPlayDeviceProvider.Id) is not AirPlay.AirPlayDeviceProvider provider)
        {
            return [];
        }

        var selected = _bus.Sinks.Select(s => s.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);

        return provider.EnumerateDevices()
            .Where(d => selected.Contains(d.QualifiedId))
            .Where(d => provider.RequiresPassword(d.DeviceId) && AirPlay.AirPlayCredentials.Get(d.DeviceId) is null)
            .ToList();
    }

    /// <summary>
    /// Drops one sink and builds it again from its provider, preserving volume and mute.
    ///
    /// Needed because a sink's credentials are baked in at construction: after the user
    /// supplies an AirPlay password there is no way to retry the handshake on the existing
    /// instance, and ApplySelections deliberately leaves already-present sinks alone.
    /// </summary>
    public bool RecreateSink(string qualifiedId)
    {
        var existing = _bus.Sinks.FirstOrDefault(s => s.Id == qualifiedId);
        var volume = existing?.Volume ?? 1f;
        var muted = existing?.IsMuted ?? false;

        if (existing is not null)
        {
            _bus.Remove(qualifiedId);
        }

        var (providerId, deviceId) = AudioDeviceInfo.SplitQualified(qualifiedId);
        var provider = _providers.FirstOrDefault(p => p.ProviderId == providerId);
        var deviceInfo = provider?.EnumerateDevices().FirstOrDefault(d => d.DeviceId == deviceId);

        if (provider is null || deviceInfo is null || !deviceInfo.IsAvailable)
        {
            _log.Information("RecreateSink: {Id} is no longer available", qualifiedId);
            return false;
        }

        try
        {
            var sink = provider.CreateSink(deviceInfo);
            sink.Volume = volume;
            sink.IsMuted = muted;
            _bus.Add(sink);
            return true;
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "RecreateSink: failed to rebuild {Id}", qualifiedId);
            return false;
        }
    }

    /// <summary>
    /// Loads persisted selections from settings and applies them.  On first
    /// run (no persisted state), falls back to the platform's default device.
    /// </summary>
    public void LoadAndApplyPersistedSelections()
    {
        var json = Settings.Get(SettingsKey, "");
        List<SinkSelection> selections;
        if (string.IsNullOrEmpty(json))
        {
            selections = DefaultSelection();
        }
        else
        {
            try
            {
                selections = JsonSerializer.Deserialize<List<SinkSelection>>(json) ?? DefaultSelection();
            }
            catch (Exception ex)
            {
                // Falling back means audio comes out of a different device than the user
                // chose - the "why did my speakers change" report needs this line.
                _log.Warning(ex, "Persisted output selection unreadable - falling back to the system default");
                selections = DefaultSelection();
            }
        }

        ApplySelections(selections, unattended: true);
    }

    /// <summary>
    /// Replaces the whole selection with the system default output. Returns its display name,
    /// or null when the machine has no local output device left.
    ///
    /// Used after the only selected output was unplugged. The caller pauses playback first, so
    /// the new output stays silent until the user presses play.
    /// </summary>
    public string? SelectDefaultOutput()
    {
        ApplySelections(DefaultSelection());
        return _bus.Sinks.FirstOrDefault()?.DisplayName;
    }

    private List<SinkSelection> DefaultSelection()
    {
        // Pick the first default device from the first local (non-AirPlay)
        // provider - that gives Windows users their system default on first run.
        foreach (var provider in _providers)
        {
            if (provider.ProviderId == AirPlay.AirPlayDeviceProvider.Id)
            {
                continue;
            }

            var devices = provider.EnumerateDevices();
            var defaultDevice = devices.FirstOrDefault(d => d.IsDefault) ?? devices.FirstOrDefault();
            if (defaultDevice != null)
            {
                return [new SinkSelection { QualifiedId = defaultDevice.QualifiedId, Volume = 1f }];
            }
        }

        return [];
    }

    /// <summary>
    /// Persists the current bus state back to settings so the next session
    /// restores it.  Called by the Settings dialog after the user changes
    /// selections and by the ViewModel on shutdown as a safety net.
    /// </summary>
    public void SavePersistedSelections(bool deferred = false)
    {
        var selections = _bus.Sinks
            .Select(s => new SinkSelection
            {
                QualifiedId = s.Id,
                Volume = s.Volume,
                IsMuted = s.IsMuted,
            })
            .ToList();

        Settings.Set(SettingsKey, JsonSerializer.Serialize(selections));

        // Deferred for per-tick callers (volume drags); immediate at natural boundaries
        // (dialog close, shutdown) so nothing pending can be lost.
        if (deferred)
        {
            Settings.SaveDeferred();
        }
        else
        {
            Settings.Save();
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _pollTimer?.Dispose();
        _pollTimer = null;
        _bus.Dispose();
    }

    public sealed record SinkSelection
    {
        public required string QualifiedId { get; init; }
        public float Volume { get; init; } = 1f;
        public bool IsMuted { get; init; }
    }
}
