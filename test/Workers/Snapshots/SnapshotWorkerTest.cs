using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Migrado.Test.Mocks;
using Migrado.Workers.Snapshot;
using Testcontainers.MsSql;

namespace Migrado.Test.Workers.Snapshots;

public partial class SnapshotWorkerTest
{
    [Fact]
    public async Task SnapshotWorker_CreatesAndDropsSnapshot()
    {
        // Arrange: Start SQL Server container
        var msSqlContainer = new MsSqlBuilder()
            .WithImage(TestDefaults.SqlServerImage)
            .WithPassword(TestDefaults.SqlServerPassword)
            .Build();

        await msSqlContainer.StartAsync();

        var connectionString = msSqlContainer.GetConnectionString();

        // Arrange: Create test database and table
        using (var connection = new SqlConnection(connectionString))
        {
            await connection.OpenAsync();
            await connection.ExecuteAsync($"CREATE DATABASE {TestDefaults.SnapshotSourceName};");
        }

        // Arrange: Prepare configuration
        var configDict = new Dictionary<string, string?>
        {
            ["ConnectionStrings:Snapshot"] = connectionString,
            ["Snapshot:StartAt"] = TestDefaults.SnapshotStartAt,
            ["Snapshot:DelayInSec"] = TestDefaults.SnapshotDelayInSec.ToString(),
            ["Snapshot:SnapshotName"] = TestDefaults.SnapshotSnapshotName,
            ["Snapshot:SourceName"] = TestDefaults.SnapshotSourceName,
            ["Snapshot:FileName"] = TestDefaults.SnapshotFileName
        };
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(configDict)
            .Build();

        // Arrange: Prepare channels
        var channels = new SnapshotChannels();
        var appLifetime = new HostApplicationLifetimeMock();
        var loggerFactory = LoggerFactory.Create(builder => builder.AddConsole());
        var logger = loggerFactory.CreateLogger<SnapshotWorker>();

        // Arrange: Create worker
        var worker = new SnapshotWorker(configuration, channels, appLifetime, logger);

        // Act: Run the worker
        var cts = new CancellationTokenSource();
        var workerTask = worker.StartAsync(cts.Token);

        // Act: Wait for snapshot ready message
        var snapshotReady = await channels.SnapshotReady.Reader.ReadAsync(cts.Token);

        // Assert: Check that snapshot was created
        using (var connection = new SqlConnection(connectionString))
        {
            await connection.OpenAsync();
            var snapshotExists = await connection.ExecuteScalarAsync<int>(
                "SELECT COUNT(*) AS snapshot_count FROM sys.databases WHERE name = @name",
                new { name = TestDefaults.SnapshotSnapshotName });
            Assert.Equal(1, snapshotExists);
        }

        // Act: Simulate export completed
        await channels.ExportCompleted.Writer.WriteAsync(true, cts.Token);
        channels.ExportCompleted.Writer.Complete();

        // Act: Wait for worker to finish
        await workerTask;
        await Task.Delay(5_000); // Give some time for the drop operation to complete

        // Assert: Check that snapshot was dropped
        using (var connection = new SqlConnection(connectionString))
        {
            await connection.OpenAsync();
            var snapshotExists = await connection.ExecuteScalarAsync<int>(
                "SELECT COUNT(*) AS snapshot_count FROM sys.databases WHERE name = @name",
                new { name = TestDefaults.SnapshotSnapshotName });
            Assert.Equal(0, snapshotExists);
        }

        await msSqlContainer.StopAsync();
    }
}