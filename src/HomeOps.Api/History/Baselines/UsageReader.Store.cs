using Microsoft.Data.Sqlite;

namespace HomeOps.Api.Operations.Telemetry.Codex;

internal sealed partial class CodexAnalyticsStore
{
    internal SqliteConnection? OpenUsageRead()
    {
        // A baselines GET must not create or migrate the analytics store.
        if (!CodexLocalPath.IsDirectory(Path.GetDirectoryName(path)!) || !File.Exists(path) ||
            (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            return null;

        SQLitePCL.Batteries_V2.Init();
        var db = Open(SqliteOpenMode.ReadOnly);
        try
        {
            if (Scalar(db, "PRAGMA user_version") is long version && version == SchemaVersion)
                return db;
        }
        catch
        {
            db.Dispose();
            throw;
        }

        db.Dispose();
        return null;
    }
}
