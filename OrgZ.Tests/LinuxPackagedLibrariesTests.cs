// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using System.Diagnostics;
using System.Runtime.InteropServices;

namespace OrgZ.Tests;

/// <summary>
/// On Linux the UI framework asks for libICE and libSM by name when the app starts, and ends
/// the app when they are missing. OrgZ loads them first: from the system, else from a folder
/// of its package. These tests run the loader against the real dynamic loader of the system,
/// with real library files.
/// </summary>
public sealed class LinuxPackagedLibrariesTests : IDisposable
{
    private readonly string _package = Path.Combine(Path.GetTempPath(), "OrgZ-PackagedLibs-" + Guid.NewGuid().ToString("N"));

    public LinuxPackagedLibrariesTests()
    {
        Directory.CreateDirectory(_package);
    }

    public void Dispose() => TestTemp.Delete(_package);

    private static void LinuxOnly() => Skip.IfNot(OperatingSystem.IsLinux(), "The loader is for Linux: the names are Linux library names.");

    /// <summary>A name no system has a library under.</summary>
    private static string NoSuchName() => "liborgz" + Guid.NewGuid().ToString("N")[..12] + ".so.1";

    /// <summary>Puts a real, loadable library of this system into the package folder under the given name.</summary>
    private void PutRealLibrary(string name)
        => File.Copy(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "libSystem.Native.so"), Path.Combine(_package, name));

    [SkippableFact]
    public void A_library_the_system_has_needs_nothing_from_the_package()
    {
        LinuxOnly();

        Assert.Null(OrgZ.Program.LoadFromSystemOrPackage(_package, [("libc.so.6", true)]));
    }

    [SkippableFact]
    public void A_library_the_system_does_not_have_is_taken_from_the_package()
    {
        LinuxOnly();
        var name = NoSuchName();
        PutRealLibrary(name);

        Assert.Null(OrgZ.Program.LoadFromSystemOrPackage(_package, [(name, true)]));
    }

    [SkippableFact]
    public void A_required_library_that_is_in_neither_place_is_named()
    {
        LinuxOnly();
        var first = NoSuchName();
        var second = NoSuchName();

        Assert.Equal(first, OrgZ.Program.LoadFromSystemOrPackage(_package, [(first, true), (second, true)]));
    }

    [SkippableFact]
    public void A_library_that_is_only_a_help_to_another_can_be_missing()
    {
        LinuxOnly();
        var helper = NoSuchName();
        var needed = NoSuchName();
        PutRealLibrary(needed);

        Assert.Null(OrgZ.Program.LoadFromSystemOrPackage(_package, [(helper, false), (needed, true)]));
    }

    [SkippableFact]
    public void A_file_in_the_package_that_is_not_a_library_counts_as_missing()
    {
        LinuxOnly();
        var name = NoSuchName();
        File.WriteAllText(Path.Combine(_package, name), "this is text, not a library");

        Assert.Equal(name, OrgZ.Program.LoadFromSystemOrPackage(_package, [(name, true)]));
    }

    [SkippableFact]
    public void With_no_package_folder_the_answer_for_the_session_libraries_is_the_systems_own()
    {
        LinuxOnly();

        // The system's own list of the libraries its loader knows.
        var list = Process.Start(new ProcessStartInfo("/sbin/ldconfig", "-p") { RedirectStandardOutput = true })!;
        var known = list.StandardOutput.ReadToEnd();
        list.WaitForExit();
        var expected = !known.Contains("libICE.so.6") ? "libICE.so.6" : !known.Contains("libSM.so.6") ? "libSM.so.6" : null;

        Assert.Equal(expected, OrgZ.Program.LoadLinuxSessionLibraries(Path.Combine(_package, "nothing-here")));
    }
}
