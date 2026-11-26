// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using Serilog;

namespace OrgZ.Tests;

/// <summary>
/// The log files OrgZ writes, made by the app's own file-log setting in a folder of the
/// test's own. A user who reports a fault is asked for these files, so their names, their
/// lines and their upper limits are behaviour.
/// </summary>
public sealed class LogFileTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "OrgZ-LogFile-" + Guid.NewGuid().ToString("N"));

    public LogFileTests()
    {
        Directory.CreateDirectory(_folder);
    }

    public void Dispose() => TestTemp.Delete(_folder);

    private Serilog.Core.Logger NewLogger(long? sizeLimit = null)
    {
        var config = new LoggerConfiguration().MinimumLevel.Verbose().Enrich.FromLogContext();
        return (sizeLimit is { } limit ? Logging.AddFileLog(config, _folder, limit) : Logging.AddFileLog(config, _folder)).CreateLogger();
    }

    private List<string> Files() => Directory.GetFiles(_folder).Select(Path.GetFileName).Order(StringComparer.Ordinal).ToList()!;

    [Fact]
    public void A_days_log_is_one_file_named_for_the_day_with_one_line_for_each_event()
    {
        var before = DateTimeOffset.Now;
        using (var log = NewLogger())
        {
            log.ForContext("SourceContext", "DeviceSync").Information("Synced {Count} tracks to {Device}", 12, "RBX");
            log.ForContext("SourceContext", "Playback").Warning("The output {Output} was lost", "Speakers");
        }

        var after = DateTimeOffset.Now;

        // A run across midnight has two possible names; any other name is a fault.
        var file = Assert.Single(Files());
        Assert.Contains(file, new[] { $"orgz-{before:yyyyMMdd}.log", $"orgz-{after:yyyyMMdd}.log" });

        var lines = File.ReadAllLines(Path.Combine(_folder, file));
        Assert.Equal(2, lines.Length);
        Assert.Matches(@"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3} [+-]\d{2}:\d{2} \[INF\] DeviceSync: Synced 12 tracks to RBX$", lines[0]);
        Assert.Matches(@"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3} [+-]\d{2}:\d{2} \[WRN\] Playback: The output Speakers was lost$", lines[1]);
    }

    [Fact]
    public void A_failure_is_written_with_its_whole_stack_under_the_line()
    {
        using (var log = NewLogger())
        {
            try
            {
                throw new InvalidOperationException("the device went away");
            }
            catch (InvalidOperationException ex)
            {
                log.ForContext("SourceContext", "DeviceSync").Error(ex, "Sync failed");
            }
        }

        var text = File.ReadAllText(Path.Combine(_folder, Assert.Single(Files())));
        Assert.Contains("[ERR] DeviceSync: Sync failed", text);
        Assert.Contains("System.InvalidOperationException: the device went away", text);
        Assert.Contains(nameof(A_failure_is_written_with_its_whole_stack_under_the_line), text);   // the stack names where it was thrown
    }

    [Fact]
    public void The_next_start_of_the_app_on_the_same_day_adds_to_the_days_file()
    {
        using (var first = NewLogger())
        {
            first.Information("first run");
        }

        using (var second = NewLogger())
        {
            second.Information("second run");
        }

        var lines = File.ReadAllLines(Path.Combine(_folder, Assert.Single(Files())));
        Assert.Equal(2, lines.Length);
        Assert.EndsWith("first run", lines[0]);
        Assert.EndsWith("second run", lines[1]);
    }

    [Fact]
    public void A_file_that_reaches_its_size_limit_is_followed_by_a_numbered_file_of_the_same_day()
    {
        using (var log = NewLogger(sizeLimit: 2000))
        {
            for (var n = 0; n < 60; n++)
            {
                log.Information("Line {Number} of a busy session, with enough text to fill the file", n);
            }
        }

        var files = Files();
        Assert.True(files.Count > 1, "The log stayed in one file past its size limit");
        Assert.Matches(@"^orgz-\d{8}\.log$", files[0]);
        Assert.All(files.Skip(1), name => Assert.Matches(@"^orgz-\d{8}_\d{3}\.log$", name));

        // No line is lost at a change of file, and no file is much over the limit.
        Assert.Equal(60, files.Sum(name => File.ReadAllLines(Path.Combine(_folder, name)).Length));
        Assert.All(files, name => Assert.True(new FileInfo(Path.Combine(_folder, name)).Length < 2400, $"{name} is {new FileInfo(Path.Combine(_folder, name)).Length} bytes"));
    }

    [Fact]
    public void Only_the_newest_seven_files_are_kept()
    {
        using (var log = NewLogger(sizeLimit: 300))
        {
            for (var n = 0; n < 200; n++)
            {
                log.Information("Line {Number} of a busy session, with enough text to fill the file", n);
            }
        }

        var files = Files();
        Assert.Equal(7, files.Count);

        // The newest lines are the ones that are still there.
        Assert.Contains("Line 199 ", File.ReadAllText(Path.Combine(_folder, files[^1])));
        Assert.DoesNotContain(files, name => File.ReadAllText(Path.Combine(_folder, name)).Contains("Line 0 "));
    }
}
