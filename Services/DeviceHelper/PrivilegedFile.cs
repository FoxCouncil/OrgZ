// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using Serilog;

namespace OrgZ.Services.DeviceHelper;

/// <summary>
/// Opens a file a CLIENT named, for the privileged daemon to write.
///
/// <see cref="PrivilegedPaths"/> asks who owns a path before the job starts. The file is opened
/// later, and a path is only a name: between the question and the open, the folder it points
/// into can be replaced by a junction to somewhere else, and LocalSystem then creates or empties
/// a file in a place the caller could never have written.
///
/// So the question is asked again, of the HANDLE. The file is opened without emptying it, the
/// handle is asked where the file really is, and the ownership rule is applied to that real
/// place. Only then is the file emptied. A handle cannot be redirected after it is open.
/// </summary>
internal static class PrivilegedFile
{
    private static readonly ILogger _log = Logging.For("PrivilegedFile");

    private const FileShare Sharing = FileShare.Read | FileShare.Delete;

    /// <summary>
    /// Creates <paramref name="path"/>, or empties it when it exists, and returns it open for
    /// writing. Throws <see cref="UnauthorizedAccessException"/> when the file turns out to live
    /// somewhere the helper's owner does not own; nothing is emptied in that case.
    /// </summary>
    internal static FileStream CreateForWrite(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            if (PrivilegedPaths.UnixOwnerUid() is uint uid)
            {
                return OpenExistingForWrite(path, uid, UnixFileOwner.Of);
            }

            if (PrivilegedPaths.IsPrivilegedService)
            {
                throw new UnauthorizedAccessException($"refusing path {path} ({PrivilegedPaths.NoOwnerReason})");
            }

            // No privilege boundary to guard: this process runs as the person who started it.
            return new FileStream(path, FileMode.Create, FileAccess.Write, Sharing);
        }

        var owner = Environment.GetEnvironmentVariable("ORGZ_HELPER_OWNER_SID");

        if (string.IsNullOrWhiteSpace(owner))
        {
            // No privilege boundary to guard: an in-process host running as the user.
            return new FileStream(path, FileMode.Create, FileAccess.Write, Sharing);
        }

        return CreateForWrite(path, owner, FinalPathOf, PrivilegedPaths.OwnerSidOf, OwnerOfOpenFile);
    }

    /// <summary>
    /// The macOS and Linux form. The root daemon never CREATES the file: the client makes it
    /// first (<see cref="EnsureExists"/>), as the person it runs as, and the daemon only opens
    /// what is there. The open file is then asked who owns it. That answer is about the file
    /// itself, so a link anywhere on the way to it changes nothing: a file the owner does not
    /// own is refused before a byte of it is touched, and one they do own they could have
    /// emptied themselves.
    /// </summary>
    internal static FileStream OpenExistingForWrite(string path, uint ownerUid, Func<SafeFileHandle, UnixFileOwner.Info?> ownerOf)
    {
        FileStream stream;

        try
        {
            // Never FileMode.Create or OpenOrCreate: root would make a file wherever the path leads.
            stream = new FileStream(path, FileMode.Open, FileAccess.Write, Sharing);
        }
        catch (FileNotFoundException)
        {
            throw new UnauthorizedAccessException($"refusing path {path} (the file must exist before the service writes it)");
        }

        try
        {
            var refusal = ownerOf(stream.SafeFileHandle) switch
            {
                null => "its owner could not be read",
                { IsRegularFile: false } => "it is not an ordinary file",
                { Uid: var uid } when uid != ownerUid => $"it is owned by {uid}, not the helper's owner",
                _ => null,
            };

            if (refusal is not null)
            {
                _log.Warning("Refusing to write {Path}: {Reason}", path, refusal);
                throw new UnauthorizedAccessException($"refusing path {path} ({refusal})");
            }

            stream.SetLength(0);
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Makes an empty file at <paramref name="path"/> when none is there. The CLIENT calls this
    /// before it asks the macOS or Linux daemon to write the file, so the file is made by, and
    /// belongs to, the person the daemon works for. Does nothing on Windows, where the service
    /// creates the file and verifies where it landed.
    /// </summary>
    internal static void EnsureExists(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
    }

    /// <summary>The same, with the three questions asked of the system passed in.</summary>
    internal static FileStream CreateForWrite(
        string path,
        string ownerSid,
        Func<SafeFileHandle, string?> finalPathOf,
        Func<string, string?> ownerOfDirectory,
        Func<FileStream, string?> ownerOfOpenFile)
    {
        FileStream stream;
        bool created;

        // CreateNew first, so "did this call create the file" is a fact and not a guess. Never
        // FileMode.Create: that empties whatever the path resolves to before anything is known.
        try
        {
            stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, Sharing);
            created = true;
        }
        catch (IOException) when (File.Exists(path))
        {
            stream = new FileStream(path, FileMode.Open, FileAccess.Write, Sharing);
            created = false;
        }

        string? real = null;
        try
        {
            real = finalPathOf(stream.SafeFileHandle);

            var refusal = RefusalFor(real, created, ownerSid, ownerOfDirectory, () => ownerOfOpenFile(stream));
            if (refusal is not null)
            {
                _log.Warning("Refusing to write {Path} (really {Real}): {Reason}", path, real ?? "unknown", refusal);
                throw new UnauthorizedAccessException($"refusing path {path} ({refusal})");
            }

            stream.SetLength(0);
            return stream;
        }
        catch
        {
            stream.Dispose();

            if (created)
            {
                RemoveIfEmpty(real ?? path);
            }

            throw;
        }
    }

    /// <summary>
    /// Null when the opened file is where the helper's owner could have put it, otherwise why
    /// not. A file this call created is judged by the folder it landed in, because the daemon
    /// owns the new file itself. A file that already existed is judged by its own owner.
    /// </summary>
    internal static string? RefusalFor(string? realPath, bool created, string ownerSid, Func<string, string?> ownerOfDirectory, Func<string?> ownerOfOpenFile)
    {
        if (string.IsNullOrWhiteSpace(realPath))
        {
            return "its real location could not be read";
        }

        string? sid;
        string what;

        if (created)
        {
            var directory = Path.GetDirectoryName(realPath);
            if (string.IsNullOrEmpty(directory))
            {
                return "its real location has no folder";
            }

            sid = ownerOfDirectory(directory);
            what = $"its folder {directory} is";
        }
        else
        {
            sid = ownerOfOpenFile();
            what = "it is";
        }

        if (sid is null)
        {
            return "its owner could not be read";
        }

        return string.Equals(sid, ownerSid, StringComparison.OrdinalIgnoreCase)
            ? null
            : $"{what} owned by {sid}, not the helper's owner";
    }

    private static void RemoveIfEmpty(string path)
    {
        try
        {
            var file = new FileInfo(path);
            if (file.Exists && file.Length == 0)
            {
                file.Delete();
            }
        }
        catch (Exception ex)
        {
            _log.Debug(ex, "Could not remove the empty file left at {Path}", path);
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static string? OwnerOfOpenFile(FileStream stream)
        => (stream.GetAccessControl().GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier)?.Value;

    /// <summary>
    /// Where the file behind <paramref name="handle"/> really is, with every junction and
    /// symbolic link on the way already followed. Null when Windows cannot say.
    /// </summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    internal static string? FinalPathOf(SafeFileHandle handle)
    {
        var buffer = new char[512];

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, 0);
            if (length == 0)
            {
                return null;
            }

            if (length < buffer.Length)
            {
                return StripDevicePrefix(new string(buffer, 0, (int)length));
            }

            // Too small: the return value is the size needed, terminator included.
            buffer = new char[length + 1];
        }

        return null;
    }

    /// <summary><c>\\?\C:\x</c> to <c>C:\x</c>, and <c>\\?\UNC\server\share</c> to <c>\\server\share</c>.</summary>
    internal static string StripDevicePrefix(string path)
    {
        const string unc = @"\\?\UNC\";
        const string device = @"\\?\";

        if (path.StartsWith(unc, StringComparison.OrdinalIgnoreCase))
        {
            return @"\\" + path[unc.Length..];
        }

        return path.StartsWith(device, StringComparison.Ordinal) ? path[device.Length..] : path;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle hFile, [Out] char[] lpszFilePath, uint cchFilePath, uint dwFlags);
}
