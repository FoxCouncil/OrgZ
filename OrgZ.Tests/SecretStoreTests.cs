// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using OrgZ.Services.Audiobooks;

namespace OrgZ.Tests;

/// <summary>
/// The secret store and the Libro.fm sign-in that rides the same system stores, against the
/// real store of the system the test runs on: DPAPI on Windows, the login keychain on macOS,
/// libsecret on Linux. Settings go to a folder of the test's own.
///
/// A system whose store cannot be written from a test run (no <c>secret-tool</c>; a keychain
/// that is locked in a remote session) skips the tests that need a stored value, and says why.
/// On macOS and Linux the store is the user's own: the tests use keys of their own there and
/// remove them, and the Libro.fm tests do not run.
/// </summary>
[Collection(LibraryDbCollection.Name)]
public sealed class SecretStoreTests : IDisposable
{
    private readonly string _settingsDir = Path.Combine(Path.GetTempPath(), "OrgZ-SecretStore-" + Guid.NewGuid().ToString("N"));
    private readonly List<string> _keys = [];

    public SecretStoreTests()
    {
        Directory.CreateDirectory(_settingsDir);
        Settings.OverrideSettingsDirectory(_settingsDir);
        LibroFmSession.ForgetMemoryCopyForTests();
    }

    public void Dispose()
    {
        // The keychain and libsecret are the user's own store, not a folder of the test.
        foreach (var key in _keys)
        {
            SecretStore.Set(key, null);
        }

        LibroFmSession.ForgetMemoryCopyForTests();
        Settings.OverrideSettingsDirectory(null);
        TestTemp.Delete(_settingsDir);
    }

    /// <summary>A key no other run uses, removed from the store when the test ends.</summary>
    private string NewKey()
    {
        var key = "test." + Guid.NewGuid().ToString("N");
        _keys.Add(key);
        return key;
    }

    /// <summary>
    /// Skips when this system's store does not keep a value written by a test run. Never on
    /// Windows: its store needs no tool and no unlocked keyring, so there a store that keeps
    /// nothing is a defect and the test fails on it.
    /// </summary>
    private void NeedsAWorkingStore()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.True(SecretStore.IsAvailable);
            return;
        }

        Skip.IfNot(SecretStore.IsAvailable, "This system has no secret store that OrgZ can use.");

        var probe = NewKey();
        SecretStore.Set(probe, "probe");
        Skip.IfNot(SecretStore.Get(probe) == "probe", "This system's secret store did not keep a value (locked keychain or no keyring in this session).");
    }

    private string SettingsText() => File.Exists(Path.Combine(_settingsDir, "settings.json")) ? File.ReadAllText(Path.Combine(_settingsDir, "settings.json")) : string.Empty;

    // ── SecretStore ───────────────────────────────────────────

    [SkippableTheory]
    [InlineData("hunter2")]
    [InlineData("pässwörd 密码 🔑")]
    [InlineData("with \"quotes\", a \\ and spaces")]
    public void A_stored_secret_comes_back_as_it_was_stored(string secret)
    {
        NeedsAWorkingStore();
        var key = NewKey();

        SecretStore.Set(key, secret);

        Assert.Equal(secret, SecretStore.Get(key));
    }

    [SkippableFact]
    public void Each_key_holds_its_own_secret_and_a_second_store_replaces_the_first()
    {
        NeedsAWorkingStore();
        var living = NewKey();
        var kitchen = NewKey();

        SecretStore.Set(living, "first");
        SecretStore.Set(kitchen, "other");
        SecretStore.Set(living, "second");

        Assert.Equal("second", SecretStore.Get(living));
        Assert.Equal("other", SecretStore.Get(kitchen));
    }

    [SkippableTheory]
    [InlineData(null)]
    [InlineData("")]
    public void Storing_nothing_removes_the_secret(string? nothing)
    {
        NeedsAWorkingStore();
        var key = NewKey();
        SecretStore.Set(key, "hunter2");

        SecretStore.Set(key, nothing);

        Assert.Null(SecretStore.Get(key));
    }

    [Fact]
    public void A_key_that_was_never_stored_has_no_secret()
    {
        Assert.Null(SecretStore.Get(NewKey()));
    }

    [SkippableFact]
    public void The_settings_file_never_holds_the_secret_in_a_form_that_reads_back()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Only Windows keeps its (encrypted) secrets in the settings file.");
        var key = NewKey();
        const string secret = "correct horse battery staple";

        SecretStore.Set(key, secret);

        var onDisk = SettingsText();
        Assert.Contains(key, onDisk);   // the entry is there
        Assert.DoesNotContain(secret, onDisk);
        Assert.DoesNotContain(Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(secret)), onDisk);
        Assert.DoesNotContain(Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(secret)), onDisk);
    }

    [SkippableTheory]
    [InlineData("this is not base64 !!")]
    [InlineData("bm90IGEgcHJvdGVjdGVkIGJsb2I=")]   // base64 of text that Windows never encrypted
    public void A_stored_entry_that_is_damaged_reads_as_no_secret(string damaged)
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Only Windows keeps its (encrypted) secrets in the settings file.");
        var key = NewKey();
        SecretStore.Set(key, "hunter2");

        Settings.Set("OrgZ.Secrets", new Dictionary<string, string> { [key] = damaged });
        Settings.Save();
        Settings.OverrideSettingsDirectory(_settingsDir);   // read the file again, as a new launch does

        Assert.Null(SecretStore.Get(key));
    }

    [SkippableFact]
    public void A_secret_stored_before_a_restart_is_there_after_it()
    {
        NeedsAWorkingStore();
        var key = NewKey();
        SecretStore.Set(key, "hunter2");

        Settings.OverrideSettingsDirectory(_settingsDir);   // drops what is in memory; the file is read again

        Assert.Equal("hunter2", SecretStore.Get(key));
    }

    // ── Libro.fm sign-in ──────────────────────────────────────

    /// <summary>
    /// The Libro.fm token has one fixed place in the keychain of macOS and Linux: the user's
    /// own sign-in. A test there would replace it, so these run where the token is in the
    /// settings file, which is the test's own.
    /// </summary>
    private static void NeedsALibroStore()
        => Skip.IfNot(OperatingSystem.IsWindows(), "On this system the test would overwrite the real Libro.fm sign-in in the user's keychain.");

    private void Restart()
    {
        LibroFmSession.ForgetMemoryCopyForTests();
        Settings.OverrideSettingsDirectory(_settingsDir);
    }

    [SkippableFact]
    public void A_Libro_fm_sign_in_lasts_past_a_restart()
    {
        NeedsALibroStore();

        LibroFmSession.Save("token-8d2f6c", "reader@example.com");
        Restart();

        Assert.Equal("token-8d2f6c", LibroFmSession.LoadToken());
        Assert.Equal("reader@example.com", LibroFmSession.Username);
    }

    [SkippableFact]
    public void A_Libro_fm_sign_out_lasts_past_a_restart()
    {
        NeedsALibroStore();
        LibroFmSession.Save("token-8d2f6c", "reader@example.com");

        LibroFmSession.Clear();
        Restart();

        Assert.Null(LibroFmSession.LoadToken());
        Assert.Null(LibroFmSession.Username);
    }

    [SkippableFact]
    public void The_settings_file_never_holds_the_Libro_fm_token_in_a_form_that_reads_back()
    {
        NeedsALibroStore();
        const string token = "token-8d2f6c-0b1e-4a57-9d3c";

        LibroFmSession.Save(token, "reader@example.com");

        var onDisk = SettingsText();
        Assert.Contains("reader@example.com", onDisk);   // the file was written
        Assert.DoesNotContain(token, onDisk);
        Assert.DoesNotContain(Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(token)), onDisk);
    }

    [SkippableFact]
    public void A_stored_Libro_fm_token_that_is_damaged_reads_as_signed_out()
    {
        NeedsALibroStore();
        LibroFmSession.Save("token-8d2f6c", "reader@example.com");

        Settings.Set("OrgZ.LibroFm.Token", "bm90IGEgcHJvdGVjdGVkIGJsb2I=");
        Settings.Save();
        Restart();

        Assert.Null(LibroFmSession.LoadToken());
    }

    [SkippableFact]
    public void With_no_sign_in_there_is_no_token_and_no_name()
    {
        NeedsALibroStore();

        Assert.Null(LibroFmSession.LoadToken());
        Assert.Null(LibroFmSession.Username);
    }
}
