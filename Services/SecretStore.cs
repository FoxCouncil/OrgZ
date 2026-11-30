// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using System.Runtime.InteropServices;
using Serilog;

namespace OrgZ.Services;

/// <summary>
/// Per-user secret storage backed by whatever the OS actually provides: DPAPI on Windows,
/// the login Keychain on macOS, libsecret on Linux.
///
/// The one rule here is that it never pretends. If no platform store is reachable,
/// <see cref="IsAvailable"/> is false and <see cref="Set"/> stores nothing - callers are
/// expected to tell the user the secret won't be remembered rather than quietly writing it
/// somewhere readable. Base64 or a fixed XOR key would satisfy the API and protect nobody,
/// which is worse than not storing it at all, because it invites trusting it.
/// </summary>
internal static class SecretStore
{
    private static readonly ILogger _log = Logging.For("SecretStore");

    /// <summary>Namespaces our entries inside the shared OS keychain/collection.</summary>
    private const string ServiceName = "OrgZ";

    /// <summary>Where the Windows backend keeps its DPAPI blobs (ciphertext, not secrets).</summary>
    private const string WindowsSettingsKey = "OrgZ.Secrets";

    public static bool IsAvailable => Backend != Platform.None;

    private enum Platform
    {
        None,
        Windows,
        MacOs,
        Linux,
    }

    private static Platform? _backend;

    private static Platform Backend => _backend ??= Detect();

    private static Platform Detect()
    {
        if (OperatingSystem.IsWindows())
        {
            return Platform.Windows;
        }

        // macOS and Linux both go through a CLI that may not be installed (libsecret in
        // particular is optional on headless installs), so probe rather than assume.
        if (OperatingSystem.IsMacOS() && ToolExists("security"))
        {
            return Platform.MacOs;
        }

        if (OperatingSystem.IsLinux() && ToolExists("secret-tool"))
        {
            return Platform.Linux;
        }

        _log.Information("No OS secret store available - secrets will not be persisted");
        return Platform.None;
    }

    public static string? Get(string key)
    {
        try
        {
            return Backend switch
            {
                Platform.Windows => WindowsGet(key),
                Platform.MacOs => MacGet(key, keychain: null),
                Platform.Linux => Run("secret-tool", ["lookup", "service", ServiceName, "account", key], out var secret) && secret.Length > 0 ? secret.TrimEnd('\n') : null,
                _ => null,
            };
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "Reading secret {Key} failed", key);
            return null;
        }
    }

    public static void Set(string key, string? secret)
    {
        try
        {
            switch (Backend)
            {
                case Platform.Windows:
                {
                    WindowsSet(key, secret);
                }
                break;

                case Platform.MacOs:
                {
                    MacSet(key, secret, keychain: null);
                }
                break;

                case Platform.Linux:
                {
                    if (string.IsNullOrEmpty(secret))
                    {
                        Run("secret-tool", ["clear", "service", ServiceName, "account", key], out _);
                    }
                    else
                    {
                        // secret-tool takes the secret on stdin, so it never appears in ps.
                        Run("secret-tool", ["store", "--label", $"{ServiceName} ({key})", "service", ServiceName, "account", key], out _, secret);
                    }
                }
                break;
            }
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "Storing secret {Key} failed", key);
        }
    }

    // ---- Windows: DPAPI ----------------------------------------------------------------
    //
    // CryptProtectData with a null entropy and no flags encrypts to the CURRENT USER, so
    // the blob is useless to another account or on another machine. P/Invoked directly
    // rather than via System.Security.Cryptography.ProtectedData to avoid taking a
    // Windows-only package reference into a cross-platform build.

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int cbData;
        public IntPtr pbData;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(ref DataBlob pDataIn, string? szDataDescr, IntPtr pOptionalEntropy, IntPtr pvReserved, IntPtr pPromptStruct, int dwFlags, out DataBlob pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(ref DataBlob pDataIn, IntPtr ppszDataDescr, IntPtr pOptionalEntropy, IntPtr pvReserved, IntPtr pPromptStruct, int dwFlags, out DataBlob pDataOut);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);

    private static byte[]? DpapiTransform(byte[] input, bool protect)
    {
        var handle = GCHandle.Alloc(input, GCHandleType.Pinned);
        var blobIn = new DataBlob { cbData = input.Length, pbData = handle.AddrOfPinnedObject() };
        var blobOut = default(DataBlob);

        try
        {
            var ok = protect
                ? CryptProtectData(ref blobIn, ServiceName, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, out blobOut)
                : CryptUnprotectData(ref blobIn, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, out blobOut);

            if (!ok)
            {
                _log.Warning("DPAPI {Op} failed: 0x{Error:X8}", protect ? "protect" : "unprotect", Marshal.GetLastWin32Error());
                return null;
            }

            var output = new byte[blobOut.cbData];
            Marshal.Copy(blobOut.pbData, output, 0, blobOut.cbData);
            return output;
        }
        finally
        {
            handle.Free();
            if (blobOut.pbData != IntPtr.Zero)
            {
                LocalFree(blobOut.pbData);
            }
        }
    }

    private static Dictionary<string, string> WindowsBlobs()
        => Settings.Get<Dictionary<string, string>>(WindowsSettingsKey, null!) ?? new(StringComparer.OrdinalIgnoreCase);

    private static string? WindowsGet(string key)
    {
        if (!WindowsBlobs().TryGetValue(key, out var encoded) || string.IsNullOrEmpty(encoded))
        {
            return null;
        }

        var plain = DpapiTransform(Convert.FromBase64String(encoded), protect: false);
        return plain is null ? null : System.Text.Encoding.UTF8.GetString(plain);
    }

    private static void WindowsSet(string key, string? secret)
    {
        var all = new Dictionary<string, string>(WindowsBlobs(), StringComparer.OrdinalIgnoreCase);

        if (string.IsNullOrEmpty(secret))
        {
            all.Remove(key);
        }
        else
        {
            var blob = DpapiTransform(System.Text.Encoding.UTF8.GetBytes(secret), protect: true);
            if (blob is null)
            {
                return;   // encryption failed - storing the plaintext instead would defeat the point
            }

            all[key] = Convert.ToBase64String(blob);
        }

        Settings.Set(WindowsSettingsKey, all);
        Settings.Save();
    }

    // ---- CLI backends ------------------------------------------------------------------

    private static bool ToolExists(string tool)
    {
        try
        {
            return Run(OperatingSystem.IsWindows() ? "where" : "which", [tool], out _);
        }
        catch (Exception ex)
        {
            _log.Debug(ex, "Probing for {Tool} failed", tool);
            return false;
        }
    }

    /// <summary>
    /// Stores or removes a secret in a macOS keychain. <paramref name="keychain"/> is the path
    /// of a keychain file; null is the user's default keychain, which is what the app uses.
    /// </summary>
    internal static void MacSet(string key, string? secret, string? keychain)
    {
        // -U updates in place; without it a second save fails as a duplicate.
        if (string.IsNullOrEmpty(secret))
        {
            Run("security", InKeychain(["delete-generic-password", "-a", key, "-s", ServiceName], keychain), out _);
        }
        else
        {
            // Unlike the Linux branch, the secret rides argv, where any process
            // running as this user can read it (KERN_PROCARGS2) for the lifetime of
            // the child. security(1) offers no stdin channel that survives both
            // launch contexts: `-w` with no value prompts through getpass(), which
            // reads /dev/tty whenever the process has one - so a terminal-launched
            // OrgZ would hang on the prompt instead of taking the pipe. Closing this
            // properly means P/Invoking SecItemAdd/SecItemUpdate.
            Run("security", InKeychain(["add-generic-password", "-U", "-a", key, "-s", ServiceName, "-w", secret], keychain), out _);
        }
    }

    /// <summary>
    /// Reads a secret from a macOS keychain. Null when there is none.
    ///
    /// The read asks for <c>-g</c>, not <c>-w</c>. With <c>-w</c> the tool prints a password
    /// that has a character outside printable ASCII as bare hex digits, with nothing to tell
    /// them from a password that IS hex digits: "pässwörd" came back as "70c3a4737377c3b67264",
    /// so a saved speaker password with an accent was wrong after every start. <c>-g</c>
    /// marks the hex form (see <see cref="ParseKeychainPassword"/>).
    /// </summary>
    internal static string? MacGet(string key, string? keychain)
    {
        var result = Helpers.ToolProcess.Run("security", InKeychain(["find-generic-password", "-a", key, "-s", ServiceName, "-g"], keychain), TimeSpan.FromSeconds(5));

        if (result.TimedOut)
        {
            _log.Warning("{Tool} did not answer in 5 seconds and was stopped", "security");
        }

        return result.Ok && ParseKeychainPassword(result.Error) is { Length: > 0 } secret ? secret : null;
    }

    private static string[] InKeychain(string[] arguments, string? keychain) => keychain is null ? arguments : [.. arguments, keychain];

    /// <summary>
    /// The password in what <c>security find-generic-password -g</c> writes to its error
    /// stream. Two forms, both seen on macOS 26:
    /// <code>
    /// password: "plain-Pass 123"
    /// password: 0x70C3A4737377C3B67264  "p\303\244ssw\303\266rd"
    /// </code>
    /// The second form is used for a password with a character outside printable ASCII, a
    /// control character, a quote or a backslash. Its hex digits are the password's bytes;
    /// the quoted text after them is a rendering for a person and is not read. Null when the
    /// text has no password line or the line has neither form.
    /// </summary>
    internal static string? ParseKeychainPassword(string toolErrorOutput)
    {
        const string Label = "password: ";

        foreach (var rawLine in toolErrorOutput.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            if (!line.StartsWith(Label, StringComparison.Ordinal))
            {
                continue;
            }

            var value = line[Label.Length..];

            if (value.StartsWith("0x", StringComparison.Ordinal))
            {
                var end = 2;
                while (end < value.Length && Uri.IsHexDigit(value[end]))
                {
                    end++;
                }

                var digits = value[2..end];
                if (digits.Length == 0 || digits.Length % 2 != 0)
                {
                    return null;
                }

                return System.Text.Encoding.UTF8.GetString(Convert.FromHexString(digits));
            }

            if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
            {
                return value[1..^1];
            }

            return null;
        }

        return null;
    }

    private static bool Run(string file, string[] arguments, out string output, string? stdin = null)
    {
        // A store that hangs (a locked keyring waiting on a prompt that never comes) must not
        // wedge playback behind it: the runner's limit holds while the tool keeps its output open.
        var result = Helpers.ToolProcess.Run(file, arguments, TimeSpan.FromSeconds(5), stdin);
        output = result.Output;

        if (result.TimedOut)
        {
            _log.Warning("{Tool} did not answer in 5 seconds and was stopped", file);
        }

        return result.Ok;
    }
}
