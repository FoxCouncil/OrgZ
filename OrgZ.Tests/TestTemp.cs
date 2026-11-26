// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using Microsoft.Data.Sqlite;

namespace OrgZ.Tests;

/// <summary>
/// Removes what a test put in the temp folder, and fails the test when it cannot.
///
/// A database that was closed is still open in SQLite's connection pool, so a plain delete of
/// its file fails on Windows. The fixtures used to try once inside an empty <c>catch</c>: each
/// run of the suite then left about 250 folders behind, and nobody was told.
/// </summary>
internal static class TestTemp
{
    /// <summary>Deletes a folder with all it holds, or a database file with its side files.</summary>
    public static void Delete(string path)
    {
        Exception? last = null;

        for (var attempt = 0; attempt < 20; attempt++)
        {
            SqliteConnection.ClearAllPools();

            try
            {
                if (Directory.Exists(path))
                {
                    Directory.Delete(path, recursive: true);
                }
                else
                {
                    foreach (var file in new[] { path, path + "-wal", path + "-shm", path + "-journal" })
                    {
                        File.Delete(file);
                    }
                }

                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Another test's database can be open for a moment, or a scanner has the file.
                last = ex;
                Thread.Sleep(100);
            }
        }

        throw new IOException($"The test left {path} behind: {last?.Message}", last);
    }
}
