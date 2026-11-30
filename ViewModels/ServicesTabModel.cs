// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using OrgZ.Services.DeviceHelper;
using OrgZ.Services.Sharing;

namespace OrgZ.ViewModels;

/// <summary>
/// What the Services tab of the Settings window shows and does: the state of the background
/// service, its install and start actions, and library sharing. The window puts the answers
/// in its controls and holds no service call of its own.
/// </summary>
internal sealed class ServicesTabModel
{
    private readonly DeviceHelperClient _client;

    /// <summary>Set once the Release card has been shown, so an install's outcome stays on screen.</summary>
    private bool _cardRevealed;

    internal ServicesTabModel(DeviceHelperClient client)
    {
        _client = client;
    }

    /// <summary>
    /// Whether the FULL service card - Install, Start, Stop, Uninstall - is shown up front.
    /// Development only: a shipping user makes one choice, run OrgZ standalone (each privileged
    /// disc operation asks for UAC) or with the service installed (asked once, then silent), and
    /// lifecycle buttons past that point can only put them somewhere broken, like
    /// installed-but-stopped with no idea why burning started prompting again.
    ///
    /// Release is NOT "no card": it shows an Install-only card while the helper is missing, then
    /// keeps it up afterwards so "Installed and running" is visible rather than the card
    /// vanishing at the moment it finally says something good.
    ///
    /// Deliberately <c>static readonly</c> rather than <c>const</c>. As a const the compiler
    /// folds `if (!ShowServiceLifecycle)` to a constant in each configuration and warns CS0162
    /// on the branch it just proved dead - in Debug, which is the configuration this repo is
    /// developed in. Both paths stay compiled either way; the installer code has to build in
    /// Release regardless, because the pre-commit suite runs there.
    /// </summary>
    internal static readonly bool ShowServiceLifecycle =
#if DEBUG
        true;
#else
        false;
#endif

    /// <summary>Which of the four service buttons a given state allows.</summary>
    internal readonly record struct ServiceButtons(bool Install, bool Start, bool Stop, bool Uninstall);

    /// <summary>The service card: its status line, its buttons, and (Release only) whether the card shows.</summary>
    internal sealed record ServiceView(string Status, ServiceButtons Buttons, bool? CardVisible);

    /// <summary>The sharing card: its status line, whether a share is live, and whether a service answers at all.</summary>
    internal sealed record ShareView(string Status, bool IsSharing, bool ServiceAvailable);

    internal static ServiceButtons ButtonsFor(DeviceHelperInstaller.ServiceState state) => state switch
    {
        DeviceHelperInstaller.ServiceState.Running => new(Install: false, Start: false, Stop: true, Uninstall: true),
        DeviceHelperInstaller.ServiceState.Stopped => new(Install: false, Start: true, Stop: false, Uninstall: true),
        _ => new(Install: true, Start: false, Stop: false, Uninstall: false),
    };

    /// <summary>
    /// The status line. It reports the OS's view of the service AND whether a helper is
    /// actually answering on the socket, because those can disagree: a developer can run
    /// <c>OrgZ --device-helper</c> by hand with nothing installed, and a status line
    /// claiming "not installed" while sharing plainly works is a lie.
    /// </summary>
    internal static string DescribeServiceState(DeviceHelperInstaller.ServiceState state, bool answering) => state switch
    {
        DeviceHelperInstaller.ServiceState.Running => "Installed and running",
        DeviceHelperInstaller.ServiceState.Stopped => answering ? "Stopped (a helper is answering separately)" : "Installed, stopped",
        _ => answering ? "Running, not installed" : "Not installed",
    };

    /// <summary>
    /// The one line the Services tab shows for sharing. Pure so the wording is
    /// tested rather than eyeballed: a share needs the background service, and
    /// saying "on" while nothing is listening would be a lie.
    /// </summary>
    internal static string DescribeShareState(bool serviceAvailable, DeviceHelperClient.ShareState? state)
    {
        if (!serviceAvailable)
        {
            // No "install it above": in Release the lifecycle card only appears when nothing
            // is installed, so pointing at it would sometimes name a control that isn't there.
            return "Needs the background service";
        }

        if (state is not { Sharing: true })
        {
            return "Not sharing";
        }

        var name = string.IsNullOrWhiteSpace(state.Name) ? "This library" : state.Name;
        return $"Sharing “{name}”";
    }

    /// <summary>Reads the service's state from the OS and from the socket.</summary>
    internal async Task<ServiceView> ReadServiceAsync()
    {
        var state = await _client.ServiceStateAsync();
        var answering = await _client.IsAvailableAsync();

        var buttons = ButtonsFor(state);
        bool? cardVisible = null;

        if (!ShowServiceLifecycle)
        {
            // Install only: the shipping user's one choice is standalone or installed, and
            // Start/Stop/Uninstall past that point can only leave them somewhere broken.
            // Once revealed the card stays up, so "Installed and running" is visible after
            // the install rather than the whole card vanishing.
            buttons = buttons with { Start = false, Stop = false, Uninstall = false };
            _cardRevealed |= buttons.Install;
            cardVisible = _cardRevealed;
        }

        return new ServiceView(DescribeServiceState(state, answering), buttons, cardVisible);
    }

    /// <summary>The buttons for the state the OS reports now. Used after an action that failed.</summary>
    internal async Task<ServiceButtons> ReadButtonsAsync() => ButtonsFor(await _client.ServiceStateAsync());

    internal Task<DeviceHelperInstaller.InstallResult> InstallAsync() => _client.InstallServiceAsync();

    internal Task<DeviceHelperInstaller.InstallResult> UninstallAsync() => _client.UninstallServiceAsync();

    internal Task<DeviceHelperInstaller.InstallResult> StartAsync() => _client.StartServiceAsync();

    internal Task<DeviceHelperInstaller.InstallResult> StopAsync() => _client.StopServiceAsync();

    /// <summary>Reads the live share from the service.</summary>
    internal async Task<ShareView> ReadShareAsync()
    {
        var available = await _client.IsAvailableAsync();
        var state = available ? await _client.ShareStatusAsync() : null;
        return new ShareView(DescribeShareState(available, state), state is { Sharing: true }, available);
    }

    /// <summary>
    /// Starts or stops the share, then records what the service did. Stored at once: a share
    /// is a live network state, not a pending edit - the tick box must not disagree with what
    /// the service is doing.
    /// </summary>
    internal async Task SetSharingAsync(bool on, string? typedName)
    {
        var name = Preferences.ShareNameFrom(typedName);

        var state = on
            ? await _client.StartShareAsync(name, ShareServiceOps.DefaultPort)
            : await _client.StopShareAsync();

        Preferences.SetSharing(state is { Sharing: true }, name);
        Settings.Save();
    }
}
