// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using Tmds.DBus.Protocol;

namespace OrgZ.Tests;

/// <summary>
/// OrgZ's media-keys service on Linux (MPRIS), through a real D-Bus daemon: the service is
/// on a bus of the test's own, and a second connection does what a desktop shell or
/// <c>playerctl</c> does - reads the properties, calls the methods, listens for the change signal.
/// </summary>
public sealed class MprisServiceTests
{
    private const string Bus = "org.mpris.MediaPlayer2.orgz";
    private const string ObjectPath = "/org/mpris/MediaPlayer2";
    private const string Root = "org.mpris.MediaPlayer2";
    private const string Player = "org.mpris.MediaPlayer2.Player";
    private const string Properties = "org.freedesktop.DBus.Properties";

    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(10);

    /// <summary>The service on a private bus, and a shell's connection to that bus.</summary>
    private sealed class Rig : IAsyncDisposable
    {
        public required PrivateBus BusDaemon { get; init; }
        public required MprisService Service { get; init; }
        public required DBusConnection Shell { get; init; }

        public static async Task<Rig> StartAsync()
        {
            var bus = PrivateBus.StartOrSkip();
            var service = new MprisService(bus.Address);
            await service.InitializeAsync();

            var shell = new DBusConnection(new DBusConnectionOptions(bus.Address));
            await shell.ConnectAsync();

            return new Rig { BusDaemon = bus, Service = service, Shell = shell };
        }

        public ValueTask DisposeAsync()
        {
            Shell.Dispose();
            Service.Dispose();
            BusDaemon.Dispose();
            return ValueTask.CompletedTask;
        }

        private MessageBuffer Call(string @interface, string member, string signature, params string[] arguments)
        {
            var writer = Shell.GetMessageWriter();
            writer.WriteMethodCallHeader(destination: Bus, path: ObjectPath, @interface: @interface, member: member, signature: signature, flags: MessageFlags.None);
            foreach (var argument in arguments)
            {
                writer.WriteString(argument);
            }

            return writer.CreateMessage();
        }

        public Task CallAsync(string @interface, string member) => Shell.CallMethodAsync(Call(@interface, member, string.Empty));

        public Task<Dictionary<string, VariantValue>> GetAllAsync(string @interface)
            => Shell.CallMethodAsync(Call(Properties, "GetAll", "s", @interface), static (Message message, object? _) => message.GetBodyReader().ReadDictionaryOfStringToVariantValue());

        public Task<VariantValue> GetAsync(string @interface, string property)
            => Shell.CallMethodAsync(Call(Properties, "Get", "ss", @interface, property), static (Message message, object? _) => message.GetBodyReader().ReadVariantValue());

        public Task<string> IntrospectAsync()
            => Shell.CallMethodAsync(Call("org.freedesktop.DBus.Introspectable", "Introspect", string.Empty), static (Message message, object? _) => message.GetBodyReader().ReadString());

        public Task SetAsync(string @interface, string property)
        {
            MessageBuffer Build()
            {
                var writer = Shell.GetMessageWriter();
                writer.WriteMethodCallHeader(destination: Bus, path: ObjectPath, @interface: Properties, member: "Set", signature: "ssv", flags: MessageFlags.None);
                writer.WriteString(@interface);
                writer.WriteString(property);
                writer.WriteVariant(VariantValue.Double(0.5));
                return writer.CreateMessage();
            }

            return Shell.CallMethodAsync(Build());
        }

        /// <summary>Collects each change signal the service sends: the names of the properties in it.</summary>
        public async Task<System.Collections.Concurrent.ConcurrentQueue<Dictionary<string, VariantValue>>> ListenForChangesAsync()
        {
            var heard = new System.Collections.Concurrent.ConcurrentQueue<Dictionary<string, VariantValue>>();
            var rule = new MatchRule { Type = MessageType.Signal, Interface = Properties, Member = "PropertiesChanged", Path = ObjectPath };

            await Shell.AddMatchAsync(
                rule,
                static (Message message, object? _) =>
                {
                    var reader = message.GetBodyReader();
                    reader.ReadString();   // the interface the change is on
                    return reader.ReadDictionaryOfStringToVariantValue();
                },
                (Exception? error, Dictionary<string, VariantValue> changed, object? _, object? _) =>
                {
                    if (error is null)
                    {
                        heard.Enqueue(changed);
                    }
                },
                ObserverFlags.None,
                null,
                null,
                false);

            return heard;
        }
    }

    private static async Task<T> WithinAsync<T>(Func<T?> read, string what) where T : class
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            if (read() is { } value)
            {
                return value;
            }

            Assert.True(clock.Elapsed < Soon, "Timed out waiting for " + what);
            await Task.Delay(20);
        }
    }

    private static Dictionary<string, VariantValue> MetadataOf(Dictionary<string, VariantValue> player) => player["Metadata"].GetDictionary<string, VariantValue>();

    [SkippableFact]
    public async Task A_shell_reads_the_status_and_the_track()
    {
        await using var rig = await Rig.StartAsync();

        rig.Service.SetPlaybackStatus("Playing");
        rig.Service.SetMetadata("Downhill", "Night Drive", "Akina Pass", "file:///tmp/cover.png");
        var player = await rig.GetAllAsync(Player);
        var track = MetadataOf(player);

        Assert.Equal("Playing", player["PlaybackStatus"].GetString());
        Assert.Equal("Downhill", track["xesam:title"].GetString());
        Assert.Equal(["Night Drive"], track["xesam:artist"].GetArray<string>());   // a list of artists, by the MPRIS rules
        Assert.Equal("Akina Pass", track["xesam:album"].GetString());
        Assert.Equal("file:///tmp/cover.png", track["mpris:artUrl"].GetString());
        Assert.StartsWith("/org/mpris/MediaPlayer2/OrgZ/Track/", track["mpris:trackid"].GetObjectPathAsString());
    }

    [SkippableFact]
    public async Task Before_anything_plays_the_status_is_Stopped_and_the_track_has_only_its_id()
    {
        await using var rig = await Rig.StartAsync();

        var player = await rig.GetAllAsync(Player);

        Assert.Equal("Stopped", player["PlaybackStatus"].GetString());
        Assert.Equal(["mpris:trackid"], MetadataOf(player).Keys);
    }

    [SkippableFact]
    public async Task A_field_with_no_value_is_left_out_of_the_track()
    {
        await using var rig = await Rig.StartAsync();

        rig.Service.SetMetadata("Eurobeat After Dark", null, "", null);   // a radio station: a title and no more

        Assert.Equal(["mpris:trackid", "xesam:title"], MetadataOf(await rig.GetAllAsync(Player)).Keys.Order(StringComparer.Ordinal));
    }

    [SkippableTheory]
    [InlineData(Player, "Play")]
    [InlineData(Player, "Pause")]
    [InlineData(Player, "PlayPause")]
    [InlineData(Player, "Next")]
    [InlineData(Player, "Previous")]
    [InlineData(Player, "Stop")]
    [InlineData(Root, "Raise")]
    public async Task A_control_from_the_shell_raises_that_request_and_no_other(string @interface, string member)
    {
        await using var rig = await Rig.StartAsync();
        var raised = new System.Collections.Concurrent.ConcurrentQueue<string>();
        rig.Service.PlayRequested += () => raised.Enqueue("Play");
        rig.Service.PauseRequested += () => raised.Enqueue("Pause");
        rig.Service.PlayPauseRequested += () => raised.Enqueue("PlayPause");
        rig.Service.NextRequested += () => raised.Enqueue("Next");
        rig.Service.PreviousRequested += () => raised.Enqueue("Previous");
        rig.Service.StopRequested += () => raised.Enqueue("Stop");
        rig.Service.RaiseRequested += () => raised.Enqueue("Raise");

        await rig.CallAsync(@interface, member);   // returns when the service has answered

        Assert.Equal([member], raised);
    }

    [SkippableFact]
    public async Task A_change_of_status_is_announced_to_a_shell_that_listens()
    {
        await using var rig = await Rig.StartAsync();
        var heard = await rig.ListenForChangesAsync();

        rig.Service.SetPlaybackStatus("Playing");

        var change = await WithinAsync(() => heard.TryDequeue(out var first) ? first : null, "the change signal");
        Assert.Equal(["PlaybackStatus"], change.Keys);
        Assert.Equal("Playing", change["PlaybackStatus"].GetString());
    }

    [SkippableFact]
    public async Task A_new_track_gets_a_new_id_and_the_same_track_again_keeps_its_id_and_is_not_announced()
    {
        await using var rig = await Rig.StartAsync();
        var heard = await rig.ListenForChangesAsync();
        async Task<string> IdAsync() => MetadataOf(await rig.GetAllAsync(Player))["mpris:trackid"].GetObjectPathAsString();

        rig.Service.SetMetadata("Downhill", "Night Drive", "Akina Pass", null);
        var first = await IdAsync();
        rig.Service.SetMetadata("Downhill", "Night Drive", "Akina Pass", null);
        var again = await IdAsync();
        rig.Service.SetMetadata("Guard Rail", "Night Drive", "Akina Pass", null);
        var second = await IdAsync();

        // The status change is sent last, so when it has come every signal before it has come.
        rig.Service.SetPlaybackStatus("Paused");
        await WithinAsync(() => heard.Any(change => change.ContainsKey("PlaybackStatus")) ? heard : null, "the last signal");

        Assert.Equal(first, again);
        Assert.NotEqual(first, second);
        Assert.Equal(2, heard.Count(change => change.ContainsKey("Metadata")));
    }

    [SkippableFact]
    public async Task One_property_read_alone_is_the_value_the_full_list_gives()
    {
        await using var rig = await Rig.StartAsync();
        rig.Service.SetPlaybackStatus("Paused");

        Assert.Equal("OrgZ", (await rig.GetAsync(Root, "Identity")).GetString());
        Assert.Equal("Paused", (await rig.GetAsync(Player, "PlaybackStatus")).GetString());
        Assert.False((await rig.GetAsync(Player, "CanSeek")).GetBool());

        var unknown = await Assert.ThrowsAsync<DBusErrorReplyException>(() => rig.GetAsync(Player, "NoSuchProperty"));
        Assert.Equal("org.freedesktop.DBus.Error.UnknownProperty", unknown.ErrorName);
    }

    [SkippableFact]
    public async Task A_shell_that_sets_a_property_is_told_it_is_read_only()
    {
        await using var rig = await Rig.StartAsync();

        var refused = await Assert.ThrowsAsync<DBusErrorReplyException>(() => rig.SetAsync(Player, "Volume"));

        Assert.Equal("org.freedesktop.DBus.Error.PropertyReadOnly", refused.ErrorName);
        Assert.Equal(1.0, (await rig.GetAsync(Player, "Volume")).GetDouble());
    }

    [SkippableFact]
    public async Task The_service_describes_both_of_its_interfaces_and_refuses_a_method_it_does_not_have()
    {
        await using var rig = await Rig.StartAsync();

        var description = await rig.IntrospectAsync();
        var unknown = await Assert.ThrowsAsync<DBusErrorReplyException>(() => rig.CallAsync(Player, "Rewind"));

        Assert.Contains("<interface name=\"org.mpris.MediaPlayer2\">", description);
        Assert.Contains("<interface name=\"org.mpris.MediaPlayer2.Player\">", description);
        Assert.Equal("org.freedesktop.DBus.Error.UnknownMethod", unknown.ErrorName);
    }

    [Fact]
    public async Task With_no_bus_to_reach_the_service_starts_silent_and_takes_every_update()
    {
        var folder = Path.Combine(Path.GetTempPath(), "orgz-nobus-" + Guid.NewGuid().ToString("N")[..8]);

        using var service = new MprisService("unix:path=" + Path.Combine(folder, "bus"));
        await service.InitializeAsync();

        service.SetPlaybackStatus("Playing");
        service.SetMetadata("Downhill", "Night Drive", "Akina Pass", null);
        service.SetPlaybackStatus("Stopped");
    }
}
