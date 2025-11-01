namespace Migrado.Test;

public static class TestDefaults
{
    // Testcontainers
    public const string SqlServerImage = "mcr.microsoft.com/mssql/server:2022-latest";
    public const string SqlServerPassword = "dmcBTLp2m5smoTxM7rkQ";

    // SnapshotWorker
    public const string SnapshotStartAt = "";
    public const int SnapshotDelayInSec = 0;
    public const string SnapshotSnapshotName = "nwnd_snapshot";
    public const string SnapshotSourceName = "nwnd";
    public const string SnapshotFileName = "/var/opt/mssql/data/nwnd_snapshot.ss";
}
