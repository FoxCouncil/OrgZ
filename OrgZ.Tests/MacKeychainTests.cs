// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using System.Diagnostics;

namespace OrgZ.Tests;

/// <summary>
/// A secret in a macOS keychain comes back as it was stored, whatever characters it has.
///
/// The keychain tool prints a password with a character outside printable ASCII as hex
/// digits. Read the short way, "pässwörd" came back as "70c3a4737377c3b67264". The first
/// tests read the tool's two output forms, with text copied from the tool on macOS 26. The
/// others store and read through the real tool, in a keychain file made for the test: the
/// login keychain of the person who runs the test is not opened.
/// </summary>
public sealed class MacKeychainTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "OrgZ-Keychain-" + Guid.NewGuid().ToString("N"));
    private string? _keychain;

    public void Dispose()
    {
        if (_keychain is not null)
        {
            Tool("delete-keychain", _keychain);
        }

        TestTemp.Delete(_folder);
    }

    // ── What the tool writes ──────────────────────────────────

    [Theory]
    [InlineData("password: \"plain-Pass 123\"\n", "plain-Pass 123")]
    [InlineData("password: \"c3a9c3a9\"\n", "c3a9c3a9")]
    [InlineData("password: 0x6122625C632064  \"a\"b\\134c d\"\n", "a\"b\\c d")]
    [InlineData("password: 0x70C3A4737377C3B67264  \"p\\303\\244ssw\\303\\266rd\"\n", "pässwörd")]
    [InlineData("password: 0xE5AF86E7A08120F09F9491  \"\\345\\257\\206\\347\\240\\201 \\360\\237\\224\\221\"\n", "密码 🔑")]
    [InlineData("password: 0x74776F0A6C696E6573  \"two\\012lines\"\n", "two\nlines")]
    [InlineData("keychain: \"/Users/someone/Library/Keychains/login.keychain-db\"\npassword: \"after another line\"\n", "after another line")]
    [InlineData("password: \"with a return at the end\"\r\n", "with a return at the end")]
    public void The_password_line_of_the_tool_is_read_in_both_of_its_forms(string toolOutput, string expected)
    {
        Assert.Equal(expected, SecretStore.ParseKeychainPassword(toolOutput));
    }

    [Theory]
    [InlineData("")]
    [InlineData("security: SecKeychainSearchCopyNext: The specified item could not be found in the keychain.\n")]
    [InlineData("password: \n")]
    [InlineData("password: 0x\n")]
    [InlineData("password: 0xABC  \"odd number of digits\"\n")]
    [InlineData("password: not a form the tool has\n")]
    public void Output_with_no_password_in_it_reads_as_no_secret(string toolOutput)
    {
        Assert.Null(SecretStore.ParseKeychainPassword(toolOutput));
    }

    // ── The real tool ─────────────────────────────────────────

    private static (int Exit, string Output) Tool(params string[] arguments)
    {
        var info = new ProcessStartInfo("security") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        using var process = Process.Start(info)!;
        var output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, output);
    }

    /// <summary>A keychain file of the test's own, unlocked.</summary>
    private string OwnKeychain()
    {
        Skip.IfNot(OperatingSystem.IsMacOS(), "The keychain tool is on macOS.");

        Directory.CreateDirectory(_folder);
        var path = Path.Combine(_folder, "test.keychain-db");

        var made = Tool("create-keychain", "-p", "orgz-test", path);
        Assert.True(made.Exit == 0, "create-keychain: " + made.Output);
        _keychain = path;

        var unlocked = Tool("unlock-keychain", "-p", "orgz-test", path);
        Assert.True(unlocked.Exit == 0, "unlock-keychain: " + unlocked.Output);
        return path;
    }

    [SkippableTheory]
    [InlineData("hunter2")]
    [InlineData("pässwörd")]
    [InlineData("密码 🔑")]
    [InlineData("with \"quotes\", a \\ and spaces")]
    [InlineData("c3a9c3a9")]
    [InlineData("70c3a4737377c3b67264")]
    public void A_secret_stored_in_a_keychain_comes_back_as_it_was_stored(string secret)
    {
        var keychain = OwnKeychain();

        SecretStore.MacSet("speaker", secret, keychain);

        Assert.Equal(secret, SecretStore.MacGet("speaker", keychain));
    }

    [SkippableFact]
    public void A_second_store_replaces_the_first_and_an_empty_one_removes_it()
    {
        var keychain = OwnKeychain();

        SecretStore.MacSet("speaker", "first", keychain);
        SecretStore.MacSet("other speaker", "its own", keychain);
        SecretStore.MacSet("speaker", "sécond", keychain);

        Assert.Equal("sécond", SecretStore.MacGet("speaker", keychain));
        Assert.Equal("its own", SecretStore.MacGet("other speaker", keychain));

        SecretStore.MacSet("speaker", null, keychain);

        Assert.Null(SecretStore.MacGet("speaker", keychain));
        Assert.Equal("its own", SecretStore.MacGet("other speaker", keychain));
    }

    [SkippableFact]
    public void A_key_that_was_never_stored_reads_as_no_secret()
    {
        var keychain = OwnKeychain();

        Assert.Null(SecretStore.MacGet("never stored", keychain));
    }
}
